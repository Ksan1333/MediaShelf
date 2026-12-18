using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>サイトの作品の絵の取り直しと、マウスを乗せたときに見せるページの絵（2026-12-17）。ネットにはつながない。</summary>
[Collection(ViewCollection.Name)]
public sealed class SitePreviewTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Picture(string name, Color color)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, 300, 400));
        var bitmap = new RenderTargetBitmap(300, 400, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
        var path = _temp.Combine(name);
        using var file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    [Fact]
    public void HitomiPages_ReadsHashes_AndPicksEvenly()
    {
        var (a, b) = (new string('0', 61) + "abc", new string('1', 61) + "def");
        var pages = HitomiPages.Parse($"var galleryinfo = {{\"title\":\"架空\",\"files\":[{{\"hash\":\"{a}\"}},{{\"hash\":\"../x\"}},{{\"hash\":\"{b}\"}}]}};");
        Assert.Equal([a, b], pages);
        Assert.Empty(HitomiPages.Parse("<html>"));
        Assert.Equal($"https://tn.gold-usergeneratedcontent.net/webpsmalltn/c/ab/{a}.webp", HitomiPages.ThumbUrl(a, null));
        Assert.Equal("https://ltn.example.net/galleries/12.js", HitomiPages.GalleryUrl("12", "https://tn.example.net/webpbigtn/1/23/x.webp"));
        Assert.Equal([3, 6, 10, 13, 17, 20], HitomiPages.Pick(24, 6));
        Assert.Equal([1, 2], HitomiPages.Pick(3, 6));
        Assert.Empty(HitomiPages.Pick(1, 6));
    }

    /// <summary>1 回取れなかった絵も、間を置いて取り直す。取り直すときは、読めなかった控えを使わない。</summary>
    [Fact]
    public void MissingPicture_IsFetchedAgain() => UiThread.Run(async () =>
    {
        SiteItemsView.PictureRetry = TimeSpan.FromMilliseconds(30);
        var good = Picture("a.png", Colors.Red);
        var asked = new List<bool>();
        var view = new SiteItemsView(wide: true)
        {
            FetchPicture = (_, again) => { asked.Add(again); return Task.FromResult(asked.Count < 3 ? null : good); },
        };
        view.Show([("1", "https://rule34video.com/video/1/", "架空", "https://example.invalid/1.jpg", null, "3:21"), ("2", "https://rule34video.com/video/2/", "絵のない作品", null, null, null)], _ => { });
        await CollectWindow.WaitAsync(() => view.Tiles[0].Item.Picture is not null, "絵の取り直し");
        Assert.Equal([false, true, true], asked);
        Assert.Null(view.Tiles[1].Item.Picture);
        Assert.Equal(("3:21", null), (view.Tiles[0].Item.Time, view.Tiles[1].Item.Time));

        // 再生時間を絵の右下に重ねる（2026-12-18 ユーザー「rule34video で再生時間をだして」）。描いた絵を見られるように残す
        view.Width = 640;
        view.Height = 420;
        view.Measure(new Size(640, 420));
        view.Arrange(new Rect(0, 0, 640, 420));
        view.UpdateLayout();
        var shot = new RenderTargetBitmap(640, 420, 96, 96, PixelFormats.Pbgra32);
        var ground = new DrawingVisual();
        using (var dc = ground.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x24)), null, new Rect(0, 0, 640, 420));
        shot.Render(ground);
        shot.Render(view);
        var png = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", "site-item-time.png");
        Directory.CreateDirectory(Path.GetDirectoryName(png)!);
        using (var file = File.Create(png))
            new PngBitmapEncoder { Frames = { BitmapFrame.Create(shot) } }.Save(file);
    });

    /// <summary>乗せていると、ページの絵を順に見せて繰り返す。離れたら元の絵に戻り、通り過ぎただけなら取りに行かない。</summary>
    [Fact]
    public void Hovering_TurnsThePages_AndStopsWhenLeft() => UiThread.Run(async () =>
    {
        (SiteItemPreview.Delay, SiteItemPreview.PageTime) = (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(60));
        var paths = new[] { Picture("1.png", Colors.Red), Picture("2.png", Colors.Blue) };
        var asked = 0;
        var view = new SiteItemsView(wide: false) { FetchPicture = (_, _) => Task.FromResult<string?>(null), FetchPages = Pages };
        view.Show([("1", "https://hitomi.la/galleries/1.html", "架空", null, null, null), ("2", "https://hitomi.la/galleries/2.html", "架空 2", null, null, null)], _ => { });
        var tile = view.Tiles[0];

        view.Tiles[1].SetHover(true, new Point(60, 60));
        view.Tiles[1].SetHover(false, default);
        tile.SetHover(true, new Point(60, 60));
        var seen = new List<string>();
        await CollectWindow.WaitAsync(() =>
        {
            if (tile.Moving is { } now && seen.LastOrDefault() != now.Label)
                seen.Add(now.Label);
            return seen.Count >= 5 && seen.Distinct().Count() == 3; // PC が混んでいると、覗く合間の 1 枚を見逃すことがあるので、並びの細かい所までは見ない
        }, "ページの絵");
        Assert.Equal(["", "2 / 9", "5 / 9"], seen.Distinct().Order(StringComparer.Ordinal));
        Assert.Equal(1, asked); // 通り過ぎた作品の分は取りに行かない

        tile.SetHover(false, default);
        Assert.Null(tile.Moving);
        await Task.Delay(200);
        Assert.Null(tile.Moving);

        async IAsyncEnumerable<(string, string)> Pages(SiteItem item, [EnumeratorCancellation] CancellationToken ct)
        {
            asked++;
            await Task.Yield();
            yield return (paths[0], "2 / 9");
            yield return (paths[1], "5 / 9");
        }
    });

    [Fact]
    public async Task SaveGate_HoldsUntilReleased_OrTheLimit()
    {
        SaveGate.Hold(TimeSpan.FromSeconds(30));
        var waiting = SaveGate.WaitAsync(CancellationToken.None);
        Assert.False(waiting.IsCompleted);
        SaveGate.Release();
        await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        SaveGate.Hold(TimeSpan.FromMilliseconds(50));
        await SaveGate.WaitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(SaveGate.IsHeld);
    }
}
