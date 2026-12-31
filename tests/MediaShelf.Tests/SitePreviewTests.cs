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

    private string Picture(string name, Color color, int width = 300, int height = 400)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(color), null, new Rect(0, 0, width, height));
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(bitmap) } };
        var path = _temp.Combine(name);
        using var file = File.Create(path);
        encoder.Save(file);
        return path;
    }

    /// <summary>窓を出さずに並べて描き、見られるように残す。</summary>
    private static void Draw(SiteItemsView view, int width, int height, string name)
    {
        (view.Width, view.Height) = (width, height);
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        var shot = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var ground = new DrawingVisual();
        using (var dc = ground.RenderOpen())
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x24)), null, new Rect(0, 0, width, height));
        shot.Render(ground);
        shot.Render(view);
        var png = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", name);
        Directory.CreateDirectory(Path.GetDirectoryName(png)!);
        using var file = File.Create(png);
        new PngBitmapEncoder { Frames = { BitmapFrame.Create(shot) } }.Save(file);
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
        view.Show([new SiteFound("1", "https://rule34video.com/video/1/", "架空", "https://example.invalid/1.jpg", null, "3:21"), new SiteFound("2", "https://rule34video.com/video/2/", "絵のない作品", null, null, null)], _ => { });
        await CollectWindow.WaitAsync(() => view.Tiles[0].Item.Picture is not null, "絵の取り直し");
        Assert.Equal([false, true, true], asked);
        Assert.Null(view.Tiles[1].Item.Picture);
        Assert.Equal(("3:21", null), (view.Tiles[0].Item.Time, view.Tiles[1].Item.Time));

        // 再生時間を絵の右下に重ねる（2026-12-18 ユーザー「rule34video で再生時間をだして」）。描いた絵を見られるように残す
        Draw(view, 640, 420, "site-item-time.png");
    });

    /// <summary>hitomi.la は、絵の形に合わせて行をそろえ、ページ数と作者を出す（2026-12-18 ユーザー希望）。</summary>
    [Fact]
    public void Hitomi_FitsPictureShapes_AndShowsPagesAndAuthors() => UiThread.Run(async () =>
    {
        var shapes = new (int W, int H)[] { (300, 420), (420, 300), (300, 300), (300, 430), (640, 360), (300, 400), (300, 420), (500, 300), (200, 700), (300, 420), (300, 410) };
        var paths = shapes.Select((s, i) => Picture($"h{i}.png", Color.FromRgb((byte)(60 + i * 15), 90, (byte)(200 - i * 12)), s.W, s.H)).ToList();
        var asked = new List<string>();
        var view = new SiteItemsView(wide: false, fits: true, authors: true)
        {
            FetchPicture = (item, _) => Task.FromResult<string?>(paths[int.Parse(item.Id)]),
            FetchGallery = (item, _) =>
            {
                asked.Add(item.Id);
                return Task.FromResult(item.Id == "3" ? null : new HitomiGallery([.. Enumerable.Repeat("x", 20 + int.Parse(item.Id))], "記録の作者", null, item.Id == "2" ? null : new DateTimeOffset(2019, 3, 4, 12, 0, 0, TimeSpan.Zero)));
            },
        };
        view.Show([.. shapes.Select((_, i) => new SiteFound($"{i}", $"https://hitomi.la/galleries/{i}.html",
            $"架空の漫画 {i}" + (i == 4 ? " とても長い題名のときに 2 行で切れるかを見るための見本の題名をさらに長くして、どこまでも続くようにしたもの" : ""),
            $"https://example.invalid/{i}.webp", Author: i == 1 ? null : "架空の作者"))], made => made[6].SetState(false, true, null));
        Draw(view, 1000, 1100, "site-hitomi-before.png");
        await CollectWindow.WaitAsync(() => view.Tiles.All(t => t.Item.Picture is not null) && asked.Count >= 12, "絵とページ数");
        Draw(view, 1000, 1100, "site-hitomi.png");

        Assert.Equal(("21ページ", "記録の作者"), (view.Tiles[1].Item.LengthText, view.Tiles[1].Item.Author)); // 一覧に作者がなければ、記録から
        Assert.Equal("架空の作者", view.Tiles[0].Item.Author);
        Assert.Equal(("2019/3/4", "", ""), (view.Tiles[1].Item.PostedText, view.Tiles[2].Item.PostedText, view.Tiles[3].Item.PostedText)); // 投稿日。記録になければ出さない
        Assert.Contains("2019/3/4", (string)view.Tiles[1].ToolTip, StringComparison.Ordinal);
        Assert.Equal(("", 2), (view.Tiles[3].Item.LengthText, asked.Count(a => a == "3"))); // 読めなければ 2 回まで
        var places = view.Tiles.Select(t => (At: t.TranslatePoint(default, view), t.ActualWidth, Height: t.ActualHeight - SiteItemTile.CaptionHeightOf(true))).ToList();
        foreach (var row in places.GroupBy(p => p.At.Y))
            Assert.Single(row.Select(p => p.Height).Distinct()); // 行の中は同じ高さ
        for (var i = 0; i < places.Count; i++)
        {
            if (i != 8) // 極端に細長い絵だけは、切って見せる
                Assert.InRange(places[i].ActualWidth / places[i].Height, shapes[i].W / (double)shapes[i].H - 0.04, shapes[i].W / (double)shapes[i].H + 0.04);
        }
    });

    /// <summary>Pawchive も絵の形に合わせて並べ（2026-12-19 ユーザー希望）、作者と投稿日を出す（2026-12-31 ユーザー希望）。絵のない投稿も混ざる。</summary>
    [Fact]
    public void Pawchive_FitsPictureShapes_AndShowsAuthorsAndDates() => UiThread.Run(async () =>
    {
        var shapes = new (int W, int H)[] { (400, 500), (420, 420), (600, 420), (400, 640), (0, 0), (640, 360), (400, 480), (420, 420), (400, 500) };
        var paths = shapes.Select((s, i) => s.W == 0 ? null : Picture($"p{i}.png", Color.FromRgb((byte)(40 + i * 12), (byte)(150 - i * 8), 120), s.W, s.H)).ToList();
        var view = new SiteItemsView(wide: false, fits: true, authors: true) { FetchPicture = (item, _) => Task.FromResult(paths[int.Parse(item.Id)]) };
        view.Show([.. shapes.Select((s, i) => new SiteFound($"{i}", $"https://example.invalid/{i}", $"架空の投稿 {i}", s.W == 0 ? null : $"https://example.invalid/{i}.jpg",
            Author: i == 2 ? null : i == 3 ? "とても長い名前の架空の作者とそのなかまたち" : "架空の作者", Posted: SiteFound.ReadPosted("2019-03-04 23:05:00")))], _ => { });
        Draw(view, 1000, 800, "site-pawchive.png");
        await CollectWindow.WaitAsync(() => view.Tiles.All(t => t.Item.Picture is not null || t.Item.HasNoPicture), "絵");
        Draw(view, 1000, 800, "site-pawchive.png");
        for (var i = 0; i < shapes.Length; i++)
        {
            if (shapes[i].W > 0)
                Assert.Equal(shapes[i].W / (double)shapes[i].H, view.Tiles[i].ActualWidth / (view.Tiles[i].ActualHeight - SiteItemTile.CaptionHeightOf(true)), 0.04);
        }
        Assert.All(view.Tiles, t => Assert.Equal("2019/3/4", t.Item.PostedText));
        Assert.Contains("2019/3/4 23:05 に投稿", (string)view.Tiles[0].ToolTip, StringComparison.Ordinal);
    });

    /// <summary>ページに書いてある投稿の日時。サイトに出ている日のままにする（時差は直さない）。</summary>
    [Theory]
    [InlineData("2019-12-30 15:04:05", "2019/12/30")]
    [InlineData("2019-12-30T23:59:59.123", "2019/12/30")]
    [InlineData("2019-12-30 00:01", "2019/12/30")]
    [InlineData("2019-12-30", "2019/12/30")]
    [InlineData("3 日前", "")]
    [InlineData("0000-00-00 00:00:00", "")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void PostedDate_IsTheOneOnTheSite(string? text, string expected) => Assert.Equal(expected, SiteFound.DayText(SiteFound.ReadPosted(text)));

    /// <summary>今年の投稿は、年を省く。</summary>
    [Fact]
    public void PostedDate_OmitsThisYear() => Assert.Equal("1/2", SiteFound.DayText(SiteFound.ReadPosted($"{DateTime.Now.Year}-01-02 12:00:00")));

    /// <summary>Pawchive の作者の一覧の控えは、古くてもそのまま名前に使う（取りに行くのは、載っていない作者がいるときだけ）。</summary>
    [Fact]
    public void PawchiveNames_ComeFromTheCopyOnThisPc() => UiThread.Run(async () =>
    {
        var path = _temp.Combine("cache", "pawchive-creators.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """[{"service":"patreon","id":"100","name":" 架空の作者 "},{"service":"fanbox","id":"100","name":"べつの作者"}]""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-40));
        var lines = new List<string>();
        var names = new PawchiveDirectory(_temp.Path, lines.Add);
        var both = await Task.WhenAll(names.GetAsync(fresh: false), names.GetAsync(fresh: false));
        Assert.Same(both[0], both[1]);
        Assert.Single(lines); // 読むのは 1 回
        Assert.Equal(("架空の作者", "べつの作者", null, null), (both[0]!.NameOf("patreon.100.700101"), both[0]!.NameOf("fanbox.100.1"), both[0]!.NameOf("patreon.999.1"), both[0]!.NameOf("700101")));
    });

    /// <summary>保存済みは、この一覧で保存したものも、届いたらすぐ灰色にする。隠すのは、並べたときに保存済みだったものだけ（2026-12-19 ユーザー希望）。</summary>
    [Fact]
    public void SavedWorks_TurnGray_EvenWhenSavedHere()
    {
        SiteItem Made(bool reviewed, bool saved)
        {
            var item = new SiteItem(new SiteFound("1", "https://example.invalid/1", "架空"));
            item.SetState(reviewed, saved, null);
            return item;
        }
        var here = Made(false, false);
        here.IsTouched = true;
        here.SetState(true, false, null);
        Assert.False(here.IsDimmed);
        here.SetState(true, true, null);
        Assert.Equal((true, false, "保存済み"), (here.IsDimmed, here.IsHidable, here.StatusText));
        var before = Made(true, true);
        Assert.Equal((true, true), (before.IsDimmed, before.IsHidable));
    }

    [Fact]
    public void SiteRows_FillTheWidth_InOrder_WithoutOverlap()
    {
        var random = new Random(5);
        foreach (var width in new[] { 120.0, 400, 987, 1600, 2500 })
        {
            List<double?> aspects = [.. Enumerable.Range(0, 60).Select(i => i % 9 == 0 ? (double?)null : 0.3 + random.NextDouble() * 2.5)];
            var places = SiteRows.Place(aspects, width, 14, 63);
            Assert.Equal(60, places.Count);
            var rows = places.GroupBy(p => p.Top).ToList();
            Assert.All(rows, r => Assert.True(r.Max(p => p.Right) <= width + 0.01));
            Assert.All(rows.SkipLast(1).Where(_ => width >= 987), r => Assert.Equal(width, r.Max(p => p.Right), 2));
            Assert.All(rows, r => Assert.All(r.Zip(r.Skip(1)), p => Assert.Equal(p.First.Right + 14, p.Second.Left, 2)));
            Assert.All(rows.Zip(rows.Skip(1)), p => Assert.Equal(p.First.First().Bottom + 14, p.Second.Key, 2));
        }
        Assert.Empty(SiteRows.Place([], 1000, 14, 63));
    }

    [Fact]
    public void HitomiGallery_ReadsPagesAuthorsAndShape()
    {
        var hash = new string('0', 61) + "abc";
        var file = $"{{\"hash\":\"{hash}\",\"width\":1000,\"height\":2000}}";
        var both = HitomiPages.ParseGallery($"var galleryinfo = {{\"artists\":[{{\"artist\":\"aaa\"}},{{\"artist\":\"bbb\"}}],\"groups\":[{{\"group\":\"g\"}}],\"files\":[{file},{file}]}}")!;
        Assert.Equal((2, "aaa・bbb", 0.5), (both.Pages.Count, both.Author, both.Aspect!.Value));
        Assert.Empty(both.Accounts!);
        // 作家とサークルのアカウント（作者のページのアドレスから。よく消す作者なら、作品のページを開かずに止める）
        var known = HitomiPages.ParseGallery("var galleryinfo = {\"artists\":[{\"artist\":\"sample artist\",\"url\":\"/artist/sample%20artist-all.html\"},{\"artist\":\"x\",\"url\":\"https://example.com/\"}],"
            + "\"groups\":[{\"group\":\"sample\",\"url\":\"/group/sample-all.html\"}],\"files\":[]}")!;
        Assert.Equal([CreatorAccounts.Parse("https://hitomi.la/artist/sample%20artist-japanese.html")!.AccountId, "group/sample"], known.Accounts!);
        var group = HitomiPages.ParseGallery($"var galleryinfo = {{\"artists\":null,\"groups\":[{{\"group\":\"g\"}}],\"files\":[{{\"hash\":\"{hash}\"}}]}}")!;
        Assert.Equal("g", group.Author);
        Assert.Null(group.Aspect);
        Assert.Null(group.Posted);
        // 投稿した日時は、時差が「-06」の形。秒の下が付くこともある
        DateTimeOffset? Posted(string date) => HitomiPages.ParseGallery($"var galleryinfo = {{\"date\":{date},\"files\":[]}}")!.Posted;
        Assert.Equal(new DateTimeOffset(2022, 1, 15, 22, 28, 0, TimeSpan.FromHours(-6)), Posted("\"2022-01-15 22:28:00-06\""));
        Assert.Equal(new DateTimeOffset(2016, 3, 27, 13, 37, 33, 612, TimeSpan.FromHours(-5)), Posted("\"2016-03-27 13:37:33.612-05\""));
        Assert.Null(Posted("null"));
        Assert.Null(Posted("\"いつか\""));
        Assert.Null(HitomiPages.ParseGallery("<html>"));
        Assert.Null(HitomiPages.ParseGallery("var galleryinfo = {\"files\":[]}")!.Author);
    }

    /// <summary>乗せていると、ページの絵を順に見せて繰り返す。離れたら元の絵に戻り、通り過ぎただけなら取りに行かない。</summary>
    [Fact]
    public void Hovering_TurnsThePages_AndStopsWhenLeft() => UiThread.Run(async () =>
    {
        (SiteItemPreview.Delay, SiteItemPreview.PageTime) = (TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(60));
        var paths = new[] { Picture("1.png", Colors.Red), Picture("2.png", Colors.Blue) };
        var asked = 0;
        var view = new SiteItemsView(wide: false) { FetchPicture = (_, _) => Task.FromResult<string?>(null), FetchPages = Pages };
        view.Show([new SiteFound("1", "https://hitomi.la/galleries/1.html", "架空", null, null, null), new SiteFound("2", "https://hitomi.la/galleries/2.html", "架空 2", null, null, null)], _ => { });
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
