using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-12-06: 友人の PC で YouTube の保存が「Sign in to confirm you're not a bot」で止まった。
/// 設定の「YouTube のログイン（cookie）」で「MediaShelf のブラウザでログイン」を選ぶと、「YouTube にログイン」のボタンが出て、
/// 押すと「URL から保存」で Google のログインのページを開く。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class YouTubeLoginSettingsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public void MediaShelfのブラウザを選ぶとログインのボタンが出て_押すとログインのページを開く() => UiThread.Run(async () =>
    {
        var store = new Store(Path.Combine(_temp.Path, "collect.db"));
        var panel = new SettingsPanel(store, _temp.Path, _ => { });
        panel.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Collect/Ui/CollectTheme.xaml") });
        var box = (ComboBox)panel.FindName("CookieBox");
        var button = (FrameworkElement)panel.FindName("YouTubeLoginButton");

        // 開く先を渡していなければ、ボタンは出さない
        box.SelectedItem = box.Items.Cast<SettingsPanel.CookieChoice>().First(c => c.Value == YtDlpDownload.AppBrowserCookies);
        Assert.Equal(YtDlpDownload.AppBrowserCookies, store.GetSetting(SettingKeys.YouTubeCookies));
        Assert.Equal(Visibility.Collapsed, button.Visibility);

        string? opened = null;
        panel.OpenInBrowser = url => opened = url;
        Assert.Equal(Visibility.Visible, button.Visibility);
        ((System.Windows.Controls.Primitives.ButtonBase)button).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(YtDlpDownload.LoginUrl, opened);

        // ほかの選び方ではボタンを出さない
        box.SelectedItem = box.Items.Cast<SettingsPanel.CookieChoice>().First(c => c.Value == null);
        Assert.Equal(Visibility.Collapsed, button.Visibility);
        box.SelectedItem = box.Items.Cast<SettingsPanel.CookieChoice>().First(c => c.Value == YtDlpDownload.AppBrowserCookies);

        Snapshot(panel, (FrameworkElement)panel.FindName("CookieBox"), "youtube-login-settings.png");
        await Task.CompletedTask;
    });

    /// <summary>cookie の欄のあたりを PNG に描く（目で確かめる用。%TEMP%\MediaShelf.Tests）。</summary>
    private static void Snapshot(SettingsPanel panel, FrameworkElement anchor, string name)
    {
        const double width = 900;
        var host = new Border { Background = new SolidColorBrush(Color.FromRgb(0x1b, 0x1b, 0x1f)), Child = panel, Width = width };
        host.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Min(20000, host.DesiredSize.Height);
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();
        var top = anchor.TranslatePoint(new Point(0, 0), host).Y;
        var y = Math.Max(0, top - 120);
        var h = Math.Min(420, height - y);
        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        var crop = new CroppedBitmap(bitmap, new Int32Rect(0, (int)y, (int)width, (int)h));
        var dir = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests");
        Directory.CreateDirectory(dir);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(crop));
        using var f = File.Create(Path.Combine(dir, name));
        encoder.Save(f);
    }
}
