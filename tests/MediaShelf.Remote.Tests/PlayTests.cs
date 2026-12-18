using System.Net;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;

namespace MediaShelf.Remote.Tests;

/// <summary>Go の中でゲームを遊ぶ API（ADR 0022）。PC の窓の代わりに、頼まれたことを覚えるだけのものを使う。</summary>
internal static class PlayTests
{
    private sealed class FakePlay : IGamePlay
    {
        public List<(string Id, long After, int Side)> Frames { get; } = [];
        public List<PlayInput> Inputs { get; } = [];
        public PlayFrame? Next { get; set; } = new(3, [0xFF, 0xD8, 0xFF, 0xE0, 1, 2]);

        public Task<PlayFrame?> FrameAsync(string workId, long after, int maxSide, CancellationToken ct)
        {
            Frames.Add((workId, after, maxSide));
            return Task.FromResult(Next);
        }

        public Task<bool> InputAsync(string workId, PlayInput input, CancellationToken ct)
        {
            Inputs.Add(input);
            return Task.FromResult(Next is not null);
        }
    }

    private static async Task<(Env Env, string Dev, FakePlay Play)> StartAsync()
    {
        var play = new FakePlay();
        var e = await Env.StartAsync((_, o) => new RemoteOptions
        {
            DataDir = o.DataDir, CacheDir = o.CacheDir, OwnerKey = o.OwnerKey, Port = o.Port, LoopbackOnly = o.LoopbackOnly, Version = o.Version,
            PeerOverride = o.PeerOverride, TailscaleStatus = o.TailscaleStatus, Play = play,
        });
        return (e, Env.Dev(await e.PairDevice()), play);
    }

    [Test]
    public static async Task Frames_AreJpeg_AndUnchangedIsNoContent()
    {
        var (e, dev, play) = await StartAsync();
        await using var _ = e;
        Check.Eq((await e.Get("anon", "/api/play/frame?id=w1")).Status, HttpStatusCode.Unauthorized);
        var r = await e.Get(dev, "/api/play/frame?id=w1&after=2&side=99999");
        Check.Eq((r.Status, r.Header("Content-Type"), r.Header("X-Frame")), (HttpStatusCode.OK, "image/jpeg", "3"));
        Check.Eq(play.Frames.Single(), ("w1", 2L, 1920), "大きさは 1920 までにする");
        play.Next = new PlayFrame(3, null);
        Check.Eq((await e.Get(dev, "/api/play/frame?id=w1&after=3")).Status, HttpStatusCode.NoContent);
        play.Next = null;
        var none = await e.Get(dev, "/api/play/frame?id=w1");
        Check.Eq((none.Status, (string)none.Json()["error"]!), (HttpStatusCode.Conflict, "no_window"));
        Check.Eq((await e.Get(dev, "/api/play/frame")).Status, HttpStatusCode.BadRequest);
    }

    [Test]
    public static async Task Input_TakesOnlyKnownKeys_AndPointsInsideTheWindow()
    {
        var (e, dev, play) = await StartAsync();
        await using var _ = e;
        JsonObject Body(JsonNode? keys = null, JsonNode? pointer = null) => new() { ["id"] = "w1", ["keys"] = keys, ["pointer"] = pointer };
        Check.Eq((await e.Send("anon", "POST", "/api/play/input", Body(new JsonArray(new JsonObject { ["key"] = "z", ["down"] = true })))).Status, HttpStatusCode.Unauthorized);
        var ok = await e.Send(dev, "POST", "/api/play/input", Body(new JsonArray(new JsonObject { ["key"] = "z", ["down"] = true }), new JsonObject { ["act"] = "down", ["x"] = 0.25, ["y"] = 1 }));
        Check.Eq(ok.Status, HttpStatusCode.OK, ok.Text);
        var got = play.Inputs.Single();
        Check.Eq((got.Keys.Single(), got.Pointer), (new PlayKey("z", true), new PlayPointer("down", 0.25, 1)));
        Check.Eq((await e.Send(dev, "POST", "/api/play/input", Body(new JsonArray(new JsonObject { ["key"] = "f4", ["down"] = true })))).Status, HttpStatusCode.BadRequest, "決めたキーのほかは押せない");
        Check.Eq((await e.Send(dev, "POST", "/api/play/input", Body(pointer: new JsonObject { ["act"] = "down", ["x"] = 1.5, ["y"] = 0 }))).Status, HttpStatusCode.BadRequest, "窓の外は押せない");
        Check.Eq((await e.Send(dev, "POST", "/api/play/input", Body(pointer: new JsonObject { ["act"] = "right", ["x"] = 0, ["y"] = 0 }))).Status, HttpStatusCode.BadRequest);
        Check.Eq(play.Inputs.Count, 1);
        play.Next = null;
        Check.Eq((await e.Send(dev, "POST", "/api/play/input", Body(new JsonArray()))).Status, HttpStatusCode.Conflict);
    }

    [Test]
    public static async Task WithoutAPlayer_ItIsNotFound()
    {
        var e = await Env.StartAsync();
        await using var _ = e;
        var dev = Env.Dev(await e.PairDevice());
        Check.Eq((await e.Get(dev, "/api/play/frame?id=w1")).Status, HttpStatusCode.NotFound);
    }
}
