using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using MediaShelf.Platform;
using MediaShelf.Remote.Desk;
using SkiaSharp;

namespace MediaShelf.App.Remote;

/// <summary>
/// Go の中でゲームを遊ぶ（2026-12-18 ユーザー「SunshineとMoonlightはなくして、アプリで完結するようにしてほしい」。ADR 0022）。
/// スマホから見るサーバーのプロセスで動く。窓は本体に聞き（play-window。Go から起動したゲームの窓だけを答える）、その窓だけを撮って JPEG にする。
/// 撮るのは、端末が絵を頼んでいる間だけ（5 秒頼まれなければ止める）。絵が変わらなければ送らない（RPG・ノベルは止まっている時間が長い）。
/// キーは押している間、端末が 0.5 秒おきに押し直しを送る。届かなくなったら（回線が切れたなど）1.5 秒で離す（押しっぱなしにしない）。
/// </summary>
internal sealed class GamePlayer(IDesk desk, GamePlayer.Windows? windows = null, TimeSpan? interval = null) : IGamePlay
{
    /// <summary>窓の操作（テストで差し替える）。</summary>
    internal sealed record Windows(
        Func<nint, bool> IsAlive,
        Func<nint, bool> IsFront,
        Func<nint, bool, WindowFrame?> Capture,
        Func<nint, bool> Focus,
        Action<string, bool> Key,
        Action<nint, string, double, double> Pointer);

    internal static readonly Windows Real = new(GameWindows.IsAlive, GameWindows.IsFront, GameWindows.Capture, GameWindows.Focus, GameWindows.Key, GameWindows.Pointer);

    /// <summary>絵を頼まれなくなってから撮るのをやめるまで。</summary>
    internal static readonly TimeSpan Idle = TimeSpan.FromSeconds(5);

    /// <summary>押し直しが届かなくなってからキーを離すまで。</summary>
    internal static readonly TimeSpan KeyHold = TimeSpan.FromSeconds(1.5);

    /// <summary>変わらない絵を待つ長さ（過ぎたら「変わっていない」と返す）。</summary>
    internal static readonly TimeSpan FrameWait = TimeSpan.FromSeconds(1.5);
    /// <summary>真っ黒がこれより短ければ、ゲームの絵ではなく撮りそこないとみて送らない。</summary>
    internal static readonly TimeSpan BlackHold = TimeSpan.FromSeconds(1);

    private readonly Windows _windows = windows ?? Real;
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMilliseconds(50);
    private readonly ConcurrentDictionary<string, Session> _sessions = new(StringComparer.Ordinal);

    public async Task<PlayFrame?> FrameAsync(string workId, long after, int maxSide, CancellationToken ct)
    {
        if (await SessionAsync(workId, ct) is not { } session)
            return null;
        session.Touch(maxSide);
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

    public async Task<bool> InputAsync(string workId, PlayInput input, CancellationToken ct)
    {
        if (await SessionAsync(workId, ct) is not { } session)
            return false;
        session.Touch(null);
        await Task.Run(() => session.Send(input), ct);
        return true;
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

    /// <summary>窓を撮って JPEG にする。長い辺を side 画素までに縮める。</summary>
    internal static byte[] Encode(WindowFrame frame, int side)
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
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, 72);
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
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _seq;
        private byte[]? _jpeg;
        private ulong _print;
        private int _side = 960, _shotSide;
        private bool _fromScreen;
        private int _black, _shots;
        private DateTime _blackSince = DateTime.MaxValue;
        private DateTime _asked = DateTime.UtcNow;
        private Task? _loop;
        private volatile bool _gone;

        public nint Hwnd { get; } = hwnd;

        public bool Alive => !_gone && owner._windows.IsAlive(Hwnd);

        public bool Running => _loop is { IsCompleted: false };

        public void Touch(int? side)
        {
            lock (_gate)
            {
                _asked = DateTime.UtcNow;
                if (side is { } s)
                    _side = s;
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

        public void Send(PlayInput input)
        {
            var windows = owner._windows;
            windows.Focus(Hwnd);
            lock (_gate)
            {
                var now = DateTime.UtcNow;
                foreach (var key in input.Keys)
                {
                    if (key.Down)
                    {
                        if (!_held.ContainsKey(key.Key))
                            windows.Key(key.Key, true);
                        _held[key.Key] = now;
                    }
                    else if (_held.Remove(key.Key))
                    {
                        windows.Key(key.Key, false);
                    }
                }
            }
            if (input.Pointer is { } p)
                windows.Pointer(Hwnd, p.Act, p.X, p.Y);
        }

        private async Task LoopAsync()
        {
            var windows = owner._windows;
            try
            {
                while (true)
                {
                    int side;
                    lock (_gate)
                    {
                        if (DateTime.UtcNow - _asked > Idle)
                            return;
                        side = _side;
                        ReleaseStale(DateTime.UtcNow - KeyHold);
                    }
                    if (!windows.IsAlive(Hwnd))
                    {
                        _gone = true;
                        return;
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
                        if (!skip && (print != _print || side != _shotSide || _jpeg is null))
                        {
                            var jpeg = Encode(frame, side);
                            TaskCompletionSource done;
                            lock (_gate)
                            {
                                (_print, _shotSide, _jpeg) = (print, side, jpeg);
                                _seq++;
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
                    done = _changed;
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
