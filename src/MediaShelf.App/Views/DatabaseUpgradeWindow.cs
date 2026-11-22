using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Data;

namespace MediaShelf.App.Views;

/// <summary>
/// DB の版を上げている間に出す小さな窓（2026-11-22 ユーザー指摘「なんか起動しないんだけど」）。
/// 版を上げる最初の起動は、上げる前の DB の複製（2.1GB）をバックアップの保存先（USB の HDD）へ写すのに 4 分半かかり、その間なにも出ていなかった
/// （もう一度起動したものは 1 つ目が上げ終わるのを黙って待ち、上げ終わると 2 つとも開いた）。
/// 複製の進み具合・残りの時間・置き場を出し、複製を取っている間は中止できる（DB は変えずに閉じ、次の起動でもう一度上げる）。
/// 上げられなかったとき（複製の置き場の空きがないなど）も、前は何も出さずに落ちていたので、理由を出してから閉じる。
/// 版を上げないとき（ふだんの起動・新しい DB）は出さない。
/// </summary>
public sealed class DatabaseUpgradeWindow : Window
{
    private readonly TextBlock _heading = new() { Text = "データベースを更新しています", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _about = new()
    {
        Text = "新しい版に合わせて、ライブラリのデータベースを更新します。更新の前に、念のため今のデータベースの複製をバックアップの保存先に取ります。" +
               "終わると MediaShelf が開きます。",
        FontSize = 13,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 10, 0, 0),
    };
    private readonly ProgressBar _bar = new() { Margin = new Thickness(0, 16, 0, 0) };
    private readonly TextBlock _stage = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
    private readonly TextBlock _place = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
    private readonly StackPanel _stopRow = Row();
    private readonly StackPanel _confirm = new() { Margin = new Thickness(0, 16, 0, 0), Visibility = Visibility.Collapsed };
    private readonly Button _keepGoing = new() { Content = "続ける", MinWidth = 96, IsCancel = true };
    private readonly StackPanel _closeRow = Row();
    private readonly Button _close = new() { Content = "閉じる", MinWidth = 110, IsDefault = true };
    private readonly CancellationTokenSource _cancel;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously); // 閉じた処理の中で続きを動かさない

    /// <summary>閉じてよいか（上げ終わった・上げられなかった・見本）。それまでは閉じるボタンで、やめるかを確かめる。</summary>
    private bool _closable;

    /// <summary>複製を取り終えた（ここからは中止できない）。</summary>
    private bool _upgrading;

    private long _copyStartTimestamp;
    private long _copyStartBytes = -1;

    private DatabaseUpgradeWindow(CancellationTokenSource cancel)
    {
        _cancel = cancel;
        Title = "MediaShelf";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontSize = 14;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) });
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");

        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(_heading);
        panel.Children.Add(Subtle(_about));
        _bar.SetResourceReference(StyleProperty, "ThinProgressBar");
        panel.Children.Add(_bar);
        panel.Children.Add(_stage);
        panel.Children.Add(Subtle(_place));

        // 中止（複製を取っている間だけ）
        var stop = new Button { Content = "中止", MinWidth = 96 };
        stop.SetResourceReference(StyleProperty, "GhostButton");
        stop.Click += (_, _) => AskStop();
        _stopRow.Children.Add(stop);
        panel.Children.Add(_stopRow);

        // やめるかを確かめる（起動の途中なので、別の窓は出さずにこの窓の中で）
        _confirm.Children.Add(new TextBlock
        {
            Text = "更新をやめて閉じますか？データベースは今のまま残り、次に起動したときにもう一度更新します。",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
        });
        var confirmRow = Row();
        confirmRow.Margin = new Thickness(0, 12, 0, 0);
        _keepGoing.SetResourceReference(StyleProperty, "GhostButton");
        _keepGoing.Click += (_, _) => KeepGoing();
        var quit = new Button { Content = "やめて閉じる", MinWidth = 110, Margin = new Thickness(10, 0, 0, 0) };
        quit.SetResourceReference(StyleProperty, "PrimaryButton");
        quit.Click += (_, _) => Stop();
        confirmRow.Children.Add(_keepGoing);
        confirmRow.Children.Add(quit);
        _confirm.Children.Add(confirmRow);
        panel.Children.Add(_confirm);

        // 上げられなかったとき
        _close.SetResourceReference(StyleProperty, "PrimaryButton");
        _close.Click += (_, _) => Close();
        _closeRow.Children.Add(_close);
        _closeRow.Visibility = Visibility.Collapsed;
        panel.Children.Add(_closeRow);
        Content = panel;
        Report(new MigrationProgress(MigrationStage.BackingUp), Stopwatch.GetTimestamp());
    }

    private static StackPanel Row() =>
        new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };

    private static TextBlock Subtle(TextBlock text)
    {
        text.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        return text;
    }

    /// <summary>
    /// DB の版を上げる（上げなくてよければ、窓を出さずにすぐ戻る）。上げるときは裏のスレッドで上げ、この窓を出して進み具合を見せる。
    /// 中止されたら false（アプリを閉じる。DB は変えていない）。上げ終わる間際に中止を押されていたときも false（閉じたいと言われたので）。
    /// 上げられなかったら、理由を出して閉じるのを待ってから false。
    /// </summary>
    public static async Task<bool> MigrateAsync(Application app, CatalogDatabase database)
    {
        using var cancel = new CancellationTokenSource();
        DatabaseUpgradeWindow? window = null;
        var finished = false;
        var mode = app.ShutdownMode;
        var log = new UpgradeLog();
        DatabaseUpgradeWindow Open()
        {
            if (window is null)
            {
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown; // この窓を閉じてもアプリを終わらせない
                window = new DatabaseUpgradeWindow(cancel);
                window.Show();
            }
            return window;
        }
        var show = new ThrottledProgress<MigrationProgress>(p =>
        {
            if (!finished) // 上げ終わったあとに遅れて届いた知らせは捨てる
                Open().Report(p, Stopwatch.GetTimestamp());
        }, 200);
        try
        {
            await Task.Run(() => database.Migrate(new Relay(p =>
            {
                log.Note(p);
                show.Report(p);
            }), cancel.Token));
            log.Done(cancel.IsCancellationRequested);
            return !cancel.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            log.Stopped();
            return false;
        }
        catch (Exception ex)
        {
            log.Failed(ex);
            finished = true;
            await Open().ShowFailureAsync(log.Stage, log.BackupDirectory, ex.Message);
            return false;
        }
        finally
        {
            finished = true;
            if (window is not null)
            {
                window._closable = true;
                if (!window._closed.Task.IsCompleted)
                    window.Close();
                app.ShutdownMode = mode;
            }
        }
    }

    /// <summary>
    /// 画面の書き出しの見本（架空の置き場に複製を取っている途中）。confirming なら、やめるかを確かめているところ。
    /// failed なら、複製の置き場の空きがなくて上げられなかったところ。
    /// </summary>
    public static DatabaseUpgradeWindow Sample(bool confirming = false, bool failed = false)
    {
        var window = new DatabaseUpgradeWindow(new CancellationTokenSource()) { _closable = true };
        var start = Stopwatch.GetTimestamp();
        const string place = @"D:\.ksanhub\KsanHub\backups\mediashelf\app-backups";
        var copying = new MigrationProgress(MigrationStage.BackingUp, 0, 2L << 30) { FromVersion = 36, ToVersion = 37, BackupDirectory = place };
        window.Report(copying, start);
        window.Report(copying with { Done = 1_288_490_189 }, start + Stopwatch.Frequency * 180); // 3 分で 1.2GB（残り 0.8GB は 2 分）
        if (confirming)
            window.AskStop();
        if (failed)
            _ = window.ShowFailureAsync(MigrationStage.BackingUp, place, "ディスクに十分な空き領域がありません。");
        return window;
    }

    private void Report(MigrationProgress progress, long timestamp)
    {
        if (_cancel.IsCancellationRequested)
            return; // 「中止しています…」のまま
        switch (progress.Stage)
        {
            case MigrationStage.Waiting:
                _bar.IsIndeterminate = true;
                _stage.Text = "ほかの MediaShelf がデータベースを更新し終えるのを待っています…";
                break;
            case MigrationStage.BackingUp when progress.Total <= 0:
                _bar.IsIndeterminate = true;
                _stage.Text = "複製を取る準備をしています…";
                ShowPlace(progress.BackupDirectory);
                break;
            case MigrationStage.BackingUp:
                if (_copyStartBytes < 0)
                {
                    _copyStartBytes = progress.Done;
                    _copyStartTimestamp = timestamp;
                }
                _bar.IsIndeterminate = false;
                _bar.Value = 100.0 * progress.Done / progress.Total;
                var text = $"複製を取っています: {Size(progress.Done)} / {Size(progress.Total)}（{100.0 * progress.Done / progress.Total:0}%）";
                // 残りの時間は、写し始めてからの速さで見積もる（3 秒たってから）
                var seconds = Stopwatch.GetElapsedTime(_copyStartTimestamp, timestamp).TotalSeconds;
                if (seconds >= 3 && progress.Done > _copyStartBytes)
                    text += "・" + Remaining((progress.Total - progress.Done) / ((progress.Done - _copyStartBytes) / seconds));
                _stage.Text = text;
                ShowPlace(progress.BackupDirectory);
                break;
            default:
                // 複製を取り終えた: ここからは中止できない
                _upgrading = true;
                _bar.IsIndeterminate = true;
                _stage.Text = "複製を取り終えました。データベースを更新しています（まもなく終わります）…";
                _stopRow.Visibility = Visibility.Collapsed;
                _confirm.Visibility = Visibility.Collapsed;
                break;
        }
    }

    private void ShowPlace(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
            return;
        _place.Text = "複製の保存先: " + directory;
        _place.Visibility = Visibility.Visible;
    }

    /// <summary>上げられなかった: 理由と、DB がどうなっているか・どうすればよいかを出し、閉じられるまで待つ（このあとアプリを閉じる）。stage は最後に知らされた段階。</summary>
    private Task ShowFailureAsync(MigrationStage? stage, string? backupDirectory, string reason)
    {
        _closable = true;
        _heading.Text = stage is null ? "データベースを開けませんでした" : "データベースを更新できませんでした";
        _about.Text = reason;
        _bar.Visibility = Visibility.Collapsed;
        _stage.Text = stage switch
        {
            null => "MediaShelf を閉じます。",
            MigrationStage.Upgrading => "更新の前の複製は、バックアップの保存先に残っています。MediaShelf を閉じます。",
            _ => "データベースは今のまま残っています。複製の保存先の空きや、ドライブがつながっているかを確かめてから、もう一度起動してください。",
        };
        if (!string.IsNullOrEmpty(backupDirectory))
            ShowPlace(backupDirectory);
        _stopRow.Visibility = Visibility.Collapsed;
        _confirm.Visibility = Visibility.Collapsed;
        _closeRow.Visibility = Visibility.Visible;
        _close.Focus();
        return _closed.Task;
    }

    internal static string Size(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0} MB";

    internal static string Remaining(double seconds) =>
        seconds < 60 ? "残り 1 分足らず" : $"残り約 {Math.Ceiling(seconds / 60):0} 分";

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_closable)
        {
            e.Cancel = true; // 上げている途中は閉じない（複製を取っている間は、やめるかを確かめる）
            AskStop();
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed.TrySetResult();
        base.OnClosed(e);
    }

    private void AskStop()
    {
        if (_upgrading || _cancel.IsCancellationRequested)
            return;
        _stopRow.Visibility = Visibility.Collapsed;
        _confirm.Visibility = Visibility.Visible;
        _keepGoing.Focus();
    }

    private void KeepGoing()
    {
        _confirm.Visibility = Visibility.Collapsed;
        _stopRow.Visibility = _upgrading ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Stop()
    {
        _confirm.Visibility = Visibility.Collapsed;
        _bar.IsIndeterminate = true;
        _stage.Text = "中止しています…";
        _cancel.Cancel();
    }

    /// <summary>知らせをそのまま渡す（裏のスレッドで受け取る）。</summary>
    private sealed class Relay(Action<MigrationProgress> report) : IProgress<MigrationProgress>
    {
        public void Report(MigrationProgress value) => report(value);
    }

    /// <summary>版上げの段階を crash.log に残す（どこで時間がかかったか、あとで分かるように）。知らせは裏のスレッドから順に届く。</summary>
    private sealed class UpgradeLog
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private long _copyStarted;
        private long _bytes;

        /// <summary>最後に知らされた段階（上げていなければ null）。</summary>
        public MigrationStage? Stage { get; private set; }

        public string? BackupDirectory { get; private set; }

        public void Note(MigrationProgress progress)
        {
            if (progress.Stage == MigrationStage.BackingUp)
            {
                _bytes = Math.Max(_bytes, progress.Total);
                BackupDirectory = progress.BackupDirectory;
            }
            if (progress.Stage == Stage)
                return;
            Stage = progress.Stage;
            switch (progress.Stage)
            {
                case MigrationStage.Waiting:
                    CrashLog.Write("DB の版上げ ほかの MediaShelf が上げ終えるのを待つ");
                    break;
                case MigrationStage.BackingUp:
                    _copyStarted = Stopwatch.GetTimestamp();
                    CrashLog.Write($"DB の版上げ 版 {progress.FromVersion} → {progress.ToVersion}: 上げる前の複製を取る（置き場 {progress.BackupDirectory}）");
                    break;
                default:
                    CrashLog.Write($"DB の版上げ 複製を取った（{Size(_bytes)}・{Stopwatch.GetElapsedTime(_copyStarted).TotalSeconds:0.0} 秒）");
                    break;
            }
        }

        public void Done(bool stopRequested)
        {
            if (Stage is null)
                return; // 上げなかった（ふだんの起動）
            CrashLog.Write($"DB の版上げ 終わり（{Elapsed:0.0} 秒{(stopRequested ? "。中止を押されていたので閉じる" : "")}）");
        }

        public void Stopped() =>
            CrashLog.Write($"DB の版上げ 中止した（{(Stage == MigrationStage.Waiting ? "待っている" : "複製を取っている")}途中。DB は変えていない・{Elapsed:0.0} 秒）");

        public void Failed(Exception ex) =>
            CrashLog.Write($"DB の版上げ できなかった（{(Stage is null ? "開く" : Stage == MigrationStage.Upgrading ? "移す" : "複製を取る")}ところ・{Elapsed:0.0} 秒）\n{ex}");

        private double Elapsed => Stopwatch.GetElapsedTime(_started).TotalSeconds;
    }
}
