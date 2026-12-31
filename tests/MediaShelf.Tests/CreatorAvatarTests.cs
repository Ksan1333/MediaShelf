using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// 作者のアイコンは裏で読む（2026-11-12 ユーザー指摘「作者別ページを開くと重い」: 作者 200 人超のアイコンを、画面を出す前にまとめて読んで 1 秒以上止まっていた）。
/// </summary>
public sealed class CreatorAvatarTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>
    /// 登録した作者は、サイトの画面を開いていなくても、ブラウザを起動してすぐに調べる（2026-12-31 ユーザー指摘「作者を登録したときに、自動で関連サイトが登録されない」）。
    /// </summary>
    [Fact]
    public void LookUp_StartsTheBrowserByItself() => UiThread.Run(async () =>
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        var downloads = new DownloadService(store, System.Windows.Threading.Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder);
        var started = 0;
        var avatars = new CreatorAutoFill(folder, store, downloads, new PawchiveDirectory(folder, _ => { }))
        {
            StartBrowser = () =>
            {
                started++;
                downloads.Attach((Microsoft.Web.WebView2.Core.CoreWebView2Environment)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Microsoft.Web.WebView2.Core.CoreWebView2Environment)), IntPtr.Zero);
                return Task.CompletedTask;
            },
        };
        avatars.LookUp([999], ask: true); // もういない作者（外へは読みに行かない）
        for (var i = 0; i < 100 && started == 0; i++)
            await Task.Delay(20);
        Assert.Equal(1, started);
        Assert.True(downloads.BrowserReady);
    });

    [Fact]
    public void LookupText_SaysWhatWasFound_AndWhoHasTheRest()
    {
        CreatorSummary c = new(1, "架空の作者", null, false, [], [], 0, 0, DateTimeOffset.Now);
        AccountRef pixiv = CreatorAccounts.Parse("https://www.pixiv.net/users/9")!, fanbox = CreatorAccounts.Parse("https://fic-a.fanbox.cc/")!;
        Assert.Equal("作者「架空の作者」のほかのサイトは見つかりませんでした。", new CreatorLookup(c, [], []).Text);
        Assert.Equal("作者「架空の作者」に pixiv・fic-a.fanbox.cc のアカウントを足しました。", new CreatorLookup(c, [pixiv, fanbox], []).Text);
        Assert.Equal("「架空の作者」のプロフィールの pixiv は「架空の絵師」に登録してあります。同じ人なら、作者のページで 1 人にまとめられます。",
            new CreatorLookup(c, [], [new(pixiv, 2, "架空の絵師")]).Text);
    }

    [Fact]
    public void 保存したアイコンは裏で読み_読めたら出す() => UiThread.Run(async () =>
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(Path.Combine(folder, "creators"));
        WritePng(Path.Combine(folder, "creators", "5.img"), Colors.OrangeRed);
        var store = new Store(Path.Combine(folder, "collect.db"));
        var downloads = new DownloadService(store, System.Windows.Threading.Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder);
        var avatars = new CreatorAutoFill(folder, store, downloads, new PawchiveDirectory(folder, _ => { }));
        CreatorSummary Creator(long id) => new(id, "架空の作者", null, false, [], [], 0, 0, DateTimeOffset.Now, AvatarChecked: true, LinksChecked: true);

        var face = new CreatorFace(Creator(5));
        var other = new CreatorFace(Creator(5));
        var none = new CreatorFace(Creator(6));
        avatars.Apply(face);
        avatars.Apply(other);
        avatars.Apply(none);
        // 呼んだその場では読まない（頭文字の丸のまま）
        Assert.Null(face.Avatar);
        Assert.True(avatars.HasAvatar(5));
        Assert.False(avatars.HasAvatar(6));

        for (var i = 0; i < 100 && (face.Avatar is null || other.Avatar is null); i++)
            await Task.Delay(20);
        Assert.NotNull(face.Avatar);
        Assert.Same(face.Avatar, other.Avatar); // 同じ作者の顔はどれも同じ絵
        Assert.Equal(Visibility.Visible, face.AvatarVisibility);
        Assert.Null(none.Avatar);

        // 2 回目からは読んだものをその場で使う
        var again = new CreatorFace(Creator(5));
        avatars.Apply(again);
        Assert.Same(face.Avatar, again.Avatar);

        // 描いた絵が保存したアイコンの色になっている
        var image = new System.Windows.Controls.Image { Source = face.Avatar, Width = 32, Height = 32 };
        image.Measure(new Size(32, 32));
        image.Arrange(new Rect(0, 0, 32, 32));
        var bitmap = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(image);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(16, 16, 1, 1), pixel, 4, 0);
        Assert.Equal((Colors.OrangeRed.B, Colors.OrangeRed.G, Colors.OrangeRed.R), (pixel[0], pixel[1], pixel[2]));
    });

    private static void WritePng(string path, Color color)
    {
        var pixels = Enumerable.Range(0, 64 * 64).SelectMany(_ => new[] { color.B, color.G, color.R, (byte)255 }).ToArray();
        var source = BitmapSource.Create(64, 64, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }
}
