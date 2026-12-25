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
        public volatile bool Alive = true, Front, BlackWhenPrinted, CanFocus = true;
        public byte Shade = 90;
        public readonly List<(string Key, bool Down)> Keys = [];
        public readonly List<DateTime> KeyTimes = [];
        public readonly List<string> Pointer = [];
        public readonly List<string> Typed = [];
        public readonly List<bool> Shots = [];
        public int Focused, Woken;
        public volatile bool Locked;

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
            _ => { Interlocked.Increment(ref Focused); return CanFocus; },
            (k, d) => { lock (Keys) { Keys.Add((k, d)); KeyTimes.Add(DateTime.UtcNow); } },
            (_, act, x, y) => { lock (Pointer) Pointer.Add($"{act}:{x}:{y}"); },
            text => { lock (Typed) Typed.Add(text); },
            _ => 1234u,
            () => Locked,
            (pid, chunk, ct) =>
            {
                // 10 ms ぶん（240 コマ × 4 バイト）ずつ鳴らす
                while (!ct.IsCancellationRequested)
                {
                    chunk(new byte[960]);
                    Thread.Sleep(5);
                }
                return true;
            },
            () => Interlocked.Increment(ref Woken));
    }

    /// <summary>
    /// 2026-12-23 ユーザー「GOでゲームを起動するときPCがスリープだとなんか画面が前に出ない」：遊び始めたら画面を点け、ボタンを押さなくても、
    /// 窓が前に出るまで繰り返す（画面が点いたばかりのときは断られる）。前に出たら、もう取り返さない（PC で別の窓に替えた人の邪魔をしない）。
    /// </summary>
    [Fact]
    public async Task TheGame_ComesToTheFront_WithoutAButton()
    {
        var window = new FakeWindow { CanFocus = false };
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        await WaitAsync(() => window.Focused >= 2);
        Assert.Equal(1, window.Woken);
        window.CanFocus = true;
        var before = window.Focused;
        await WaitAsync(() => window.Focused > before);
        before = window.Focused;
        for (var i = 0; i < 12; i++)   // 見ている間（撮り続けるように、頼み続ける）
        {
            window.Shade++;
            await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
            await Task.Delay(100);
        }
        Assert.Equal(before, window.Focused);
    }

    /// <summary>画面の状態を Windows から読める（読むだけ。画面は変えない）。</summary>
    [Fact]
    public void TheDisplayState_CanBeRead() => Assert.InRange(ScreenPower.State() ?? 99, 0u, 2u);

    /// <summary>ロック中は前に出せないので試さず、解いたら前に出す。</summary>
    [Fact]
    public async Task ALockedPc_BringsTheGameToTheFront_OnceUnlocked()
    {
        var window = new FakeWindow { Locked = true };
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        await Task.Delay(700);
        Assert.Equal(0, window.Focused);
        window.Locked = false;
        await WaitAsync(() => window.Focused == 1);
    }

    [Fact]
    public async Task Frames_AreSentOnlyWhenTheWindowChanges()
    {
        var window = new FakeWindow();
        var desk = new FakeDesk(7);
        var player = new GamePlayer(desk, window.Windows, TimeSpan.FromMilliseconds(5));
        var first = await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        Assert.NotNull(first?.Jpeg);
        Assert.Equal([0xFF, 0xD8], first!.Jpeg![..2]);   // JPEG
        Assert.Equal("play-window", Assert.Single(desk.Asked).Op);

        var same = await player.FrameAsync("w1", first.Seq, 960, 75, CancellationToken.None);
        Assert.Equal((first.Seq, null), (same!.Seq, same.Jpeg));   // 変わらなければ送らない

        window.Shade = 200;
        var next = await player.FrameAsync("w1", first.Seq, 960, 75, CancellationToken.None);
        Assert.True(next!.Seq > first.Seq && next.Jpeg is not null);
        Assert.Single(desk.Asked);   // 窓は覚えている

        window.Alive = false;
        await WaitAsync(() => player.Running == 0);
        desk.Hwnd = 0;
        Assert.Null(await player.FrameAsync("w1", next.Seq, 960, 75, CancellationToken.None));   // 窓がなくなったら聞き直し、なければ null
    }

    [Fact]
    public async Task Keys_ArePressedOnce_AndLetGoWhenTheRepeatsStop()
    {
        var window = new FakeWindow();
        // PC が混んでいると、次の押し直しまでに 1.5 秒を超えることがある
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5), keyHold: TimeSpan.FromMinutes(5));
        Assert.Equal(PlayResult.Done, await player.InputAsync("w1", new PlayInput([new PlayKey("z", true)], null), CancellationToken.None));
        Assert.Equal(PlayResult.Done, await player.InputAsync("w1", new PlayInput([new PlayKey("z", true)], new PlayPointer("down", 0.5, 0.25)), CancellationToken.None));
        lock (window.Keys) Assert.Equal([("z", true)], window.Keys);   // 押し直しで重ねて押さない
        Assert.Equal(["down:0.5:0.25"], window.Pointer);
        Assert.True(window.Focused >= 2);   // キーは前にある窓に届くので、毎回ゲームを前に出す
        await player.InputAsync("w1", new PlayInput([new PlayKey("z", false)], null), CancellationToken.None);
        lock (window.Keys) Assert.Equal(("z", false), window.Keys[^1]);
        // x の押し直しが届かない（回線が切れた）：しばらくして離す
        player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.InputAsync("w1", new PlayInput([new PlayKey("x", true)], null), CancellationToken.None);
        await WaitAsync(() => { lock (window.Keys) return window.Keys.Contains(("x", false)); });
    }

    [Fact]
    public async Task BlackPrints_AreCopiedFromTheScreen_OnlyWhileTheGameIsInFront()
    {
        var window = new FakeWindow { BlackWhenPrinted = true };
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        await Task.Delay(200);
        lock (window.Shots) Assert.DoesNotContain(true, window.Shots);   // 前にない窓は、画面から写さない（重なった窓を写してしまう）
        window.Front = true;
        await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        await WaitAsync(() => { lock (window.Shots) return window.Shots.Contains(true); });
    }

    [Fact]
    public async Task ABriefBlackShot_KeepsTheLastFrame()
    {
        // 2026-12-18 ユーザー「やはりちらつきますね…送れなかった時は直前の画面をそのまま表示するとか」
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        var first = await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        window.BlackWhenPrinted = true;
        var next = player.FrameAsync("w1", first!.Seq, 960, 75, CancellationToken.None);
        Assert.NotSame(next, await Task.WhenAny(next, Task.Delay(600)));   // 1 秒までの真っ黒は送らない（前の絵のまま）
        Assert.NotNull((await next)!.Jpeg);   // 続けば暗転の場面として送る
    }

    [Fact]
    public async Task AQuickTap_IsHeldLongEnoughForTheGameToSee()
    {
        // 2026-12-18 ユーザー「ボタンがなんかイメージしてる通り効かなかったりする」：すぐ離すと 1 コマに 1 回キーを見るゲームが気づかない
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.InputAsync("w1", new PlayInput([new PlayKey("z", true)], null), CancellationToken.None);
        await player.InputAsync("w1", new PlayInput([new PlayKey("z", false)], null), CancellationToken.None);
        lock (window.Keys)
        {
            Assert.Equal([("z", true), ("z", false)], window.Keys);
            Assert.True(window.KeyTimes[1] - window.KeyTimes[0] >= GamePlayer.MinHold - TimeSpan.FromMilliseconds(5));
        }
    }

    [Fact]
    public async Task WhenTheGameCannotComeToTheFront_KeysAreNotPressed_ButLettingGoStillWorks()
    {
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.InputAsync("w1", new PlayInput([new PlayKey("shift", true)], null), CancellationToken.None);
        window.CanFocus = false;
        Assert.Equal(PlayResult.NotInFront, await player.InputAsync("w1", new PlayInput([new PlayKey("z", true)], null, "abc"), CancellationToken.None));
        Assert.Equal(PlayResult.NotInFront, await player.InputAsync("w1", new PlayInput([new PlayKey("shift", false)], null), CancellationToken.None));
        lock (window.Keys) Assert.Equal([("shift", true), ("shift", false)], window.Keys);   // ほかの窓に Z や文字を打たない
        Assert.Empty(window.Typed);
        window.CanFocus = true;
        await player.InputAsync("w1", new PlayInput([], null, "アルス"), CancellationToken.None);
        Assert.Equal(["アルス"], window.Typed);
    }

    [Fact]
    public async Task Release_LetsGoOfEverythingHeld()
    {
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        await player.InputAsync("w1", new PlayInput([new PlayKey("up", true), new PlayKey("shift", true)], new PlayPointer("down", 0.1, 0.2)), CancellationToken.None);
        player.Release("w1");
        lock (window.Keys) Assert.Equal(2, window.Keys.Count(k => !k.Down));
        lock (window.Pointer) Assert.Equal("up:0.1:0.2", window.Pointer[^1]);
    }

    [Fact]
    public async Task Audio_IsSentIn40MillisecondPieces()
    {
        var window = new FakeWindow();
        var player = new GamePlayer(new FakeDesk(7), window.Windows, TimeSpan.FromMilliseconds(5));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var got = new List<int>();
        await foreach (var chunk in player.AudioAsync("w1", stop.Token))
        {
            got.Add(chunk.Length);
            if (got.Count == 3)
                break;
        }
        Assert.All(got, n => Assert.True(n >= 24000 * 4 / 25));
    }

    [Fact]
    public async Task FrameNumbers_KeepGrowing_WhenTheGameIsStartedAgain()
    {
        // 起動し直すと窓が替わる。番号が戻ると、端末の「この番号より新しい絵」に合わず、絵が届かなくなる
        var window = new FakeWindow();
        var desk = new FakeDesk(7);
        var player = new GamePlayer(desk, window.Windows, TimeSpan.FromMilliseconds(5));
        var first = await player.FrameAsync("w1", 0, 960, 75, CancellationToken.None);
        window.Alive = false;
        await WaitAsync(() => player.Running == 0);
        (window.Alive, desk.Hwnd) = (true, 8);
        var again = await player.FrameAsync("w1", first!.Seq, 960, 75, CancellationToken.None);
        Assert.True(again!.Seq > first.Seq && again.Jpeg is not null);
    }

    private static async Task WaitAsync(Func<bool> done, TimeSpan? limit = null)
    {
        var until = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(30)); // ふだんはすぐ終わる（PC が混んでいるときだけ長く待つ）
        while (!done())
        {
            Assert.True(DateTime.UtcNow < until, "待ちきれませんでした");
            await Task.Delay(10);
        }
    }
}
