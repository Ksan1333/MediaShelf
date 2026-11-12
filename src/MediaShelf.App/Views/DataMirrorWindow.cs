using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// データを SSD の作業用へ写している間（初めてのときと、.ksanhub 側が戻されたとき）に出す小さな窓（<see cref="DataMirror"/>）。
/// 写す必要がないときは出さない。
/// </summary>
public sealed class DataMirrorWindow : Window
{
    private readonly ProgressBar _bar = new() { Height = 6, Minimum = 0, Maximum = 1, Margin = new Thickness(0, 14, 0, 0) };
    private readonly TextBlock _amount = new() { FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xBE)), Margin = new Thickness(0, 8, 0, 0) };

    public DataMirrorWindow()
    {
        Title = "MediaShelf";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x1C, 0x1C, 0x1E));
        var panel = new StackPanel { Margin = new Thickness(24, 20, 24, 22) };
        panel.Children.Add(new TextBlock
        {
            Text = "データを SSD に写しています",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
        });
        panel.Children.Add(new TextBlock
        {
            Text = "動作を軽くするため、ライブラリやサムネイルを C: ドライブにも置きます。写すのは初めの一度だけで、" +
                   "そのあとは閉じるたびに .ksanhub 側へ変わった分だけ書き戻します。",
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0xD0, 0xD0, 0xD6)),
            Margin = new Thickness(0, 8, 0, 0),
        });
        panel.Children.Add(_bar);
        panel.Children.Add(_amount);
        Content = panel;
        Report(0, 0);
    }

    public void Report(long done, long total)
    {
        _bar.Value = total > 0 ? (double)done / total : 0;
        _amount.Text = total > 0 ? $"{Gb(done)} / {Gb(total)}（{100.0 * done / total:0}%）" : "写すファイルを数えています…";
    }

    private static string Gb(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";

    /// <summary>使うデータの場所を決める。写す必要があれば、この窓を出して進み具合を見せる。</summary>
    public static async Task<DataPlacement> PrepareAsync(Application app, string dataDirectory, bool allowSeed)
    {
        var fast = DataMirror.FastDirectory(dataDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        if (fast is null)
            return new DataPlacement(dataDirectory, null);
        DataMirrorWindow? window = null;
        var finished = false;
        var mode = app.ShutdownMode;
        var progress = new ThrottledProgress<(long Done, long Total)>(p =>
        {
            if (finished)
                return; // 写し終えたあとに遅れて届いた報告
            if (window is null)
            {
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown; // この窓を閉じてもアプリを終わらせない
                window = new DataMirrorWindow();
                window.Show();
            }
            window.Report(p.Done, p.Total);
        });
        try
        {
            return await Task.Run(() => DataMirror.Prepare(dataDirectory, fast, allowSeed, progress));
        }
        finally
        {
            finished = true;
            if (window is not null)
            {
                window.Close();
                app.ShutdownMode = mode;
            }
        }
    }
}
