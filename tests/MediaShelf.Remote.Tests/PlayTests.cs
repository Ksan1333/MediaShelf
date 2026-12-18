using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;

namespace MediaShelf.Remote.Tests;

/// <summary>Go の中でゲームを遊ぶ（ADR 0022）。WebSocket 1 本で絵・音・状態を送り、キー・マウス・文字を受ける。PC の窓の代わりに、頼まれたことを覚えるだけのものを使う。</summary>
internal static class PlayTests
{
    private sealed class FakePlay : IGamePlay
    {
        public List<PlayInput> Inputs { get; } = [];
        public List<string> Released { get; } = [];
        public List<(int Side, int Quality)> Asked { get; } = [];
        public volatile bool Window = true;
        private long _seq;

        public bool IsLocked { get; set; }

        public async Task<PlayFrame?> FrameAsync(string workId, long after, int maxSide, int quality, CancellationToken ct)
        {
            lock (Asked) Asked.Add((maxSide, quality));
            await Task.Delay(20, ct);
            return Window ? new PlayFrame(Interlocked.Increment(ref _seq), [0xFF, 0xD8, 0xFF, 0xE0, 1, 2]) : null;
        }

        public Task<PlayResult> InputAsync(string workId, PlayInput input, CancellationToken ct)
        {
            lock (Inputs) Inputs.Add(input);
            return Task.FromResult(input.Keys.Any(k => k.Key == "f1") ? PlayResult.NotInFront : PlayResult.Done);
        }

        public async IAsyncEnumerable<byte[]> AudioAsync(string workId, [EnumeratorCancellation] CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(40, ct);
                yield return new byte[3840];
            }
        }

        public void Release(string workId)
        {
            lock (Released) Released.Add(workId);
        }
    }

    private static async Task<(Env Env, string Token, FakePlay Play)> StartAsync()
    {
        var play = new FakePlay();
        var e = await Env.StartAsync((_, o) => new RemoteOptions
        {
            DataDir = o.DataDir, CacheDir = o.CacheDir, OwnerKey = o.OwnerKey, Port = o.Port, LoopbackOnly = o.LoopbackOnly, Version = o.Version,
            PeerOverride = o.PeerOverride, TailscaleStatus = o.TailscaleStatus, Play = play,
        });
        return (e, await e.PairDevice(), play);
    }

    private static async Task<ClientWebSocket> ConnectAsync(Env e, string? token, string id = "w1", string? origin = null)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("X-Test-Peer", Env.Phone);
        if (token is not null) ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
        if (origin is not null) ws.Options.SetRequestHeader("Origin", origin);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{e.Server.Port}/api/play/ws?id={id}"), limit.Token);
        return ws;
    }

    private static Task SendAsync(ClientWebSocket ws, JsonObject message) =>
        ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>次の 1 つ（テキストなら JSON、バイナリならそのまま）。</summary>
    private static async Task<(JsonObject? Text, byte[]? Binary)> ReceiveAsync(ClientWebSocket ws)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[64 * 1024];
        var length = 0;
        ValueWebSocketReceiveResult r;
        do
        {
            r = await ws.ReceiveAsync(buffer.AsMemory(length), limit.Token);
            length += r.Count;
        } while (!r.EndOfMessage);
        return r.MessageType == WebSocketMessageType.Text ? ((JsonObject)JsonNode.Parse(Encoding.UTF8.GetString(buffer, 0, length))!, null) : (null, buffer[..length]);
    }

    private static async Task<T> UntilAsync<T>(ClientWebSocket ws, Func<(JsonObject? Text, byte[]? Binary), T?> pick) where T : class
    {
        for (var i = 0; i < 200; i++)
            if (pick(await ReceiveAsync(ws)) is { } found)
                return found;
        throw new AssertFailed("待っていたものが届きませんでした");
    }

    [Test]
    public static async Task Frames_Wait_ForTheTerminalToDrawThem()
    {
        var (e, token, play) = await StartAsync();
        await using var _ = e;
        Check.Eq((await e.Get("anon", "/api/play/ws?id=w1")).Status, HttpStatusCode.Unauthorized);
        using var ws = await ConnectAsync(e, token);
        await SendAsync(ws, new JsonObject { ["t"] = "hello", ["side"] = 99999, ["audio"] = false });
        var first = await UntilAsync(ws, m => m.Binary is [1, ..] b ? b : null);
        Check.Eq(first[5..].SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2 }), true, "[1][番号][JPEG]");
        var second = await UntilAsync(ws, m => m.Binary is [1, ..] b ? b : null);
        // 描いたと返事をしないうちは、2 枚より多くは送らない
        await Task.Delay(300);
        Check.Eq(play.Asked.Count <= 3, true, $"返事を待たずに {play.Asked.Count} 回撮った");
        await SendAsync(ws, new JsonObject { ["t"] = "ack", ["seq"] = BitConverter.ToInt32(first, 1) });
        await SendAsync(ws, new JsonObject { ["t"] = "ack", ["seq"] = BitConverter.ToInt32(second, 1) });
        await UntilAsync(ws, m => m.Binary is [1, ..] b ? b : null);
        lock (play.Asked) Check.Eq(play.Asked[^1], (1920, 75), "大きさは 1920 まで・はじめはいちばん上の段");
        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        await Task.Delay(200);
        Check.Eq(play.Released.Single(), "w1", "離れたら、押したままのキーを離す");
    }

    [Test]
    public static async Task Inputs_ArriveInOrder_AndOnlyKnownKeys()
    {
        var (e, token, play) = await StartAsync();
        await using var _ = e;
        using var ws = await ConnectAsync(e, token);
        JsonObject Key(string key, bool down) => new() { ["t"] = "in", ["keys"] = new JsonArray(new JsonObject { ["key"] = key, ["down"] = down }) };
        await SendAsync(ws, Key("z", true));
        await SendAsync(ws, Key("z", false));
        await SendAsync(ws, Key("lwin", true));   // Windows キーは押せない
        await SendAsync(ws, new JsonObject { ["t"] = "in", ["pointer"] = new JsonObject { ["act"] = "down", ["x"] = 1.5, ["y"] = 0 } });   // 窓の外
        await SendAsync(ws, new JsonObject { ["t"] = "in", ["pointer"] = new JsonObject { ["act"] = "down", ["x"] = 0.25, ["y"] = 1 } });
        await SendAsync(ws, new JsonObject { ["t"] = "in", ["text"] = "アルス" });
        await SendAsync(ws, new JsonObject { ["t"] = "in", ["text"] = "a\u0007" });   // 制御文字は打たない
        await SendAsync(ws, Key("f1", true));
        var warn = await UntilAsync(ws, m => m.Text is { } t && (string?)t["t"] == "warn" ? t : null);
        Check.Eq((string?)warn["code"], "front", "ゲームの窓を前に出せなければ知らせる");
        lock (play.Inputs)
        {
            Check.Eq(play.Inputs.Count, 5);
            Check.Eq((play.Inputs[0].Keys.Single(), play.Inputs[1].Keys.Single()), (new PlayKey("z", true), new PlayKey("z", false)), "押す・離すが入れ替わらない");
            Check.Eq(play.Inputs[2].Pointer, new PlayPointer("down", 0.25, 1));
            Check.Eq(play.Inputs[3].Text, "アルス");
        }
    }

    [Test]
    public static async Task State_AndAudio_AreSent()
    {
        var (e, token, play) = await StartAsync();
        await using var _ = e;
        play.IsLocked = true;
        using var ws = await ConnectAsync(e, token);
        var state = await UntilAsync(ws, m => m.Text is { } t && (string?)t["t"] == "state" ? t : null);
        Check.Eq((bool?)state["locked"], true, "PC がロックされていれば知らせる");
        await SendAsync(ws, new JsonObject { ["t"] = "hello", ["side"] = 800, ["audio"] = true });
        var pcm = await UntilAsync(ws, m => m.Binary is [2, ..] b ? b : null);
        Check.Eq(pcm.Length, 3841, "[2][PCM]");
        play.Window = false;
        await UntilAsync(ws, m => m.Text is { } t && (string?)t["t"] == "state" && (bool?)t["window"] == false ? t : null);
    }

    [Test]
    public static async Task OtherSites_CannotConnect()
    {
        var (e, token, _) = await StartAsync();
        await using var __ = e;
        var refused = false;
        try { using var ws = await ConnectAsync(e, token, origin: "https://example.invalid"); }
        catch (WebSocketException) { refused = true; }
        Check.Eq(refused, true, "ほかのサイトのページからはつなげない");
        using var same = await ConnectAsync(e, token, origin: $"http://127.0.0.1:{e.Server.Port}");
        Check.Eq(same.State, WebSocketState.Open);
    }

    [Test]
    public static async Task WithoutAPlayer_ItIsNotFound()
    {
        var e = await Env.StartAsync();
        await using var _ = e;
        var dev = Env.Dev(await e.PairDevice());
        Check.Eq((await e.Get(dev, "/api/play/ws?id=w1")).Status, HttpStatusCode.NotFound);
    }
}
