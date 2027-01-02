using System.Net;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;

namespace MediaShelf.Remote.Tests;

/// <summary>整理と集めるの API（2026-12-17）。本体の代わりに、頼まれたことを覚えるだけのものを使う。</summary>
internal static class DeskTests
{
    private sealed class FakeDesk : IDesk
    {
        public List<DeskRequest> Asked { get; } = [];

        public Func<DeskRequest, DeskReply?> Answer { get; set; } = _ => new DeskReply(200, new JsonObject { ["message"] = "できました" });

        public Task<DeskReply?> CallAsync(DeskRequest request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request);
            return Task.FromResult(Answer(request));
        }
    }

    private static async Task<(Env Env, string Dev, FakeDesk Desk)> StartAsync()
    {
        var desk = new FakeDesk();
        var e = await Env.StartAsync((_, o) => new RemoteOptions
        {
            DataDir = o.DataDir, CacheDir = o.CacheDir, OwnerKey = o.OwnerKey, Port = o.Port, LoopbackOnly = o.LoopbackOnly, Version = o.Version,
            PeerOverride = o.PeerOverride, TailscaleStatus = o.TailscaleStatus, Desk = desk,
        });
        return (e, Env.Dev(await e.PairDevice()), desk);
    }

    [Test]
    public static async Task OnlyPairedDevicesCanAsk_AndOnlyKnownThings()
    {
        var (e, dev, desk) = await StartAsync();
        await using var _ = e;
        Check.Eq((await e.Send("anon", "POST", "/api/desk/delete", new JsonObject { ["ids"] = new JsonArray("a") })).Status, HttpStatusCode.Unauthorized);
        Check.Eq((await e.Get("anon", "/api/desk/thumb?id=a")).Status, HttpStatusCode.Unauthorized);
        Check.Eq((await e.Send(dev, "POST", "/api/desk/shutdown", new JsonObject())).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Get(dev, "/api/desk/delete?id=a")).Status, HttpStatusCode.NotFound, "変える操作は GET ではできない");
        Check.Eq(desk.Asked.Count, 0, "本体には何も渡らない");

        Check.True((bool)(await e.Get(dev, "/api/me")).Json()["desk"]!, "「整理」を出す印");
        var r = await e.Send(dev, "POST", "/api/desk/move", new JsonObject { ["ids"] = new JsonArray("a"), ["path"] = "架空" });
        Check.Eq(r.Status, HttpStatusCode.OK, r.Text);
        Check.Eq((string)r.Json()["message"]!, "できました");
        Check.Eq((desk.Asked.Single().Op, (string)desk.Asked.Single().Args["path"]!), ("move", "架空"));
    }

    /// <summary>作品を変え終わったら、漫画の棚も間を空けずに読み直す（2026-12-31 ユーザー指摘「すぐに一覧やギャラリーに反映されない」）。</summary>
    [Test]
    public static async Task AChange_RefreshesTheMangaShelf()
    {
        var desk = new FakeDesk();
        DevShelf shelf = null!;
        var e = await Env.StartAsync((env, o) => new RemoteOptions
        {
            DataDir = o.DataDir, CacheDir = o.CacheDir, OwnerKey = o.OwnerKey, Port = o.Port, LoopbackOnly = o.LoopbackOnly, Version = o.Version,
            PeerOverride = o.PeerOverride, TailscaleStatus = o.TailscaleStatus, Desk = desk, Shelf = shelf = DevShelf.Create(env.Data.Path, draw: false),
        });
        await using var _ = e;
        var dev = Env.Dev(await e.PairDevice());
        async Task Ask(string op, bool ok = true) =>
            Check.Eq((await e.Send(dev, "POST", $"/api/desk/{op}", new JsonObject { ["ids"] = new JsonArray("a") })).Status, ok ? HttpStatusCode.OK : HttpStatusCode.Conflict);

        await Ask("works");
        await Ask("status");
        Check.Eq(shelf.Refreshed, 0, "見るだけなら、読み直さない");
        await Ask("delete");
        await Ask("move");
        await Ask("undo");
        Check.Eq(shelf.Refreshed, 3);
        desk.Answer = _ => new DeskReply(409, new JsonObject { ["message"] = "架空の理由" });
        await Ask("delete", ok: false);
        Check.Eq(shelf.Refreshed, 3, "断られたら、変わっていない");
        desk.Answer = _ => new DeskReply(200, new JsonObject { ["known"] = true, ["done"] = false });
        await Ask("status");
        Check.Eq(shelf.Refreshed, 3, "まだ終わっていない");
        desk.Answer = _ => new DeskReply(200, new JsonObject { ["known"] = true, ["done"] = true });
        await Ask("status");
        Check.Eq(shelf.Refreshed, 4, "長い操作は、終わったと分かったとき");
    }

    [Test]
    public static async Task WakingAndRefusals_AreTold_WithoutLookingLikeAClosedPc()
    {
        var (e, dev, desk) = await StartAsync();
        await using var _ = e;
        desk.Answer = _ => null;
        var r = await e.Send(dev, "POST", "/api/desk/status", new JsonObject());
        Check.Eq((r.Status, (string)r.Json()["error"]!), (HttpStatusCode.Conflict, "desk_starting"));
        desk.Answer = _ => new DeskReply(409, new JsonObject { ["message"] = "架空の理由" });
        r = await e.Send(dev, "POST", "/api/desk/rename", new JsonObject());
        Check.Eq((r.Status, (string)r.Json()["error"]!, (string)r.Json()["message"]!), (HttpStatusCode.Conflict, "desk_refused", "架空の理由"));
        desk.Answer = _ => new DeskReply(503, []);
        Check.Eq((await e.Send(dev, "POST", "/api/desk/status", new JsonObject())).Status, HttpStatusCode.Conflict, "端末は 503 を、PC が閉じていると読む");
    }

    [Test]
    public static async Task MadeThings_CanBeOpenedLikeWorks()
    {
        var (e, dev, desk) = await StartAsync();
        await using var _ = e;
        var path = Path.Combine(e.Root.Path, "架空の生成.txt");
        File.WriteAllText(path, "できた絵");
        desk.Answer = q => new DeskReply(200, q.Op == "create-results" ? new JsonObject { ["items"] = new JsonArray(new JsonObject { ["id"] = "gen:1", ["single"] = true, ["place"] = path }) } : new JsonObject { ["op"] = q.Op });
        foreach (var op in new[] { "authors", "create", "create-start", "create-stop", "create-fit", "create-judge", "create-recipes", "create-keep", "play-state", "play-setup", "play-keys", "play-stop", "play-restart" })
            Check.Eq((string)(await e.Send(dev, "POST", $"/api/desk/{op}", new JsonObject())).Json()["op"]!, op);
        var item = (await e.Send(dev, "POST", "/api/desk/create-results", new JsonObject())).Json()["items"]![0]!;
        Check.True(item["place"] is null, "実際の場所は送らない");
        Check.Eq((await e.Get(dev, $"/api/file?root={(long)item["file"]!["root"]!}&path=")).Text, "できた絵");
        Check.Eq((await e.Send(dev, "POST", "/api/desk/play-window", new JsonObject())).Status, HttpStatusCode.NotFound, "撮る窓は、端末からは聞けない");
    }

    [Test]
    public static async Task PicturesAreGivenWithTheirType()
    {
        var (e, dev, desk) = await StartAsync();
        await using var _ = e;
        desk.Answer = q => q.Op == "thumb" ? new DeskReply(200, [], [0x89, 0x50, 0x4E, 0x47, 1]) : new DeskReply(404, new JsonObject { ["message"] = "絵がありません" });
        var r = await e.Get(dev, "/api/desk/thumb?id=a&v=1");
        Check.Eq((r.Status, r.Header("Content-Type")), (HttpStatusCode.OK, "image/png"));
        Check.Eq((string)desk.Asked.Single().Args["id"]!, "a");
        Check.Eq((await e.Get(dev, "/api/desk/pic?id=a&source=x")).Status, HttpStatusCode.NotFound);
    }

    [Test]
    public static async Task Works_CanBeOpened_ButOnlyTheOnesTheDeskGave_AndTheirPathsAreNotSent()
    {
        var (e, dev, desk) = await StartAsync();
        await using var _ = e;
        var folder = Directory.CreateDirectory(Path.Combine(e.Root.Path, "架空の棚")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(folder, "架空の絵の作品")).FullName;
        foreach (var name in new[] { "架空の音.mp3", "となりの作品.mp3", "束_1.txt", "束_2.txt", "束ねない.txt" })
            File.WriteAllText(Path.Combine(folder, name), name);
        File.WriteAllText(Path.Combine(inner, "1.txt"), "中身");
        JsonObject Work(string id, string place, bool single, params string[] files)
        {
            var w = new JsonObject { ["id"] = id, ["single"] = single, ["place"] = Path.Combine(folder, place) };
            if (files.Length > 0) w["files"] = new JsonArray([.. files.Select(f => (JsonNode)f)]);
            return w;
        }
        desk.Answer = _ => new DeskReply(200, new JsonObject { ["items"] = new JsonArray(Work("a", "架空の音.mp3", true), Work("b", "架空の絵の作品", false), Work("c", "束", false, "束_1.txt", "束_2.txt"), new JsonObject { ["id"] = "d", ["single"] = true, ["place"] = null }) });
        var r = await e.Send(dev, "POST", "/api/desk/works", new JsonObject());
        Check.False(r.Text.Contains("place") || r.Text.Contains(System.Text.Json.JsonEncodedText.Encode(folder).ToString()), "実際の場所は送らない");
        var items = (JsonArray)r.Json()["items"]!;
        JsonNode File_(int i) => items[i]!["file"]!;
        long Root(int i) => (long)File_(i)["root"]!;
        Check.Eq(((string)File_(0)["open"]!, (string)File_(0)["kind"]!, (string)File_(1)["kind"]!), ("audio", "file", "dir"));
        Check.True(items[3]!["file"] is null, "つながっていない作品は開けない");
        Check.Eq((await e.Get(dev, $"/api/file?root={Root(0)}&path=")).Text, "架空の音.mp3");
        // ファイルの作品から、隣のファイルへは行けない
        Check.True((await e.Get(dev, $"/api/file?root={Root(0)}&path={Uri.EscapeDataString("となりの作品.mp3")}")).Status != HttpStatusCode.OK);
        Check.True((await e.Get(dev, $"/api/file?root={Root(1)}&path={Uri.EscapeDataString("../となりの作品.mp3")}")).Status != HttpStatusCode.OK);
        Check.Eq((await e.Get(dev, $"/api/file?root={Root(1)}&path=1.txt")).Text, "中身");
        // 束は、その束のファイルだけ
        var list = (JsonArray)(await e.Get(dev, $"/api/list?root={Root(2)}&path=")).Json()["entries"]!;
        Check.Eq(string.Join(",", list.Select(x => (string)x!["name"]!)), "束_1.txt,束_2.txt");
        Check.Eq((await e.Get(dev, $"/api/file?root={Root(2)}&path={Uri.EscapeDataString("束_1.txt")}")).Status, HttpStatusCode.OK);
        Check.True((await e.Get(dev, $"/api/file?root={Root(2)}&path={Uri.EscapeDataString("束ねない.txt")}")).Status != HttpStatusCode.OK);
        // 公開フォルダーの一覧には出ない・書き込めない・つないでいない端末は開けない・R18 の設定を変えたら忘れる
        Check.Eq(((JsonArray)(await e.Get(dev, "/api/roots")).Json()["roots"]!).Count, 0);
        Check.Eq((await e.Send(dev, "POST", "/api/folder", new JsonObject { ["root"] = Root(1), ["dir"] = "", ["name"] = "架空" })).Status, HttpStatusCode.Forbidden);
        Check.Eq((await e.Get("anon", $"/api/file?root={Root(0)}&path=")).Status, HttpStatusCode.Unauthorized);
        e.Server.State.UpdateSettings(s => s with { ShelfHideR18 = !s.ShelfHideR18 });
        Check.Eq((await e.Get(dev, $"/api/file?root={Root(0)}&path=")).Status, HttpStatusCode.NotFound);
    }

    /// <summary>曲の聞き取りを頼む（2026-12-24）：PC の中の場所にするのはサーバーで、公開フォルダーの外は頼めない。端末から直に「hear」は頼めない。</summary>
    [Test]
    public static async Task Hear_SendsOnlyPlacesInsideTheSharedFolder()
    {
        var (env, _, desk) = await StartAsync();
        await using var e = env;
        var (root, token) = await e.Setup(false);
        var dev = Env.Dev(token);
        Directory.CreateDirectory(e.Root.Combine("架空の朗読"));
        File.WriteAllText(e.Root.Combine("架空の朗読", "01.mp3"), "x");
        desk.Answer = q => new DeskReply(200, new JsonObject { ["hearing"] = true, ["part"] = 0.45, ["paused"] = false });
        JsonObject At(string path) => new() { ["root"] = root, ["path"] = path, ["start"] = true };
        var r = await e.Send(dev, "POST", "/api/audio/hear", At("架空の朗読/01.mp3"));
        Check.Eq((r.Status, (bool)r.Json()["hearing"]!, (double)r.Json()["part"]!), (HttpStatusCode.OK, true, 0.45));
        Check.Eq((desk.Asked[^1].Op, (string?)desk.Asked[^1].Args["path"], (bool)desk.Asked[^1].Args["start"]!), ("hear", e.Root.Combine("架空の朗読", "01.mp3"), true));
        var asked = desk.Asked.Count;
        Check.Eq((await e.Send(dev, "POST", "/api/audio/hear", At("../x.mp3"))).Status, HttpStatusCode.BadRequest);
        Check.Eq((await e.Send(dev, "POST", "/api/audio/hear", At("架空の朗読/ない.mp3"))).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Send(dev, "POST", "/api/desk/hear", new JsonObject { ["path"] = "C:\\x.mp3" })).Status, HttpStatusCode.NotFound);
        Check.Eq((await e.Send("token:nothing", "POST", "/api/audio/hear", At("架空の朗読/01.mp3"))).Status, HttpStatusCode.Unauthorized);
        Check.Eq(desk.Asked.Count, asked);
        desk.Answer = _ => null;
        Check.Eq((string?)(await e.Send(dev, "POST", "/api/audio/hear", At("架空の朗読/01.mp3"))).Json()["error"], "desk_starting");
    }

    [Test]
    public static async Task WithoutTheDesk_ThePhoneDoesNotShowIt()
    {
        await using var e = await Env.StartAsync();
        var dev = Env.Dev(await e.PairDevice());
        Check.False((bool)(await e.Get(dev, "/api/me")).Json()["desk"]!);
        Check.Eq((await e.Send(dev, "POST", "/api/desk/status", new JsonObject())).Status, HttpStatusCode.NotFound);
    }
}
