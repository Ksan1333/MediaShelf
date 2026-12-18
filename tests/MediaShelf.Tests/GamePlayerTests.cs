using System.Text.Json.Nodes;
using MediaShelf.App.Remote;
using MediaShelf.Platform;
using MediaShelf.Remote.Desk;

namespace MediaShelf.Tests;

/// <summary>Go の中でゲームを遊ぶ（ADR 0022）：撮る窓は本体に聞き、絵は変わったときだけ送り、キーは押し直しが止まったら離す。本物の窓は使わない。</summary>
public sealed class GamePlayerTests
{
    private sealed class FakeDesk(long hwnd) : IDesk
    {
        public long Hwnd { get; set; } = hwnd;
        public List<DeskRequest> Asked { get; } = [];

        public Task<DeskReply?> CallAsync(DeskRequest request, CancellationToken ct)
        {
            lock (Asked) Asked.Add(request);
            return Task.FromResult<DeskReply?>(new DeskReply(200, new JsonObject { ["hwnd"] = Hwnd }));
        }
    }

    private sealed class FakeWindow
    {
        public volatile bool Alive = true, Front, BlackWhenPrinted;
        public byte Shade = 90;
        public readonly List<(string Key, bool Down)> Keys = [];
        public readonly List<string> Pointer = [];
        public readonly List<bool> Shots = [];
        public int Focused;

        public GamePlayer.Windows Windows => new(
            _ => Alive,
            _ => Front,
            (_, screen) =>
            {
                lock (Shots) Shots.Add(screen);
                var pixels = new byte[64 * 48 * 4];
                if (!(BlackWhenPrinted && !screen))
                    Array.Fill(pixels, Shade);
                return new WindowFrame(pixels, 64, 48);
            },
            _ => { Interlocked.Increment(ref Focused); return true; },
            (k, d) => { lock (Keys) Keys.Add((k, d)); },
            (_, act, x, y) => { lock (Pointer) Pointer.Add($"{act}:{x}:{y}"); });
    }

    [Fact]
    public async Task Frames_AreSentOnlyWhenTheWindowChanges()
    {
        var window = new FakeWindow();
        var desk = new FakeDesk(7);
        var player = new GamePlayer(desk, window.Windows, TimeSpan.FromMilliseconds(5));
        var first = await player.FrameAsync("w1", 0, 960, CancellationToken.None);
        Assert.NotNull(first?.Jpeg);
        Assert.Equal([0xFF, 0xD8], first!.Jpeg![..2]);   // JPEG
        Assert.Equal("play-window", Assert.Single(desk.Asked).Op);

        var same = await player.FrameAsync("w1", first.Seq, 960, CancellationToken.None);
        Assert.Equal((first.Seq, null), (same!.Seq, same.Jpeg));   // 変わらなければ送らない

        window.Shade = 200;
        var next = await player.FrameAsync("w1", first.Seq, 960, CancellationToken.None);
        Assert.True(next!.Seq > first.Seq && next.Jpeg is not null);
        Assert.Single(desk.Asked);   // 窓は覚えている

        window.Alive = false;
        await WaitAsync(() => player.Running == 0);
        desk.Hwnd = 0;
        Assert.Null(await player.FrameAsync("w1", next.Seq, 960, CancellationToken.None));   // 窓がなくなったら聞き直し、なければ null
    }

    [Fact]
    public async Task Keys_ArePressedOnce_AndLetGoWhenTheRepeatsStop()
    {
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        Assert.True(await player.InputAsync("w1", new PlayInput([new PlayKey("z", true)], null), CancellationToken.None));
        Assert.True(await player.InputAsync("w1", new PlayInput([new PlayKey("z", true)], new PlayPointer("down", 0.5, 0.25)), CancellationToken.None));
        lock (window.Keys) Assert.Equal([("z", true)], window.Keys);   // 押し直しで重ねて押さない
        Assert.Equal(["down:0.5:0.25"], window.Pointer);
        Assert.True(window.Focused >= 2);   // キーは前にある窓に届くので、毎回ゲームを前に出す
        await player.InputAsync("w1", new PlayInput([new PlayKey("x", true)], null), CancellationToken.None);
        await player.InputAsync("w1", new PlayInput([new PlayKey("z", false)], null), CancellationToken.None);
        lock (window.Keys) Assert.Equal(("z", false), window.Keys[^1]);
        // x の押し直しが届かない（回線が切れた）：しばらくして離す
        await WaitAsync(() => { lock (window.Keys) return window.Keys.Contains(("x", false)); }, TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task BlackPrints_AreCopiedFromTheScreen_OnlyWhileTheGameIsInFront()
    {
        var window = new FakeWindow { BlackWhenPrinted = true };
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.FrameAsync("w1", 0, 960, CancellationToken.None);
        await Task.Delay(200);
        lock (window.Shots) Assert.DoesNotContain(true, window.Shots);   // 前にない窓は、画面から写さない（重なった窓を写してしまう）
        window.Front = true;
        await player.FrameAsync("w1", 0, 960, CancellationToken.None);
        await WaitAsync(() => { lock (window.Shots) return window.Shots.Contains(true); });
    }

    [Fact]
    public async Task ABriefBlackShot_KeepsTheLastFrame()
    {
        // 2026-12-18 ユーザー「やはりちらつきますね…送れなかった時は直前の画面をそのまま表示するとか」
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        var first = await player.FrameAsync("w1", 0, 960, CancellationToken.None);
        window.BlackWhenPrinted = true;
        var next = player.FrameAsync("w1", first!.Seq, 960, CancellationToken.None);
        Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(600)));   // 1 秒までの真っ黒は送らない（前の絵のまま）
        Assert.NotNull((await next)!.Jpeg);   // 続けば暗転の場面として送る
    }

    private static async Task WaitAsync(Func<bool> done, TimeSpan? limit = null)
    {
        var until = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(5));
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "待ちきれませんでした");
            await Task.Delay(10);
        }
    }
}
