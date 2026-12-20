using System.Net;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Shelf;

namespace MediaShelf.Remote.Tests;

/// <summary>シリーズのまとめ（設計書 5.1）と棚の API（4.2〜4.4）。名前はすべて架空。</summary>
internal static class ShelfTests
{
    private static void Mark(string title, string baseTitle, double? n, string? label)
    {
        var m = SeriesGrouper.Parse(title);
        Check.Eq((m.BaseTitle, m.Number, m.Label), (baseTitle, n, label), title);
    }

    [Test]
    public static void VolumeMarksAreFound()
    {
        Mark("星図の測量士 第1巻", "星図の測量士", 1, "第1巻");
        Mark("星図の測量士 第3巻（再録版）", "星図の測量士", 3, "第3巻(再録版)");
        Mark("星図の測量士　第１２巻", "星図の測量士", 12, "第12巻");
        Mark("星図の測量士 第三巻", "星図の測量士", 3, "第三巻");
        Mark("星図の測量士 第十二巻", "星図の測量士", 12, "第十二巻");
        Mark("きのこ探偵の事件簿 7巻", "きのこ探偵の事件簿", 7, "7巻");
        Mark("夜行列車アンソロジー vol.2", "夜行列車アンソロジー", 2, "vol.2");
        Mark("夜行列車アンソロジー Vol 3", "夜行列車アンソロジー", 3, "Vol 3");
        Mark("Night Train v01", "Night Train", 1, "v01");
        Mark("灯台の記録 (4)", "灯台の記録", 4, "(4)");
        Mark("灯台の記録［5］", "灯台の記録", 5, "[5]");
        Mark("灯台の記録 03", "灯台の記録", 3, "03");
        Mark("灯台の記録03", "灯台の記録", 3, "03");
        Mark("第七書架の司書 上", "第七書架の司書", 1, "上");
        Mark("第七書架の司書 下巻", "第七書架の司書", 3, "下巻");
        Mark("第七書架の司書下巻", "第七書架の司書", 3, "下巻");
        Mark("海辺の自販機 前編", "海辺の自販機", 1, "前編");
        Mark("海辺の自販機 後編", "海辺の自販機", 3, "後編");
        Mark("きのこ探偵の事件簿 完", "きのこ探偵の事件簿", SeriesGrouper.LastNumber, "完");
        Mark("きのこ探偵の事件簿 最終巻", "きのこ探偵の事件簿", SeriesGrouper.LastNumber, "最終巻");
        // 巻の印ではないもの
        Mark("屋上の天文部", "屋上の天文部", null, null);
        Mark("1984", "1984", null, null);
        Mark("海の上", "海の上", null, null);
        Mark("第七書架の司書", "第七書架の司書", null, null);
        Mark("第3巻", "第3巻", null, null);
        Check.Eq(SeriesGrouper.KanjiNumber("二十"), 20);
        Check.Eq(SeriesGrouper.KanjiNumber("十九"), 19);
        Check.Eq(SeriesGrouper.KanjiNumber("九"), 9);
        Check.Eq(SeriesGrouper.KanjiNumber("十十"), null);
    }

    private static ShelfWork W(string id, string title, string? author, string? folder, int daysAgo = 0)
        => new(id, title, author, [], folder, 10, true, DevShelf.Now - TimeSpan.FromDays(daysAgo), "v");

    [Test]
    public static void SeriesAreGroupedByKeyAndAuthorOrFolder()
    {
        var works = new[]
        {
            W("a1", "星図の測量士 第2巻", "灯台工房", @"E:\a"),
            W("a2", "星図の測量士 第1巻", "灯台工房", @"E:\b"),
            W("a3", "星図の測量士 第1巻（再録版）", "灯台工房", @"E:\c", daysAgo: -1),
            W("b1", "星図の測量士 第1巻", "別のサークル", @"E:\x"),   // 作者もフォルダーも違う：別のシリーズにはならない（1 冊だけ）
            W("c1", "海辺の自販機 前編", null, @"E:\umi"),
            W("c2", "海辺の自販機 後編", null, @"E:\umi"),           // 作者がなくても同じフォルダー
            W("d1", "屋上の天文部", "星見サークル", @"E:\d"),
            W("e1", "灯台の記録 2", "灯台工房", @"E:\e"),
        };
        var (series, singles) = SeriesGrouper.Group(works, []);
        Check.Eq(series.Count, 2);
        var star = series.Single(s => s.Title == "星図の測量士");
        Check.Seq(star.Volumes.Select(v => v.Work.Id), ["a2", "a3", "a1"], "巻の番号の順。同じ番号は先に入ったほうが先");
        Check.Seq(star.Volumes.Select(v => v.Duplicate), [false, true, false], "ぶつかった巻に重複の印");
        Check.Eq(star.Author, "灯台工房");
        var umi = series.Single(s => s.Title == "海辺の自販機");
        Check.Seq(umi.Volumes.Select(v => v.Label), ["前編", "後編"]);
        Check.Seq(singles.Select(w => w.Id).Order(), ["b1", "d1", "e1"]);
        // シリーズの ID は作者（かフォルダー）とシリーズの鍵から決まり、並べ直しても変わらない
        var (again, _) = SeriesGrouper.Group([.. works.Reverse()], []);
        Check.Eq(again.Single(s => s.Title == "星図の測量士").Id, star.Id);
    }

    [Test]
    public static void ManualEditsWinOverAutomaticGrouping()
    {
        var works = new[]
        {
            W("a1", "星図の測量士 第1巻", "灯台工房", null),
            W("a2", "星図の測量士 第2巻", "灯台工房", null),
            W("x1", "灯台守の一年", "灯台工房", null),
            W("x2", "灯台守の二年目", "灯台工房", null),
        };
        var ov = new List<SeriesOverride>
        {
            new("a2", null, null, null, Excluded: true),
            new("x1", "m1", "灯台守", 1, false),
            new("x2", "m1", "灯台守", 2, false),
        };
        var (series, singles) = SeriesGrouper.Group(works, ov);
        var manual = series.Single();
        Check.Eq((manual.Id, manual.Title, manual.Manual), ("m1", "灯台守", true));
        Check.Seq(manual.Volumes.Select(v => v.Work.Id), ["x1", "x2"]);
        Check.Seq(singles.Select(w => w.Id).Order(), ["a1", "a2"], "外した巻があると、残りの 1 冊はシリーズにならない");
    }

    [Test]
    public static async Task Memories_AreOpenedOneByOne_AndTheirPathsAreNotSent()
    {
        using var shelfDir = new TempDir();
        var shelf = DevShelf.Create(shelfDir.Path, draw: false);
        await using var e = await Env.StartAsync((_, o) => Env.With(o, shelf: shelf));
        var dev = Env.Dev(await e.PairDevice());
        Check.Eq((await e.Get("anon", "/api/shelf/memories")).Status, HttpStatusCode.Unauthorized);
        Check.Eq((await e.Get(dev, "/api/shelf/memories")).Text, "null", "今日の分がない");

        var place = Path.Combine(shelfDir.Path, "架空の写真.jpg");
        File.WriteAllText(place, "中身");
        File.WriteAllText(Path.Combine(shelfDir.Path, "となり.jpg"), "となり");
        shelf.Past = new("1年前の今日", [new("p1", "架空の写真", false, new DateTime(2025, 12, 19, 10, 0, 0), DevShelf.Now, place, 6, "v1")]);
        var r = await e.Get(dev, "/api/shelf/memories");
        Check.False(r.Text.Contains("place") || r.Text.Contains(System.Text.Json.JsonEncodedText.Encode(shelfDir.Path).ToString()), "実際の場所は送らない");
        var item = r.Json()["items"]![0]!;
        Check.Eq(((string)item["kind"]!, (int)item["year"]!, (string)item["taken"]!, (string)item["file"]!["kind"]!), ("image", 2025, "2025-12-19T10:00:00", "image"));
        var root = (long)item["file"]!["root"]!;
        Check.Eq((await e.Get(dev, $"/api/file?root={root}&path=")).Text, "中身");
        Check.True((await e.Get(dev, $"/api/file?root={root}&path={Env.Enc("../となり.jpg")}")).Status != HttpStatusCode.OK, "隣のファイルへは行けない");
        Check.Eq((await e.Get(dev, "/api/shelf/memories/p1/thumb")).Status, HttpStatusCode.OK);
        Check.Eq((await e.Get(dev, "/api/shelf/memories/w1/thumb")).Status, HttpStatusCode.NotFound, "出していないものの絵は渡さない");
    }

    [Test]
    public static async Task ShelfApiMatchesTheScreens()
    {
        using var shelfDir = new TempDir();
        var shelf = DevShelf.Create(shelfDir.Path, draw: false);
        await using var e = await Env.StartAsync((_, o) => Env.With(o, shelf: shelf));
        var token = await e.PairDevice();
        var dev = Env.Dev(token);
        Check.Eq((await e.Get("anon", "/api/shelf/works")).Status, HttpStatusCode.Unauthorized);
        var media = (await e.Get(dev, "/api/shelf/media")).Json();
        Check.Eq((string?)media[0]!["id"], "manga");
        Check.Eq(((string?)media[0]!["kind"], ((JsonArray)media[0]!["folders"]!).Count), ("manga", 0), "メディアの設定がない棚は、漫画の 1 つだけ");
        Check.Eq((await e.Get(dev, "/api/shelf/media/manga/thumb")).Status, HttpStatusCode.NotFound);

        var list = (await e.Get(dev, "/api/shelf/works?group=series&sort=recent")).Json();
        var items = (JsonArray)list["items"]!;
        Check.Eq(items.Count, 5 + 6, "シリーズ 5 つと 1 冊ものの 6 冊");
        Check.Eq((string?)items[0]!["title"], "星図の測量士", "最近読んだ順（3 巻を 0.1 日前に読んだ）");
        var star = items[0]!;
        Check.Eq(((string?)star["type"], (int?)star["count"], (int?)star["finishedCount"], (string?)star["state"]), ("series", 5, 2, "reading"));
        Check.Eq((string?)star["next"]!["id"], "w3", "続きの巻は読みかけの巻");
        var sid = (string)star["id"]!;
        var byTitle = (JsonArray)(await e.Get(dev, "/api/shelf/works?sort=title")).Json()["items"]!;
        Check.Eq(byTitle.Count, 11);
        var q = (JsonArray)(await e.Get(dev, $"/api/shelf/works?q={Env.Enc("ミステリー")}")).Json()["items"]!;
        Check.Seq(q.Select(i => (string)i!["title"]!), ["きのこ探偵の事件簿"], "タグで探せる");
        var finished = (JsonArray)(await e.Get(dev, "/api/shelf/works?filter=finished&group=none")).Json()["items"]!;
        Check.Seq(finished.Select(i => (string)i!["id"]!).Order(), ["w1", "w2", "w7"]);

        var s = (await e.Get(dev, $"/api/shelf/series/{sid}")).Json();
        var vols = (JsonArray)s["volumes"]!;
        Check.Eq(vols.Count, 6);
        Check.Eq(((string?)vols[3]!["series"]!["label"], (bool?)vols[3]!["series"]!["duplicate"]), ("第3巻(再録版)", true));

        var w = (await e.Get(dev, "/api/shelf/works/w3")).Json();
        Check.Eq(((string?)w["next"]!["id"], (string?)w["next"]!["label"]), ("w5", "第4巻"), "次の巻は重複を飛ばす");
        Check.Eq(((string?)w["prev"]!["id"], (string?)w["prev"]!["label"]), ("w2", "第2巻"), "前の巻（2026-12-02）");
        Check.Eq((await e.Get(dev, "/api/shelf/works/w1")).Json()["prev"] is null, true, "1 巻目に前の巻はない");
        var pages = (await e.Get(dev, "/api/shelf/works/w3/pages")).Json();
        Check.Eq(((int?)pages["count"], ((JsonArray)pages["names"]!).Count, (bool?)pages["rtl"]), (28, 28, true));

        var page = await e.Get(dev, "/api/shelf/works/w3/pages/0");
        Check.Eq((page.Status, page.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"));
        Check.True(page.Header("Cache-Control")!.Contains("immutable"));
        Check.Eq((await e.Get(dev, "/api/shelf/works/w3/pages/0", ("If-None-Match", page.Header("ETag")!))).Status, HttpStatusCode.NotModified);
        Check.Eq((await e.Get(dev, "/api/shelf/works/w3/pages/99")).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get(dev, "/api/shelf/works/nothing")).Status, HttpStatusCode.NotFound);

        var pkg = (await e.Get(dev, "/api/shelf/works/w3/package?profile=compact")).Json();
        Check.Eq(((JsonArray)pkg["pages"]!).Count, 28);
        Check.True(((string)pkg["pages"]![0]!["url"]!).EndsWith("?w=1800&q=80", StringComparison.Ordinal));
        Check.True((long)pkg["size"]! > 0);

        // 続きから：端末の時計が 1 時間進んでいても、送った時刻との差で直す
        var now = DateTimeOffset.UtcNow;
        var r = await e.Send(dev, "PUT", "/api/shelf/works/w4/progress", new JsonObject
        {
            ["page"] = 5, ["finished"] = false, ["clientTime"] = (now + TimeSpan.FromHours(1) - TimeSpan.FromMinutes(2)).ToString("o"), ["sentAt"] = (now + TimeSpan.FromHours(1)).ToString("o"),
        });
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        var saved = DateTimeOffset.Parse((string)r.Json()["updatedAt"]!, System.Globalization.CultureInfo.InvariantCulture);
        Check.True(Math.Abs((saved - (now - TimeSpan.FromMinutes(2))).TotalSeconds) < 10, $"時計のずれを直す: {saved:o}");
        // 古い続きからは、新しいものを上書きしない
        r = await e.Send(dev, "PUT", "/api/shelf/works/w4/progress", new JsonObject { ["page"] = 1, ["clientTime"] = (now - TimeSpan.FromDays(1)).ToString("o"), ["sentAt"] = now.ToString("o") });
        Check.Eq((int?)r.Json()["page"], 5);
        var recent = (await e.Get(dev, "/api/shelf/recent")).Json();
        Check.Eq((string?)recent["id"], "w4");

        var b = (await e.Call(dev, "POST", "/api/shelf/works/w4/bookmarks/7")).Json();
        Check.Seq(((JsonArray)b).Select(x => (int)x!), [7]);
        b = (await e.Call(dev, "DELETE", "/api/shelf/works/w4/bookmarks/7")).Json();
        Check.Eq(((JsonArray)b).Count, 0);

        // 手直し：シリーズから外すと 1 冊ものとして出る
        r = await e.Send(dev, "POST", "/api/shelf/series/edit", new JsonObject { ["action"] = "exclude", ["workIds"] = new JsonArray("w11") });
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        var after = (JsonArray)(await e.Get(dev, "/api/shelf/works?sort=title")).Json()["items"]!;
        Check.Eq(after.Count, 12);
        Check.Eq((await e.Send(dev, "POST", "/api/shelf/series/edit", new JsonObject { ["action"] = "nothing", ["workIds"] = new JsonArray("w1") })).Status, HttpStatusCode.BadRequest);

        if (Samples.Ffmpeg is not null)
        {
            var thumb = await e.Get(dev, "/api/shelf/works/w3/thumb?size=240&q=70");
            Check.Eq((thumb.Status, thumb.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"), thumb.Text);
            var small = await e.Get(dev, "/api/shelf/works/w3/pages/2?w=1280&q=70");
            Check.Eq((small.Status, small.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"), small.Text);
        }

        // 棚がなければ 503
        await using var none = await Env.StartAsync();
        var t2 = await none.PairDevice();
        var na = await none.Get(Env.Dev(t2), "/api/shelf/works");
        Check.Eq((na.Status, (string?)na.Json()["error"]), (HttpStatusCode.ServiceUnavailable, "shelf_unavailable"));
    }
}

/// <summary>2026-11-30: Pocket の本で「どのフォルダーを読むか」選ぶ一覧（/api/shelf/folders）と、フォルダーで絞った棚。名前はすべて架空。</summary>
internal static class ShelfFolderTests
{
    private sealed class FolderShelf(IReadOnlyList<ShelfWork> works) : IShelf
    {
        public string Revision => "r1";
        public IReadOnlyList<ShelfWork> Works() => works;
        public IReadOnlyDictionary<string, ShelfProgress> AllProgress() => new Dictionary<string, ShelfProgress>();
        public void SaveProgress(string workId, ShelfProgress progress) { }
        public IReadOnlyList<int> Bookmarks(string workId) => [];
        public void SetBookmark(string workId, int page, bool on) { }
        public IReadOnlyList<string> PageNames(string workId) => [];
        public IReadOnlyList<long> PageSizes(string workId) => [];
        public IReadOnlyList<int> SinglePages(string workId) => [];
        public Task<byte[]?> PageAsync(string workId, int index, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<byte[]?> CoverAsync(string workId, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public IReadOnlyList<SeriesOverride> SeriesOverrides() => [];
        public void SaveSeriesOverride(SeriesOverride o) { }
        public string RootName(string rootId) => rootId == "r1" ? "架空のマンガ" : "架空の同人誌";
    }

    private static ShelfWork W(string id, string title, string folder)
        => new(id, title, null, [], folder, 10, true, DevShelf.Now, "v");

    [Test]
    public static void FoldersListTheTreeAndTheShelfIsNarrowedByFolder()
    {
        var svc = new ShelfService(new FolderShelf([
            W("a", "星図の測量士 第1巻", @"r1/作者^灯台工房\星図の測量士"),
            W("b", "星図の測量士 第2巻", @"r1/作者^灯台工房\星図の測量士"),
            W("c", "灯台の記録", @"r1/作者^灯台工房"),
            W("d", "屋上の天文部", "r1/"),
            W("e", "海辺の自販機", @"r2/夏"),
        ]));
        var top = svc.Folders(null);
        Check.Seq(top["folders"]!.AsArray().Select(f => ((string)f!["name"]!, (int)f["count"]!)), [("架空のマンガ", 4), ("架空の同人誌", 1)]);
        var root = top["folders"]!.AsArray().Single(f => (string)f!["name"]! == "架空のマンガ")!;
        Check.Eq((string)root["id"]!, "r1/");
        var inRoot = svc.Folders("r1/");
        Check.Eq((int)inRoot["here"]!, 1, "ルートのすぐ下の作品");
        Check.Seq(inRoot["folders"]!.AsArray().Select(f => ((string)f!["id"]!, (int)f["count"]!)), [(@"r1/作者^灯台工房", 3)]);
        var author = svc.Folders(@"r1/作者^灯台工房");
        Check.Seq(author["path"]!.AsArray().Select(p => (string)p!["name"]!), ["架空のマンガ", "作者^灯台工房"]);
        Check.Seq(author["folders"]!.AsArray().Select(f => (string)f!["name"]!), ["星図の測量士"]);

        static List<string> Titles(JsonObject o) => [.. o["items"]!.AsArray().Select(i => (string)i!["title"]!).Order(StringComparer.Ordinal)];
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, @"r1/作者^灯台工房")), ["星図の測量士", "灯台の記録"]); // 下のフォルダーも入る。巻はシリーズにまとまる
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, @"r1/作者^灯台工房\星図の測量士")), ["星図の測量士"]);
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, "r2/")), ["海辺の自販機"]);
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, [@"r1/作者^灯台工房\星図の測量士", "r2/"])), ["星図の測量士", "海辺の自販機"]); // いくつかのフォルダー（2026-12-01）
        Check.Eq(Titles(svc.List(null, "title", null, null, 0, 100, (string?)null)).Count, 4, "絞らなければ全部（シリーズ 1・1 冊 3）");
        Check.Eq(Titles(svc.List(null, "title", null, null, 0, 100, @"R1/作者^灯台工房\星図の測量士")).Count, 1, "大文字小文字を問わない");
        // じかにあるものだけ（2026-12-01。下のフォルダーは /api/shelf/folders で出す）
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, [@"r1/作者^灯台工房"], exact: true)), ["灯台の記録"]);
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, ["r1/"], exact: true)), ["屋上の天文部"]);
        Check.Seq(Titles(svc.List(null, "title", null, null, 0, 100, [@"r1/作者^灯台工房\星図の測量士"], exact: true)), ["星図の測量士"]);
        // 表紙の道には版が付く（端末が長く覚えてよい）
        var one = svc.List(null, "title", "none", null, 0, 100, ["r1/"], exact: true)["items"]!.AsArray().Single()!;
        Check.Eq((string)one["cover"]!, "/api/shelf/works/d/thumb?v=v");
    }
}

/// <summary>2026-12-02 ユーザー「読む時に巻数でわけてほしい」：まとめた書庫の巻を、ページの API で端末に渡す。名前はすべて架空。</summary>
internal static class ShelfBundleTests
{
    private sealed class BundleShelf : IShelf
    {
        public string Revision => "r1";
        public IReadOnlyList<ShelfWork> Works() => [new("b", "架空の長編", null, [], "r1/", 30, true, DevShelf.Now, "v"), new("s", "架空の短編", null, [], "r1/", 8, true, DevShelf.Now, "v")];
        public IReadOnlyDictionary<string, ShelfProgress> AllProgress() => new Dictionary<string, ShelfProgress>();
        public void SaveProgress(string workId, ShelfProgress progress) { }
        public IReadOnlyList<int> Bookmarks(string workId) => [];
        public void SetBookmark(string workId, int page, bool on) { }
        public IReadOnlyList<string> PageNames(string workId) => [.. Enumerable.Range(0, workId == "b" ? 30 : 8).Select(i => $"{i}.jpg")];
        public IReadOnlyList<long> PageSizes(string workId) => [];
        public IReadOnlyList<int> SinglePages(string workId) => [0];
        public Task<byte[]?> PageAsync(string workId, int index, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public Task<byte[]?> CoverAsync(string workId, CancellationToken ct) => Task.FromResult<byte[]?>(null);
        public IReadOnlyList<SeriesOverride> SeriesOverrides() => [];
        public void SaveSeriesOverride(SeriesOverride o) { }
        public IReadOnlyList<ShelfBookVolume> BookVolumes(string workId)
            => workId == "b" ? [new("第1巻", 0, 12), new("第2巻", 12, 10), new("第3巻", 22, 8)] : [];
    }

    [Test]
    public static void PagesTellTheVolumesOfABundle()
    {
        var svc = new ShelfService(new BundleShelf());
        var b = svc.Pages(svc.Work("b")!);
        Check.Seq(b["volumes"]!.AsArray().Select(v => ((string)v!["label"]!, (int)v["first"]!, (int)v["count"]!)), [("第1巻", 0, 12), ("第2巻", 12, 10), ("第3巻", 22, 8)]);
        Check.Eq((int)b["count"]!, 30, "ページの数と番号は書庫の全体のまま");
        Check.Eq(svc.Pages(svc.Work("s")!)["volumes"] is null, true, "ふつうの本には付けない");
    }
}
