using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// 終わるまでほかの操作をさせない作業の、進み具合の窓（2026-12-15 データの掃除）。作業は裏のスレッドで動き、終わると閉じる。
/// 「中止」と窓の × は、作業に中止を頼んで、止まるのを待つ（見た目は <see cref="DatabaseUpgradeWindow"/> に合わせる）。
/// </summary>
public sealed class BlockingWorkWindow : Window
{
    private readonly ProgressBar _bar = new() { Margin = new Thickness(0, 16, 0, 0), IsIndeterminate = true };
    private readonly TextBlock _text = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), MinHeight = 36 };
    private readonly Button _stop = new() { Content = "中止", MinWidth = 96 };
    private readonly CancellationTokenSource _cancel;
    private bool _finished;

    private BlockingWorkWindow(string heading, string message, CancellationTokenSource cancel)
    {
        _cancel = cancel;
        Title = "MediaShelf";
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        FontSize = 14;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) });
        SetResourceReference(BackgroundProperty, "SurfaceBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");

        var about = new TextBlock { Text = message, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        about.SetResourceReference(TextBlock.ForegroundProperty, "SubtleTextBrush");
        _bar.SetResourceReference(StyleProperty, "ThinProgressBar");
        _stop.SetResourceReference(StyleProperty, "GhostButton");
        _stop.HorizontalAlignment = HorizontalAlignment.Right;
        _stop.Margin = new Thickness(0, 10, 0, 0);
        _stop.Click += (_, _) => Stop();
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        panel.Children.Add(new TextBlock { Text = heading, FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(about);
        panel.Children.Add(_bar);
        panel.Children.Add(_text);
        panel.Children.Add(_stop);
        Content = panel;
        Report(new BlockingProgress("始めています…"));
    }

    /// <summary>窓を出して作業をし、終わるか、中止で止まるまで戻らない。作業が投げた例外はそのまま投げる。prepare は出す前の窓（テスト用）。</summary>
    internal static async Task RunAsync(Window? owner, string heading, string message, Action<IProgress<BlockingProgress>, CancellationToken> work, Action<Window>? prepare = null)
    {
        using var cancel = new CancellationTokenSource();
        var window = new BlockingWorkWindow(heading, message, cancel) { Owner = owner };
        prepare?.Invoke(window);
        var task = Task.Run(() => work(new ThrottledProgress<BlockingProgress>(window.Report), cancel.Token));
        _ = task.ContinueWith(_ => window.Dispatcher.BeginInvoke(window.Finish), TaskScheduler.Default); // 出す前に終わっていても、出してから閉じる
        window.ShowDialog();
        await task;
    }

    /// <summary>画面の書き出しの見本。</summary>
    internal static BlockingWorkWindow Sample(string heading, string message, BlockingProgress progress)
    {
        var window = new BlockingWorkWindow(heading, message, new CancellationTokenSource()) { _finished = true };
        window.Report(progress);
        return window;
    }

    private void Report(BlockingProgress progress)
    {
        if (_cancel.IsCancellationRequested)
            return; // 「中止しています…」のまま
        _bar.IsIndeterminate = progress.Percent is null;
        _bar.Value = progress.Percent ?? 0;
        _text.Text = progress.Text;
    }

    private void Stop()
    {
        if (_finished || _cancel.IsCancellationRequested)
            return;
        _stop.IsEnabled = false;
        _bar.IsIndeterminate = true;
        _text.Text = "中止しています…";
        _cancel.Cancel();
    }

    private void Finish()
    {
        _finished = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_finished)
        {
            e.Cancel = true;
            Stop();
        }
        base.OnClosing(e);
    }
}
