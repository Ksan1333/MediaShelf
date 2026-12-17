using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Remote;

namespace MediaShelf.Tests;

/// <summary>
/// 「ツール › スマホから見る」のページ（2026-11-30 ユーザー「スマホから見るはツールに組み込んで、別ウインドウで開かないように」）。
/// サーバーとの受け渡し（server.json。鍵は DPAPI）と、ページを描いた結果（文字の大きさ・地と文字の色の差）を確かめる。
/// 描いた PNG は %TEMP%\MediaShelf.Tests に残す（目で見る確かめ用）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class RemotePageTests : IDisposable
{
    private static readonly Color PageBackground = Color.FromRgb(0x0B, 0x0B, 0x0D);
    private readonly TempDirectory _temp = new();

    // このクラスだけを実行しても pack: の URI（Theme.xaml）が読めるように、先に WPF の Application の初期化を走らせる
    static RemotePageTests() => System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void 受け渡しのファイルは鍵を暗号にして書き_読むと戻る()
    {
        var path = _temp.Combine("server.json");
        ServerLink.Write(new ServerStatus(1234, 48080, "0123456789abcdef-owner-key", null, "棚の理由", "2.19.0"), path);
        Assert.DoesNotContain("0123456789abcdef-owner-key", File.ReadAllText(path)); // 鍵はそのまま書かない
        var read = ServerLink.Read(path, _ => true);
        Assert.NotNull(read);
        Assert.Equal(48080, read.Port);
        Assert.Equal("0123456789abcdef-owner-key", read.Key);
        Assert.Equal("棚の理由", read.ShelfProblem);
        Assert.Equal("2.19.0", read.Version);
    }

    [Fact]
    public void 書いたプロセスが動いていなければ止まっていると見る_消すのは自分が書いたものだけ()
    {
        var path = _temp.Combine("server.json");
        ServerLink.Write(new ServerStatus(1234, null, null, "ポートが使用中", null, "2.19.0"), path);
        Assert.Null(ServerLink.Read(path, _ => false));
        var stopped = ServerLink.Read(path, _ => true)!;
        Assert.Null(stopped.Port);
        Assert.Null(stopped.Key);
        Assert.Equal("ポートが使用中", stopped.StartError);
        ServerLink.Delete(999, path);
        Assert.True(File.Exists(path)); // ほかのプロセスが書いたものは消さない
        ServerLink.Delete(1234, path);
        Assert.False(File.Exists(path));
        Assert.Null(ServerLink.Read(path, _ => true));
        File.WriteAllText(path, "{壊れた");
        Assert.Null(ServerLink.Read(path, _ => true));
    }

    [Fact]
    public void サーバーが止まっていれば起動のボタンだけ出す() => UiThread.Run(async () =>
    {
        var page = new RemotePage(() => null);
        await page.RefreshAsync();
        Assert.Contains(Texts(page), t => t.Contains("サーバーが止まっています"));
        Assert.Contains("サーバーを起動", VisibleButtons(page));
        Assert.DoesNotContain("一時停止する", VisibleButtons(page));
        Snapshot(page, "remote-page-stopped.png");
    });

    [Fact]
    public void 動いているときの中身を描くと文字は13px以上で地との差が十分() => UiThread.Run(async () =>
    {
        var page = new RemotePage(() => null);
        page.ShowSample();
        var texts = Texts(page);
        Assert.Contains("123 456", texts);
        Assert.Contains(texts, t => t.Contains("動いています（ポート 48080"));
        Assert.Contains("架空のタブレット", texts);
        Assert.Contains(texts, t => t.Contains("（失敗）"));
        Assert.Contains("一時停止する", VisibleButtons(page));
        Assert.Contains("やめる", VisibleButtons(page));
        Assert.DoesNotContain("サーバーを再起動", VisibleButtons(page));
        foreach (var t in AllOf<TextBlock>(page).Where(t => t.Text.Length > 0))
            Assert.True(t.FontSize >= 13, $"13px 未満: {t.Text} {t.FontSize}");
        var bitmap = Snapshot(page, "remote-page-running.png");
        Assert.True(bitmap.PixelHeight > 900, $"中身が描けている: {bitmap.PixelHeight}");
        await Task.CompletedTask;
    });

    // ---- 部品 ----

    private static List<string> Texts(DependencyObject root) => AllOf<TextBlock>(root).Select(t => t.Text).ToList();

    private static List<string> VisibleButtons(DependencyObject root) =>
        AllOf<Button>(root).Where(IsShown).Select(b => b.Content as string ?? "").ToList();

    private static IEnumerable<T> AllOf<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T t)
            yield return t;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var c in AllOf<T>(child))
                yield return c;
    }

    /// <summary>暗い地に置いて描き、PNG を残す。見えている文字の、地との明るさの差（4.5 以上）も確かめる。</summary>
    private static RenderTargetBitmap Snapshot(RemotePage page, string name)
    {
        const double width = 980;
        var host = new Border { Background = new SolidColorBrush(PageBackground), Child = page, Width = width,
            // アプリの色（このテストだけを動かしても、アプリと同じ見た目で描く）
            Resources = new ResourceDictionary { Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative) } };
        // ScrollViewer は高さを決めないので、中身の高さで描く
        var content = (FrameworkElement)((ScrollViewer)page.Content).Content;
        content.Measure(new Size(width, double.PositiveInfinity));
        var height = Math.Max(400, content.DesiredSize.Height + 40);
        host.Height = height;
        host.Measure(new Size(width, height));
        host.Arrange(new Rect(0, 0, width, height));
        host.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)width, (int)height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(host);
        var dir = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests");
        Directory.CreateDirectory(dir);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var f = File.Create(Path.Combine(dir, name)))
            encoder.Save(f);
        foreach (var t in AllOf<TextBlock>(page).Where(t => t.Text.Length > 0 && IsShown(t)))
        {
            if (t.Foreground is not SolidColorBrush fg)
                continue;
            var ratio = Contrast(fg.Color, BackgroundOf(t));
            Assert.True(ratio >= 4.5, $"地と文字の差が足りない: {t.Text}（{ratio:0.0}）");
        }
        return bitmap;
    }

    private static bool IsShown(DependencyObject e)
    {
        for (DependencyObject? d = e; d is not null; d = LogicalTreeHelper.GetParent(d))
            if (d is UIElement { Visibility: not Visibility.Visible })
                return false;
        return true;
    }

    private static Color BackgroundOf(DependencyObject e)
    {
        for (DependencyObject? d = e; d is not null; d = LogicalTreeHelper.GetParent(d))
        {
            if (d is Border { Background: SolidColorBrush { Color.A: > 200 } b })
                return b.Color;
            if (d is TextBox { Background: SolidColorBrush { Color.A: > 200 } c })
                return c.Color;
        }
        return PageBackground;
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (l1, l2) = (Luminance(a), Luminance(b));
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }
}
