using System.Net;
using System.Text.Json.Nodes;

namespace MediaShelf.Remote.Tests;

/// <summary>コミケモードの API（2026-12-16 ユーザー希望「MediaShelfGOでもコミケモードを使いたい」）。サークルはすべて架空。</summary>
internal static class ComikeTests
{
    private static async Task<(Env Env, string Dev, DevComike Comike)> StartAsync()
    {
        DevComike? comike = null;
        var e = await Env.StartAsync((env, o) => Env.With(o, comike: comike = DevComike.Create(Path.Combine(env.Data.Path, "comike"), draw: false), marks: () => (false, true)));
        return (e, Env.Dev(await e.PairDevice()), comike!);
    }

    private static string Put(long id) => $"/api/comike/circles/{id}";

    [Test]
    public static async Task BoardHasFavoritesAndKnownArtists_AndIsReadAgainOnlyWhenItChanged()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        Check.Eq((await e.Get("anon", "/api/comike")).Status, HttpStatusCode.Unauthorized);
        var me = (await e.Get(dev, "/api/me")).Json();
        Check.True((bool)me["comike"]!, "ギャラリーに「コミケ」を出す印");
        Check.Eq(((bool)me["ratings"]!, (bool)me["bookmarks"]!), (false, true), "PC の設定で入れた印だけを出す");

        var r = await e.Get(dev, "/api/comike");
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        var j = r.Json();
        Check.Eq((string)j["event"]!, "C109");
        Check.Seq(j["days"]!.AsArray().Select(d => (string)d!["date"]!), ["2026-12-29", "2026-12-30", "2026-12-31"]);
        Check.Seq(j["halls"]!.AsArray().Select(h => (string)h!["id"]!), ["east123", "east7", "west12", "south12", "company"]);
        Check.Eq((int)j["allCount"]!, comike.Rows("C109").Count);
        Check.True((bool)j["genres"]!, "ジャンルの一覧を出せる印");
        var circles = j["circles"]!.AsArray();
        Check.True(circles.Any(c => c!["mark"] is not null), "お気に入り");
        Check.True(circles.Any(c => c!["mark"] is null && c["creator"] is not null), "お気に入りでない、作者別の人");
        Check.True(circles.All(c => c!["mark"] is not null || c["creator"] is not null), "どちらでもないサークルは入れない");
        Check.True(circles.All(c => c!["creator"] is null == c["creatorKey"] is null), "作者別の人には、手元の作品を聞くキー");
        var plain = circles.First(c => c!["memo"] is null && c["cut"] is null)!;
        Check.False(plain.AsObject().ContainsKey("memo"), "ないものは書かない");

        Check.Eq((await e.Get(dev, "/api/comike", ("If-None-Match", r.Header("ETag")!))).Status, HttpStatusCode.NotModified);
        Check.Eq((await e.Send(dev, "PUT", Put((long)plain["id"]!), new JsonObject { ["mark"] = "must" })).Status, HttpStatusCode.OK);
        Check.Eq((await e.Get(dev, "/api/comike", ("If-None-Match", r.Header("ETag")!))).Status, HttpStatusCode.OK, "変わったら読み直す");
        Check.Eq((await e.Get(dev, "/api/comike?event=c109")).Status, HttpStatusCode.OK);
        Check.Eq((await e.Get(dev, "/api/comike?event=..%2F..%2Fx")).Status, HttpStatusCode.NotFound, "知らない回はファイルの場所に使わせない");
    }

    /// <summary>会場の地図の絵（PC で入れたもの）：一覧に番号と元の投稿を付け、絵は 1 枚ずつ渡す。</summary>
    [Test]
    public static async Task VenuePictures_ComeWithTheBoard()
    {
        var (e, dev, _) = await StartAsync();
        await using var __ = e;
        var venue = (await e.Get(dev, "/api/comike")).Json()["venue"]!.AsArray().Single()!;
        Check.Eq(((string)venue["shot"]!, (string)venue["url"]!, (long)venue["at"]!), ("1-1", "https://example.com/venue", 1_798_416_000_000));
        Check.Eq((await e.Get(dev, "/api/comike/venue/1?v=1-1")).Header("Content-Type"), "image/jpeg");
        Check.Eq((await e.Get(dev, "/api/comike/venue/2")).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get("anon", "/api/comike/venue/1")).Status, HttpStatusCode.Unauthorized);
        var other = Uri.EscapeDataString(DevComike.Other);
        Check.False((await e.Get(dev, $"/api/comike?event={other}")).Json().AsObject().ContainsKey("venue"), "ない回には書かない");
        Check.Eq((await e.Get(dev, $"/api/comike/venue/1?event={other}")).Status, HttpStatusCode.NotFound, "ほかの回の絵");
    }

    /// <summary>コミケ以外の催し（2026-12-23 ユーザー希望「どんなイベントにも対応したい」）。</summary>
    [Test]
    public static async Task OtherEventsAreListed_WithTheirOwnCirclesMapAndMenus()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        var other = Uri.EscapeDataString(DevComike.Other);
        var events = (await e.Get(dev, "/api/comike")).Json()["events"]!.AsArray();
        Check.Seq(events.Select(x => (string)x!["id"]!), [DevComike.Event, DevComike.Other]);

        var j = (await e.Get(dev, $"/api/comike?event={other}")).Json();
        Check.Eq(((string)j["event"]!, (string)j["title"]!, j["days"]!.AsArray().Count, j["halls"]!.AsArray().Count), (DevComike.Other, "架空オンリー 3", 1, 1));
        Check.Eq((await e.Get(dev, $"/api/comike/all?event={other}")).Json()["rows"]!.AsArray().Count, comike.Rows(DevComike.Other).Count);
        Check.True((bool)(await e.Get(dev, $"/api/comike/map/all?event={other}")).Json()["area"]!, "場所の番号から描いた地図");
        Check.Eq((await e.Get(dev, "/api/comike/map/all")).Status, HttpStatusCode.NotFound, "ほかの回のホール");

        var with = j["circles"]!.AsArray().First(c => c!["shots"] is not null)!;
        var id = (long)with["id"]!;
        Check.Eq((await e.Get(dev, $"/api/comike/circles/{id}/menus/1?v=1-1&event={other}")).Header("Content-Type"), "image/jpeg");
async Task<string?> Made(string size) => (await e.Get(dev, $"/api/comike/circles/{id}/menus/1?v=1-1&event={other}{size}")).Header("ETag");
        Check.True(await Made("&size=100") != await Made(""), "一覧の枠に出す小さい絵は、別に作る");
        Check.Eq(await Made("&size=99999"), await Made(""), "いつもの大きさより大きくはしない");
        Check.Eq((await e.Get(dev, $"/api/comike/circles/{id}/menus/2?event={other}")).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get(dev, $"/api/comike/circles/{id}/menus/1")).Status, HttpStatusCode.NotFound, "ほかの回のサークル");
        Check.Eq((await e.Get("anon", $"/api/comike/circles/{id}/menus/1?event={other}")).Status, HttpStatusCode.Unauthorized);
        var sample = j["circles"]!.AsArray().First(c => c!["samples"] is not null)!;
        Check.Seq(sample["samples"]!.AsArray().Select(s => (string)s!), ["1-1", "2-1"]);
        Check.Eq((await e.Get(dev, $"/api/comike/circles/{(long)sample["id"]!}/samples/2?v=2-1&event={other}")).Header("Content-Type"), "image/jpeg");
        Check.Eq((await e.Get(dev, $"/api/comike/circles/{(long)sample["id"]!}/new/1?event={other}")).Status, HttpStatusCode.NotFound, "新刊はまだない");
        Check.Eq((await e.Get("anon", $"/api/comike/circles/{(long)sample["id"]!}/samples/2?event={other}")).Status, HttpStatusCode.Unauthorized);
        Check.Eq((string)(await e.Send(dev, "PUT", $"{Put(id)}?event={other}", new JsonObject { ["mark"] = "must" })).Json()["mark"]!, "must");
    }

    /// <summary>作者のアイコンと、同じ人のほかの日（2026-12-30 ユーザー希望）。</summary>
    [Test]
    public static async Task FacesAndOtherDays_ComeWithTheBoard()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        var circles = (await e.Get(dev, "/api/comike")).Json()["circles"]!.AsArray();
        var face = (string)circles.First(c => c!["face"] is not null)!["face"]!;
        var url = $"/api/comike/faces/{face.Split('-')[0]}";
        var got = await e.Get(dev, $"{url}?v={face}&event=C109");
        Check.Eq((got.Status, got.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"), got.Text);
        Check.True(got.Header("Cache-Control")!.Contains("immutable"), "版が付いていれば、変わるまで読み直さない");
        Check.False((await e.Get(dev, url)).Header("Cache-Control")!.Contains("immutable"));
        Check.Eq((await e.Get(dev, "/api/comike/faces/1")).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get("anon", url)).Status, HttpStatusCode.Unauthorized);
        Check.True(circles.Any(c => c!["mark"] is not null && c["face"] is null), "アイコンのない人は、名前の頭文字を出す");

        var twice = circles.First(c => c!["others"] is not null)!;
        var (id, day, place) = twice["others"]![0]!.AsArray() is { Count: 3 } o ? ((long)o[0]!, (int)o[1]!, (string)o[2]!) : default;
        var other = comike.Circle("C109", id)!;
        Check.Eq((day, place), (other.Day, other.Place));
        Check.True(day != (int)twice["day"]!);
    }

    [Test]
    public static async Task AllCirclesComeAsOneSmallList()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        var r = await e.Get(dev, "/api/comike/all?v=v1");
        Check.True(r.Header("Cache-Control")!.Contains("immutable"), "版が付いていれば、変わるまで読み直さない");
        Check.False((await e.Get(dev, "/api/comike/all")).Header("Cache-Control")!.Contains("immutable"));
        var j = r.Json();
        var rows = comike.Rows("C109");
        var read = j["rows"]!.AsArray();
        Check.Eq(read.Count, rows.Count);
        string At(string list, JsonNode? i) => (string)j[list]![(int)i!]!;
        foreach (var k in new[] { 0, 6, 777, rows.Count - 1 })
        {
            var (want, got) = (rows[k], read[k]!);
            Check.Eq(((long)got[0]!, (int)got[1]!, At("halls", got[2]), (string)got[3]!, (string)got[4]!), (want.Id, want.Day, want.Hall, want.Place, want.Name));
            Check.Eq(((string)got[5]!, At("genres", got[6]), (int)got[7]! == 1, (string)got[8]!), (want.Author, want.Genre, want.Adult, want.X ?? ""));
            Check.Seq(got.AsArray().Count > 9 ? got[9]!.AsArray().Select(o => At("originals", o)) : [], want.Originals);
        }
    }

    [Test]
    public static async Task MarksAndMemosAreSaved_AndAMemoThePhoneHasNotSeenIsKept()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        var id = comike.Rows("C109").First(r => comike.Circle("C109", r.Id) is { Mark: Shelf.ComikeMark.None }).Id;
        async Task<JsonNode> Save(JsonObject body)
        {
            var r = await e.Send(dev, "PUT", Put(id), body);
            Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
            return r.Json();
        }

        Check.Eq((string)(await Save(new() { ["mark"] = "want" }))["mark"]!, "want");
        var memo = await Save(new() { ["memo"] = "架空のメモ" });
        Check.Eq(((string)memo["mark"]!, (string)memo["memo"]!), ("want", "架空のメモ"), "送ったものだけが変わる");
        Check.Eq((string)(await Save(new() { ["mark"] = "must" }))["memo"]!, "架空のメモ");

        Check.Eq((string?)(await Save(new() { ["mark"] = "none", ["seenMemo"] = "" }))["mark"], "must", "見ていないメモがあれば、外さない");
        Check.Eq((string?)(await Save(new() { ["mark"] = "none", ["seenMemo"] = "架空のメモ" }))["mark"], null);
        Check.Eq((string)(await Save(new() { ["memo"] = "外したあとに届いたメモ" }))["mark"]!, "want", "メモをなくさない");

        // 買えたかの記録と「回った」も、送ったものだけが変わる。見ていない記録があれば外さない
        var buys = await Save(new() { ["buys"] = "✓ 買えた 1000円", ["visited"] = true, ["visitedAt"] = 1_798_510_000_000 });
        Check.Eq(((string)buys["buys"]!, (long)buys["visited"]!, (string)buys["memo"]!), ("✓ 買えた 1000円", 1_798_510_000_000, "外したあとに届いたメモ"), "回った時刻も、端末のもの");
        Check.Eq((await Save(new() { ["visited"] = false }))["visited"], null);
        Check.Eq((string?)(await Save(new() { ["mark"] = "none", ["seenMemo"] = "外したあとに届いたメモ" }))["mark"], "want", "見ていない記録があれば、外さない");
        Check.Eq((string?)(await Save(new() { ["mark"] = "none", ["seenMemo"] = "外したあとに届いたメモ", ["seenBuys"] = "✓ 買えた 1000円" }))["mark"], null);
        Check.Eq((await e.Send(dev, "PUT", Put(id), new JsonObject { ["buys"] = new string('あ', 10_001) })).Status, HttpStatusCode.BadRequest);

        var plan = await e.Send(dev, "PUT", "/api/comike/plan", new JsonObject { ["key"] = "first:2:e1", ["value"] = "30000" });
        Check.Eq((string)plan.Json()["plan"]!["first:2:e1"]!, "30000");
        Check.Eq((string)(await e.Get(dev, "/api/comike")).Json()["plan"]!["first:2:e1"]!, "30000");
        Check.Eq((await e.Send(dev, "PUT", "/api/comike/plan", new JsonObject { ["value"] = "1" })).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Send("anon", "PUT", "/api/comike/plan", new JsonObject { ["key"] = "must", ["value"] = "0" })).Status, HttpStatusCode.Unauthorized);

        Check.Eq((await e.Send(dev, "PUT", Put(id), new JsonObject())).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Send(dev, "PUT", Put(id), new JsonObject { ["mark"] = "best" })).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Send(dev, "PUT", Put(1), new JsonObject { ["mark"] = "want" })).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Send("anon", "PUT", Put(id), new JsonObject { ["mark"] = "want" })).Status, HttpStatusCode.Unauthorized);
    }

    /// <summary>スマホでの登録（2026-12-29 ユーザー希望「スマホでも登録できるようにしたい」）：URL と絵。</summary>
    [Test]
    public static async Task LinksAndPicturesAreRegisteredFromThePhone()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        var id = comike.Rows("C109").First(r => comike.Circle("C109", r.Id) is { Mark: Shelf.ComikeMark.None, Shots.Count: 0 }).Id;
        var linked = (await e.Send(dev, "PUT", Put(id), new JsonObject { ["links"] = "https://x.com/fic_new https://x.com/fic_new/status/2000000001" })).Json();
        Check.True(linked["links"]!.AsArray().Any(l => (string)l!["url"]! == "https://x.com/fic_new"));
        Check.True(linked["menus"]!.AsArray().Any(m => (string)m! == "https://x.com/fic_new/status/2000000001"));
        Check.Eq((await e.Send(dev, "PUT", Put(id), new JsonObject { ["links"] = new string('x', 10_001) })).Status, HttpStatusCode.BadRequest);

        async Task<Env.Res> Post(string who, string query, byte[] body, long circle = 0)
        {
            using var content = new ByteArrayContent(body);
            content.Headers.ContentType = new("image/jpeg");
            return await e.Call(who, "POST", $"{Put(circle == 0 ? id : circle)}/pictures?{query}", content);
        }
        var added = await Post(dev, "kind=menu&key=a", Samples.TinyJpeg);
        Check.Eq(added.Status, HttpStatusCode.OK, added.Text);
        Check.Eq(((string)added.Json()["mark"]!, added.Json()["shots"]!.AsArray().Count), ("want", 1));
        Check.Eq((await Post(dev, "kind=menu&key=a", Samples.TinyJpeg)).Json()["shots"]!.AsArray().Count, 1, "送り直した分は、2 枚にしない");
        Check.Eq((await e.Get(dev, $"{Put(id)}/menus/1")).Status, HttpStatusCode.OK);
        Check.True((await Post(dev, "kind=cut&key=b", Samples.TinyJpeg)).Json()["cut"] is not null);
        Check.Eq((await Post(dev, "kind=menu&key=c", [1, 2, 3])).Status, HttpStatusCode.BadRequest, "画像でない");
        Check.Eq((await Post(dev, "kind=poster&key=d", Samples.TinyJpeg)).Status, HttpStatusCode.BadRequest);
        Check.Eq((await Post(dev, "kind=menu", Samples.TinyJpeg)).Status, HttpStatusCode.BadRequest);
        Check.Eq((await Post(dev, "kind=menu&key=e", [])).Status, HttpStatusCode.BadRequest);
        Check.Eq((await Post(dev, "kind=menu&key=f", Samples.TinyJpeg, 1)).Status, HttpStatusCode.NotFound);
        Check.Eq((await Post("anon", "kind=menu&key=g", Samples.TinyJpeg)).Status, HttpStatusCode.Unauthorized);
    }

    [Test]
    public static async Task MapCutsAndWorkPictures()
    {
        var (e, dev, comike) = await StartAsync();
        await using var _ = e;
        var map = (await e.Get(dev, "/api/comike/map/west12?v=v1")).Json();
        Check.Eq(map["desks"]!.AsArray().Count, 9 * 48);
        Check.Eq((await e.Get(dev, "/api/comike/map/moon")).Status, HttpStatusCode.NotFound);

        var cut = comike.Board("C109").Circles.First(c => c.Cut is not null);
        var picture = await e.Get(dev, $"/api/comike/circles/{cut.Id}/cut?v={cut.Cut}");
        Check.Eq((picture.Status, picture.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"), picture.Status == HttpStatusCode.OK ? null : picture.Text);
        Check.Eq((await e.Get(dev, "/api/comike/circles/1/cut")).Status, HttpStatusCode.NotFound);

        var far = comike.Board("C109").Circles.First(c => c.Works.Any(w => !w.Saved));
        var one = (await e.Get(dev, $"/api/comike/circles/{far.Id}")).Json();
        Check.Eq((string)one["name"]!, far.Name);
        var work = one["works"]!.AsArray().First(w => w!["saved"] is null)!;
        var thumb = await e.Get(dev, $"/api/comike/circles/{far.Id}/works/{(string)work["key"]!}");
        Check.Eq((thumb.Status, thumb.Header("Content-Type")), (HttpStatusCode.OK, "image/jpeg"));
        Check.Eq(comike.Fetched, 1, "PC が持っていない絵は、見たときに取る");
        Check.Eq((await e.Get(dev, $"/api/comike/circles/{far.Id}/works/ffffffffff")).Status, HttpStatusCode.NotFound);
    }

    [Test]
    public static async Task WithoutComike_TheTabIsHidden()
    {
        await using var e = await Env.StartAsync();
        var dev = Env.Dev(await e.PairDevice());
        Check.False((bool)(await e.Get(dev, "/api/me")).Json()["comike"]!);
        var r = await e.Get(dev, "/api/comike");
        Check.Eq((r.Status, (string)r.Json()["error"]!), (HttpStatusCode.NotFound, "comike_unavailable"));
    }
}
