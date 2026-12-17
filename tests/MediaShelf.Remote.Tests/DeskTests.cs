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
    public static async Task WithoutTheDesk_ThePhoneDoesNotShowIt()
    {
        await using var e = await Env.StartAsync();
        var dev = Env.Dev(await e.PairDevice());
        Check.False((bool)(await e.Get(dev, "/api/me")).Json()["desk"]!);
        Check.Eq((await e.Send(dev, "POST", "/api/desk/status", new JsonObject())).Status, HttpStatusCode.NotFound);
    }
}
