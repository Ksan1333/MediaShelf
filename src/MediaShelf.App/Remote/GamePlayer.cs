using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MediaShelf.Platform;
using MediaShelf.Remote.Desk;
using SkiaSharp;

namespace MediaShelf.App.Remote;

/// <summary>
/// Go の中でゲームを遊ぶ（2026-12-18 ユーザー「SunshineとMoonlightはなくして、アプリで完結するようにしてほしい」。ADR 0022）。
/// スマホから見るサーバーのプロセスで動く。窓は本体に聞き（play-window。Go から起動したゲームの窓だけを答える）、その窓だけを撮って JPEG にし、
/// そのプロセス（と子のプロセス）の音だけを拾う。撮るのは、端末が絵を頼んでいる間だけ（5 秒頼まれなければ止める）。絵が変わらなければ送らない。
/// キーは押している間、端末が 0.5 秒おきに押し直しを送る。届かなくなったら（回線が切れたなど）1.5 秒で離す（押しっぱなしにしない）。
/// </summary>
internal sealed class GamePlayer(IDesk desk, GamePlayer.Windows? windows = null, TimeSpan? interval = null, TimeSpan? keyHold = null) : IGamePlay
{
    /// <summary>窓・入力・音の操作（テストで差し替える）。</summary>
    internal sealed record Windows(
        Func<nint, bool> IsAlive,
        Func<nint, bool> IsFront,
        Func<nint, bool, WindowFrame?> Capture,
        Func<nint, bool> Focus,
        Action<string, bool> Key,
        Action<nint, string, double, double> Pointer,
        Action<string> Text,
        Func<nint, uint> ProcessOf,
        Func<bool> IsLocked,
        Func<uint, Action<byte[]>, CancellationToken, bool> Audio,
        Action? WakeScreen = null,
        Action? KeepScreenOn = null);

    internal static readonly Windows Real = new(
        GameWindows.IsAlive, GameWindows.IsFront, GameWindows.Capture, GameWindows.Focus, GameWindows.Key, GameWindows.Pointer,
        GameWindows.Text, GameWindows.ProcessOf, GameWindows.IsLocked, GameAudio.Capture,
        () => ScreenPower.Wake(TimeSpan.FromSeconds(5)), ScreenPower.KeepOn);

    /// <summary>絵を頼まれなくなってから撮るのをやめるまで。</summary>
    internal static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);

    /// <summary>押し直しが届かなくなってからキーを離すまで。</summary>
    internal static readonly TimeSpan KeyHold = TimeSpan.FromSeconds(1.5);

    /// <summary>変わらない絵を待つ長さ（過ぎたら「変わっていない」と返す）。</summary>
    internal static readonly TimeSpan FrameWait = TimeSpan.FromSeconds(1.5);

    /// <summary>真っ黒がこれより短ければ、ゲームの絵ではなく撮りそこないとみて送らない。</summary>
    internal static readonly TimeSpan BlackHold = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 押してから離すまでの最も短い長さ。すぐ離すと、1 コマに 1 回キーを見るゲームは押されたことに気づかない
    /// （2026-12-18 ユーザー「ボタンがなんかイメージしてる通り効かなかったりする」）。
    /// </summary>
    internal static readonly TimeSpan MinHold = TimeSpan.FromMilliseconds(60);

    /// <summary>
    /// 遊び始めてから、ゲームの窓を前に出し直す長さと間（2026-12-23 ユーザー「GOでゲームを起動するときPCがスリープだとなんか画面が前に出ない」）。
    /// 画面が点いたばかり・窓が出たばかりのときは断られることがあるので、前に出るまで繰り返す。前に出たあとは、ボタンを押したときだけにする
    /// （PC で別の窓に替えた人から、取り返し続けない）。
    /// </summary>
    internal static readonly TimeSpan FrontTry = TimeSpan.FromSeconds(20), FrontEvery = TimeSpan.FromMilliseconds(500);

    /// <summary>遊んでいる間、PC の画面が自動で消えないように、消えるまでの時間を数え直す間。</summary>
    private static readonly TimeSpan ScreenEvery = TimeSpan.FromSeconds(20);

    /// <summary>音をまとめて送る量（40 ms ぶん）。</summary>
    private const int AudioChunk = GameAudio.SampleRate * GameAudio.BytesPerFrame / 25;

    private readonly Windows _windows = windows ?? Real;
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMilliseconds(40);
    private readonly TimeSpan _keyHold = keyHold ?? KeyHold;
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    /// <summary>絵の番号（窓が替わっても増え続ける。起動し直したゲームの絵の番号が、前の絵より小さくならないように）。</summary>
    private long _frameSeq;

    public bool IsLocked => _windows.IsLocked();

    public async Task<PlayFrame?> FrameAsync(string workId, long after, int maxSide, int quality, CancellationToken ct)
    {
        if (await SessionAsync(workId, ct) is not { } session)
            return null;
        session.Touch(maxSide, quality);
        var until = DateTime.UtcNow + FrameWait;
        while (true)
        {
            var (seq, jpeg, changed) = session.Latest();
            if (seq > after && jpeg is not null)
                return new PlayFrame(seq, jpeg);
            if (!session.Alive)
                return null;
            var left = until - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
                return new PlayFrame(seq, null);
            await Task.WhenAny(changed, Task.Delay(left, ct));
            ct.ThrowIfCancellationRequested();
        }
    }

    public async Task<PlayResult> InputAsync(string workId, PlayInput input, CancellationToken ct)
    {
        if (await SessionAsync(workId, ct) is not { } session)
            return PlayResult.NoWindow;
        session.Touch(null, null);
        return await Task.Run(() => session.Send(input), ct);
    }

    public void Release(string workId)
    {
        if (_sessions.TryGetValue(workId, out var session))
            session.ReleaseAll();
    }

    public async IAsyncEnumerable<byte[]> AudioAsync(string workId, [EnumeratorCancellation] CancellationToken ct)
    {
        if (await SessionAsync(workId, ct) is not { } session)
            yield break;
        var pid = _windows.ProcessOf(session.Hwnd);
        if (pid == 0)
            yield break;
        // 遅れがたまらないよう、送りきれない古い音は捨てる（1 秒ぶんまで）
        var channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(25) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var capture = Task.Factory.StartNew(() =>
        {
            var pending = new List<byte>(AudioChunk * 2);
            try
            {
                _windows.Audio(pid, bytes =>
                {
                    pending.AddRange(bytes);
                    if (pending.Count >= AudioChunk)
                    {
                        channel.Writer.TryWrite([.. pending]);
                        pending.Clear();
                    }
                }, stop.Token);
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, stop.Token, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await foreach (var chunk in channel.Reader.ReadAllAsync(ct))
            {
                if (!session.Alive)
                    yield break;
                yield return chunk;
            }
        }
        finally
        {
            await stop.CancelAsync();
            try { await capture; } catch (OperationCanceledException) { /* 止めた */ }
        }
    }

    /// <summary>撮っている窓（なければ本体に聞く。窓が作り直されたら聞き直す）。</summary>
    private async Task<Session?> SessionAsync(string workId, CancellationToken ct)
    {
        if (_sessions.TryGetValue(workId, out var known) && known.Alive)
            return known;
        var reply = await desk.CallAsync(new DeskRequest("play-window", new JsonObject { ["ids"] = new JsonArray(workId) }, false), ct);
        if (reply is not { Status: 200 } || reply.Json["hwnd"] is not JsonValue value || !value.TryGetValue<long>(out var hwnd) || hwnd == 0)
            return null;
        var session = _sessions.AddOrUpdate(workId, _ => new Session(this, workId, (nint)hwnd), (_, old) => old.Hwnd == (nint)hwnd && old.Alive ? old : new Session(this, workId, (nint)hwnd));
        session.Start();
        return session;
    }

    /// <summary>撮っている窓の数（テスト用）。</summary>
    internal int Running => _sessions.Count(s => s.Value.Running);

    /// <summary>窓を撮って JPEG にする。長い辺を side 画素までに縮め、質 quality で詰める。</summary>
    internal static byte[] Encode(WindowFrame frame, int side, int quality = 75)
    {
        var info = new SKImageInfo(frame.Width, frame.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        var pin = GCHandle.Alloc(frame.Pixels, GCHandleType.Pinned);
        try
        {
            using var source = new SKBitmap();
            source.InstallPixels(info, pin.AddrOfPinnedObject(), info.RowBytes);
            var scale = Math.Min(1.0, (double)side / Math.Max(frame.Width, frame.Height));
            using var scaled = scale < 1
                ? source.Resize(new SKImageInfo(Math.Max(1, (int)(frame.Width * scale)), Math.Max(1, (int)(frame.Height * scale)), SKColorType.Bgra8888, SKAlphaType.Opaque),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None))
                : null;
            using var image = SKImage.FromBitmap(scaled ?? source);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, Math.Clamp(quality, 1, 100));
            return data.ToArray();
        }
        finally
        {
            pin.Free();
        }
    }

    private sealed class Session(GamePlayer owner, string workId, nint hwnd)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, DateTime> _held = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTime> _pressedAt = new(StringComparer.Ordinal);
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _seq;
        private byte[]? _jpeg;
        private ulong _print;
        private int _side = 960, _quality = 75, _shotSide, _shotQuality;
        private bool _fromScreen;
        private int _black, _shots;
        private DateTime _blackSince = DateTime.MaxValue;
        private DateTime _asked = DateTime.UtcNow;
        private (double X, double Y)? _mouseDown;
        private DateTime _mouseDownAt;
        private Task? _loop;
        private volatile bool _gone;

        public nint Hwnd { get; } = hwnd;

        public bool Alive => !_gone && owner._windows.IsAlive(Hwnd);

        public bool Running => _loop is { IsCompleted: false };

        public void Touch(int? side, int? quality)
        {
            lock (_gate)
            {
                _asked = DateTime.UtcNow;
                if (side is { } s)
                    _side = s;
                if (quality is { } q)
                    _quality = q;
            }
            Start();
        }

        public void Start()
        {
            lock (_gate)
                if (_loop is null or { IsCompleted: true })
                    _loop = Task.Run(LoopAsync);
        }

        public (long Seq, byte[]? Jpeg, Task Changed) Latest()
        {
            lock (_gate)
                return (_seq, _jpeg, _changed.Task);
        }

        public PlayResult Send(PlayInput input)
        {
            var windows = owner._windows;
            if (!windows.Focus(Hwnd))
            {
                // キーはいちばん前の窓に届くので、ゲームが前になければ押さない（離すのは、押しっぱなしにしないために送る）
                foreach (var key in input.Keys.Where(k => !k.Down))
                    Up(key.Key);
                if (input.Pointer is { Act: "up" })
                    MouseUp(null);
                return PlayResult.NotInFront;
            }
            foreach (var key in input.Keys)
            {
                if (!key.Down)
                {
                    Up(key.Key);
                    continue;
                }
                lock (_gate)
                {
                    if (!_held.ContainsKey(key.Key))
                    {
                        windows.Key(key.Key, true);
                        _pressedAt[key.Key] = DateTime.UtcNow;
                    }
                    _held[key.Key] = DateTime.UtcNow;
                }
            }
            if (input.Pointer is { } p)
            {
                if (p.Act == "up")
                    MouseUp((p.X, p.Y));
                else
                {
                    windows.Pointer(Hwnd, p.Act, p.X, p.Y);
                    if (p.Act == "down")
                        lock (_gate) (_mouseDown, _mouseDownAt) = ((p.X, p.Y), DateTime.UtcNow);
                }
            }
            if (!string.IsNullOrEmpty(input.Text))
                windows.Text(input.Text);
            return PlayResult.Done;
        }

        /// <summary>キーを離す（押してすぐなら、ゲームが気づくまで待ってから）。</summary>
        private void Up(string key)
        {
            TimeSpan wait;
            lock (_gate)
            {
                if (!_held.Remove(key))
                    return;
                wait = MinHold - (DateTime.UtcNow - _pressedAt.GetValueOrDefault(key));
            }
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            owner._windows.Key(key, false);
        }

        private void MouseUp((double X, double Y)? at)
        {
            TimeSpan wait;
            (double X, double Y) where;
            lock (_gate)
            {
                if (_mouseDown is not { } down)
                    return;
                (where, _mouseDown) = (at ?? down, null);
                wait = MinHold - (DateTime.UtcNow - _mouseDownAt);
            }
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            owner._windows.Pointer(Hwnd, "up", where.X, where.Y);
        }

        public void ReleaseAll()
        {
            lock (_gate)
                ReleaseStale(DateTime.MaxValue);
            MouseUp(null);
        }

        private async Task LoopAsync()
        {
            var windows = owner._windows;
            DateTime frontUntil = DateTime.UtcNow + FrontTry, frontAt = DateTime.MinValue, screenAt = DateTime.UtcNow;
            var inFront = false;
            try
            {
                windows.WakeScreen?.Invoke();
                while (true)
                {
                    int side, quality;
                    lock (_gate)
                    {
                        if (DateTime.UtcNow - _asked > Idle)
                            return;
                        (side, quality) = (_side, _quality);
                        ReleaseStale(DateTime.UtcNow - owner._keyHold);
                    }
                    if (!windows.IsAlive(Hwnd))
                    {
                        _gone = true;
                        return;
                    }
                    var time = DateTime.UtcNow;
                    if (time - screenAt >= ScreenEvery)
                    {
                        windows.KeepScreenOn?.Invoke();
                        screenAt = time;
                    }
                    if (!inFront && time < frontUntil && time - frontAt >= FrontEvery)
                    {
                        frontAt = time;
                        if (windows.IsLocked())
                            frontUntil = time + FrontTry; // ロックを解いてから数える
                        else
                            inFront = windows.Focus(Hwnd);
                    }
                    // PrintWindow が真っ黒を返し続けるゲーム（DirectX）は、画面に映っている所を写す。ただし窓がいちばん前にあるときだけ
                    // （重なったほかの窓を写さない）。ときどき PrintWindow に戻して、撮れるようになっていれば戻す
                    var screen = _fromScreen && ++_shots % 40 != 0 && windows.IsFront(Hwnd);
                    if (windows.Capture(Hwnd, screen) is { } frame)
                    {
                        var black = frame.IsBlack();
                        if (!screen)
                        {
                            if (!black)
                                (_black, _fromScreen) = (0, false);
                            else if (++_black >= 3)
                                _fromScreen = true;
                        }
                        // 一瞬だけの真っ黒（Chromium 系の窓は PrintWindow がときどき黒を返す）は送らず、前の絵を残す。
                        // 2026-12-18 ユーザー「やはりちらつきますね…送れなかった時は直前の画面をそのまま表示するとか」。暗転の場面は BlackHold 続けば送る
                        var now = DateTime.UtcNow;
                        if (!black)
                            _blackSince = DateTime.MaxValue;
                        else if (_blackSince == DateTime.MaxValue)
                            _blackSince = now;
                        var skip = black && _jpeg is not null && now - _blackSince < BlackHold;
                        var print = skip ? _print : frame.Print();
                        if (!skip && (print != _print || side != _shotSide || quality != _shotQuality || _jpeg is null))
                        {
                            var jpeg = Encode(frame, side, quality);
                            TaskCompletionSource done;
                            lock (_gate)
                            {
                                (_print, _shotSide, _shotQuality, _jpeg) = (print, side, quality, jpeg);
                                _seq = Interlocked.Increment(ref owner._frameSeq);
                                done = _changed;
                                _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            }
                            done.TrySetResult();
                        }
                    }
                    await Task.Delay(owner._interval);
                }
            }
            finally
            {
                lock (_gate)
                    ReleaseStale(DateTime.MaxValue);
                if (_gone)
                    owner._sessions.TryRemove(new KeyValuePair<string, Session>(workId, this));
                TaskCompletionSource done;
                lock (_gate)
                    (done, _changed) = (_changed, new(TaskCreationOptions.RunContinuationsAsynchronously)); // 終わった知らせを残すと、次に待つ側が待てずに回り続ける
                done.TrySetResult();
            }
        }

        /// <summary>押し直しが before より前で止まったキーを離す（_gate の中で呼ぶ）。</summary>
        private void ReleaseStale(DateTime before)
        {
            foreach (var (key, at) in _held.ToList())
                if (at < before)
                {
                    _held.Remove(key);
                    owner._windows.Key(key, false);
                }
        }
    }
}
