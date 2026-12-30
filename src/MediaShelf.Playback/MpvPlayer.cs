using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace MediaShelf.Playback;

/// <summary>
/// libmpv で再生する（ADR 0001）。mpv は渡されたウィンドウ（HWND）に自分で描く。ウィンドウがなければ映像は出さない。
/// 安全のため、mpv の設定ファイル・スクリプト・yt-dlp・続きからの記録（watch_later）は使わない。続きからはアプリの DB で持つ。
/// イベントは専用のスレッドで受け、UI スレッドを止めない。命令は非同期で送る（順番どおりに処理される）。
/// </summary>
public sealed class MpvPlayer : IMediaPlayer
{
    /// <summary>再生部品を先に読み込んでおく（なければ何もしない。開くときに知らせる）。</summary>
    public static void Preload() => NativeLibrary.TryLoad(LibMpv.Library, typeof(LibMpv).Assembly, null, out _);

    private static readonly (string Name, LibMpv.Format Format)[] Observed =
    [
        ("time-pos", LibMpv.Format.Double),
        ("duration", LibMpv.Format.Double),
        ("pause", LibMpv.Format.Flag),
        ("volume", LibMpv.Format.Double),
        ("mute", LibMpv.Format.Flag),
        ("speed", LibMpv.Format.Double),
        ("eof-reached", LibMpv.Format.Flag),
        ("track-list", LibMpv.Format.String),
        ("chapter-list", LibMpv.Format.String),
        ("chapter", LibMpv.Format.Int64),
        ("paused-for-cache", LibMpv.Format.Flag),
        ("demuxer-cache-state", LibMpv.Format.String),
    ];

    private readonly nint _handle;
    private readonly Lock _gate = new(); // _handle を使う呼び出しと破棄を順番にする
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _disposed;
    private bool _destroyed;
    private bool _loaded;
    private long _lastMouseMove;
    private long _waitStarted;
    private readonly ScreenPainter? _painter;

    // 開くよう頼んだファイル。使い回すと、前のファイルの知らせが後から届くので、頼んだものの知らせだけを通す
    private ulong _request;
    private long _entry;
    private long _playing;
    private string? _path;
    private OpeningWatch? _opening;

    private MpvPlayer(nint handle, ScreenPainter? painter)
    {
        (_handle, _painter) = (handle, painter);
        for (var i = 0; i < Observed.Length; i++)
            LibMpv.mpv_observe_property(handle, (ulong)i + 1, Observed[i].Name, Observed[i].Format);
        new Thread(RunEvents) { IsBackground = true, Name = "mpv events" }.Start();
    }

    public double Position { get; private set; }
    public double? Duration { get; private set; }
    public bool IsPaused { get; private set; }
    public double Volume { get; private set; } = 100;
    public bool IsMuted { get; private set; }
    public double Speed { get; private set; } = 1;
    public int? Chapter { get; private set; }
    public IReadOnlyList<MediaTrack> Tracks { get; private set; } = [];
    public IReadOnlyList<MediaChapter> Chapters { get; private set; } = [];
    public IReadOnlyList<LoadedRange> Loaded { get; private set; } = [];
    public bool IsBuffering { get; private set; }

    /// <summary>mpv を止めて破棄し終えたら完了する。</summary>
    public Task Closed => _closed.Task;

    /// <summary>次の動画でも使える（終わっていない・GPU のドライバーが落ちていない）。</summary>
    internal bool IsReusable
    {
        get
        {
            lock (_gate)
                return !_disposed && !_deviceLost;
        }
    }

    private bool _deviceLost;

    public event Action? StateChanged;
    public event Action? FileLoaded;
    public event Action<OpeningTimes>? Opened;
    public event Action<PlaybackEnd>? Ended;
    public event Action<PlayerInput>? Input;

    /// <summary>再生の途中で、読み込みを待って止まった（止まっていた秒数）。</summary>
    public event Action<double>? Stalled;

    /// <summary>GPU のドライバーが落ちた。作り直すまで、映像は黒いままになる。</summary>
    public event Action? DeviceLost;

    /// <summary>再生部品の失敗の記録が、GPU のドライバーが落ちたことを言っているか。</summary>
    internal static bool IsDeviceLost(string text) => LostMarks.Any(mark => text.Contains(mark, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] LostMarks = ["device lost", "DEVICE_REMOVED", "DEVICE_HUNG", "DEVICE_RESET", "0x887a0005", "0x887a0006", "0x887a0007", "0x887a0020"];

    /// <param name="shaderCache">映像を描く部品（シェーダー）の控えを置くフォルダー。なければ、動画を開くたびに作り直す（0.3〜0.4 秒遅くなる）。</param>
    public static MpvPlayer Create(PlayerOptions options, string? shaderCache = null)
    {
        nint handle;
        try
        {
            handle = LibMpv.mpv_create();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new PlaybackException("再生部品（libmpv-2.dll）を読み込めません。アプリを入れ直してください", ex);
        }
        if (handle == 0)
            throw new PlaybackException("再生部品を起動できません");

        ScreenPainter? painter;
        try
        {
            foreach (var (name, value) in OptionsFor(options, shaderCache))
            {
                var result = LibMpv.mpv_set_option_string(handle, name, value);
                if (result < 0)
                    throw new PlaybackException($"再生部品の設定 {name} に失敗しました: {LibMpv.ErrorText(result)}");
            }
            var initialized = LibMpv.mpv_initialize(handle);
            if (initialized < 0)
                throw new PlaybackException($"再生部品を起動できません: {LibMpv.ErrorText(initialized)}");
            // 映像の上のマウス操作はアプリへ知らせる（mpv 自身の操作には使わない。キーは WPF 側で受ける）
            foreach (var (key, message) in MouseBindings)
                LibMpv.Command(handle, wait: false, ["keybind", key, "script-message " + MessageTarget + " " + message]); // 映像のウィンドウを作り終えるのを待たない
            var registered = ZipMedia.Register(handle); // ZIP の中の音声（mediashelf-zip://）
            if (registered < 0)
                throw new PlaybackException($"再生部品の設定に失敗しました: {LibMpv.ErrorText(registered)}");
            painter = options.Screen is { } screen ? new(handle, screen) : null;
        }
        catch
        {
            LibMpv.mpv_terminate_destroy(handle);
            throw;
        }
        // 2026-11-23 ユーザー指摘「動画ビュワーで毎回音量をセットしても勝手に変わる」: mpv から音量・速さが届く前でも、渡した値を今の値にする
        // （前は 100 のままで、プレイヤーの画面がそれを読んで 100 に戻し、設定にも 100 を書いていた）
        return new MpvPlayer(handle, painter) { Volume = Sound.ClampVolume(options.Volume), Speed = options.Speed };
    }

    private static IEnumerable<(string Name, string Value)> OptionsFor(PlayerOptions options, string? shaderCache)
    {
        // 利用者の mpv の設定・スクリプト・外部プログラム（yt-dlp）を読まない／動かさない
        yield return ("config", "no");
        yield return ("load-scripts", "no");
        yield return ("ytdl", "no");
        yield return ("terminal", "no");
        yield return ("osc", "no");
        yield return ("input-default-bindings", "no");
        yield return ("input-vo-keyboard", "no");
        yield return ("input-cursor", options.VideoWindow != 0 ? "yes" : "no"); // 映像の上のマウスはアプリへ知らせる（MouseBindings）
        yield return ("osd-level", "0");
        // 続きからはアプリが DB で持つ（mpv の watch_later には書かない）
        yield return ("resume-playback", "no");
        yield return ("save-position-on-quit", "no");
        // 最後まで再生したら最後のコマで止める（次の話・次の曲はアプリが決める）
        yield return ("idle", "yes");
        yield return ("keep-open", "yes");
        // 隣の字幕を探すために、開くたびにフォルダーの全部の名前を読ませない（混んでいる HDD では、それだけで数秒〜20 秒止まる）。
        // 字幕は、始まってから SubtitleFiles で探して足す
        yield return ("autoload-files", "no");
        yield return ("volume-max", "100");
        yield return ("volume", Number(Math.Min(100, Sound.ClampVolume(options.Volume))));
        yield return ("af", Sound.Filters(options.Volume, bothSides: false));
        yield return ("speed", Number(options.Speed));
        if (!options.AudioOutput)
            yield return ("ao", "null");
        if (!options.VideoEnabled)
        {
            yield return ("vid", "no"); // 音声のカバー画像も出さない
            yield return ("vo", "null");
        }
        else if (options.Screen is not null)
        {
            yield return ("vo", "libmpv");
            yield return ("hwdec", "auto-copy-safe");
            yield return ("video-rotate", "no"); // この描き方では回せないので、受け取る側で回す
            yield return ("keepaspect", "no");
            yield return ("video-timing-offset", "0"); // 出す時刻より早く渡さない
            yield return ("sid", "no");
        }
        else if (options.VideoWindow == 0)
        {
            yield return ("vo", "null"); // mpv が自分のウィンドウを開かないようにする
        }
        else
        {
            yield return ("wid", ((long)options.VideoWindow).ToString(CultureInfo.InvariantCulture));
            yield return ("hwdec", "auto-safe");
            if (shaderCache is not null)
                yield return ("gpu-shader-cache-dir", shaderCache); // config=no だと、置き場所を渡さない限り控えを残さない
        }
        // 使い回すときは、ファイルを閉じても映像のウィンドウと GPU の用意を残す（作り直しに 1 本あたり 0.3〜1 秒かかる）
        yield return ("force-window", options is { Reuse: true, VideoWindow: not 0 } ? "yes" : "no");
        if (options.ReadAheadMb > 0)
        {
            // mpv は PC の中のファイルを約 1 秒分しか先読みしないので、HDD がほかの読み書きで詰まると止まる。いつもメモリにためておく
            yield return ("cache", "yes");
            yield return ("demuxer-max-bytes", options.ReadAheadMb.ToString(CultureInfo.InvariantCulture) + "MiB");
            yield return ("demuxer-max-back-bytes", (options.ReadAheadMb / 4).ToString(CultureInfo.InvariantCulture) + "MiB"); // 少し戻るときは読み直さない
            yield return ("stream-buffer-size", "2MiB"); // 1 回に大きく読み、HDD の頭の動きを減らす
        }
    }

    public bool HasReadAhead(double seconds)
    {
        lock (_gate)
            return _disposed || LibMpv.Property(_handle, "demuxer-cache-idle") == "yes"
                || double.TryParse(LibMpv.Property(_handle, "demuxer-cache-duration"), CultureInfo.InvariantCulture, out var ahead) && ahead >= seconds;
    }

    /// <summary>今の値（テスト・記録用）。</summary>
    internal string? Get(string name)
    {
        lock (_gate)
            return _disposed ? null : LibMpv.Property(_handle, name);
    }

    private string? _subtitle;
    private (string Video, string? Transcript)? _pendingSubtitle;

    public void AddSubtitleOnLoad(string? path) => _subtitle = path;

    public void Load(string path, double start = 0, bool paused = false) => Load(path, start, paused, "");

    public void LoadNear(string path, double start) => Load(path, start, paused: false, ",hr-seek=no"); // ドラッグを離したあとなどの正確な移動（exact）には効かない

    private void Load(string path, double start, bool paused, string more)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _loaded = false;
            _path = path;
            _entry = 0; // 番号は loadfile の返事で分かる
            _request++;
            (Loaded, IsBuffering) = ([], false);
            // 足す字幕は、読み終えてから足す（動画のほかの字幕があるか分かってから、選ぶかを決める）
            _pendingSubtitle = (path, _subtitle);
            _subtitle = null;
            if (_opening is null)
                LibMpv.mpv_request_log_messages(_handle, "v");
            _opening = new OpeningWatch();
            LibMpv.Command(_handle, wait: false, ["set", "pause", paused ? "yes" : "no"]);
            LibMpv.Command(_handle, wait: false, ["loadfile", path, "replace", "-1", "start=" + Number(Math.Max(0, start)) + more], _request);
        }
    }

    /// <summary>
    /// 動画の隣の字幕（動画名.ja.ass など）と、起こした文の字幕（「文字起こし」）を足す。隣の字幕は、動画の中の字幕より先に選ぶ。
    /// 起こした文は、ほかの字幕があれば選ばずに一覧に足すだけ（元の字幕を隠さない）。
    /// </summary>
    private void AddSubtitles()
    {
        if (_pendingSubtitle is not { } pending)
            return;
        _pendingSubtitle = null;
        var (entry, inside) = (_playing, ParseTracks(Get("track-list")).Any(t => t.Kind == TrackKind.Subtitle));
        if (!inside && ParseTracks(Get("track-list")).All(t => t.Kind != TrackKind.Video) && pending.Transcript is null)
            return; // 音声の字幕は、音声の画面が自分で出す
        Task.Run(() =>
        {
            var beside = SubtitleFiles.Find(pending.Video);
            for (var i = 0; i < beside.Count; i++)
                SendFor(entry, ["sub-add", beside[i].Path, i == 0 ? "select" : "auto", "", beside[i].Language ?? ""]);
            if (pending.Transcript is { } transcript)
                SendFor(entry, ["sub-add", transcript, inside || beside.Count > 0 ? "auto" : "select", "文字起こし", "ja"]);
        });
    }

    /// <summary>その番号のファイルを開いている間だけ、命令を送る（探している間に次の動画へ移ったら捨てる）。</summary>
    private void SendFor(long entry, string[] args)
    {
        lock (_gate)
        {
            if (!_disposed && _playing == entry && _entry == entry)
                LibMpv.Command(_handle, wait: false, args);
        }
    }

    public void SetPaused(bool paused) => Send("set", "pause", paused ? "yes" : "no");

    public void Seek(double seconds) => Send("seek", Number(Math.Max(0, seconds)), "absolute+exact");

    public void SeekNear(double seconds) => Send("seek", Number(Math.Max(0, seconds)), "absolute+keyframes");

    public void Step(bool back) => Send(back ? "frame-back-step" : "frame-step");

    public void SetLoop((double Start, double End)? part)
    {
        Send("set", "ab-loop-a", part is { } a ? Number(a.Start) : "no");
        Send("set", "ab-loop-b", part is { } b ? Number(b.End) : "no");
    }

    public void SetVolume(double volume)
    {
        // 100 より上は、mpv の音量ではなく音の加工で大きくする（割れないように抑える。Sound.Filters）
        var next = Sound.ClampVolume(volume);
        var filters = Sound.Filters(next, _bothSides) != Sound.Filters(Volume, _bothSides);
        Volume = next;
        Send("set", "volume", Number(Math.Min(100, next)));
        if (filters)
            Send("set", "af", Sound.Filters(next, _bothSides));
    }

    private bool _bothSides;

    public void SetBothSides(bool on)
    {
        if (_bothSides == on)
            return;
        _bothSides = on;
        Send("set", "af", Sound.Filters(Volume, on));
    }

    public void SetMuted(bool muted) => Send("set", "mute", muted ? "yes" : "no");

    public void SetSpeed(double speed) => Send("set", "speed", Number(speed));

    public void SelectTrack(TrackKind kind, long? id) =>
        Send("set", kind switch { TrackKind.Video => "vid", TrackKind.Audio => "aid", _ => "sid" },
            id?.ToString(CultureInfo.InvariantCulture) ?? "no");

    public void SetChapter(int index) => Send("set", "chapter", index.ToString(CultureInfo.InvariantCulture));

    public bool SaveFrame(string path)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (LibMpv.Command(_handle, wait: true, ["screenshot-to-file", path, "video"]) < 0)
                return false;
        }
        return File.Exists(path);
    }

    /// <summary>
    /// 今のファイルを閉じて、次の動画で使い回せるように初めの設定へ戻す（Reuse で作ったもの。映像のウィンドウと GPU の用意は残る）。
    /// 選んだトラック・音の加工・繰り返す所は、ファイルを替えても残るので、ここで戻す。
    /// </summary>
    internal void Rest()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            (_loaded, _entry, _path, _pendingSubtitle, _subtitle, _bothSides) = (false, 0, null, null, null, false);
            _request++;
            foreach (var args in (string[][])[["stop"], ["set", "ab-loop-a", "no"], ["set", "ab-loop-b", "no"], ["set", "mute", "no"],
                ["set", "vid", "auto"], ["set", "aid", "auto"], ["set", "sid", "auto"]])
                LibMpv.Command(_handle, wait: false, args);
        }
        (Position, Duration, Chapter, Tracks, Chapters, Loaded, IsBuffering, IsMuted) = (0, null, null, [], [], [], false, false);
    }

    /// <summary>休ませていたものを、次の動画の設定（音量・速さ）にする。</summary>
    internal void Wake(PlayerOptions options)
    {
        (Volume, Speed) = (Sound.ClampVolume(options.Volume), options.Speed);
        Send("set", "volume", Number(Math.Min(100, Volume)));
        Send("set", "af", Sound.Filters(Volume, bothSides: false));
        Send("set", "speed", Number(options.Speed));
    }

    /// <summary>止めて破棄する（破棄はイベントのスレッドで行う。終わりは Closed で待てる）。</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            if (!_destroyed)
                LibMpv.Command(_handle, wait: false, ["quit"]);
        }
    }

    /// <summary>キーを押したことにする（テスト用。ウィンドウなしでマウスの割り当てを確かめる）。</summary>
    internal void PressKey(string key) => Send("keypress", key);

    private void Send(params string[] args)
    {
        lock (_gate)
        {
            if (!_disposed)
                LibMpv.Command(_handle, wait: false, args);
        }
    }

    private static string Number(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

    private void RunEvents()
    {
        try
        {
            while (true)
            {
                var e = Marshal.PtrToStructure<LibMpv.Event>(LibMpv.mpv_wait_event(_handle, -1));
                if (e.EventId == LibMpv.EventId.Shutdown)
                    break;
                switch (e.EventId)
                {
                    case LibMpv.EventId.PropertyChange:
                        OnProperty(e.ReplyUserdata, Marshal.PtrToStructure<LibMpv.EventProperty>(e.Data));
                        break;
                    case LibMpv.EventId.LogMessage:
                        var log = Marshal.PtrToStructure<LibMpv.EventLogMessage>(e.Data);
                        var part = Marshal.PtrToStringUTF8(log.Prefix) ?? "";
                        var text = Marshal.PtrToStringUTF8(log.Text) ?? "";
                        if (!_deviceLost && log.IsError && IsDeviceLost(text))
                        {
                            _deviceLost = true;
                            DeviceLost?.Invoke();
                        }
                        _opening?.OnLog(part, text);
                        break;
                    case LibMpv.EventId.CommandReply:
                        OnLoadReply(e);
                        break;
                    case LibMpv.EventId.StartFile:
                        _loaded = false;
                        _playing = Marshal.ReadInt64(e.Data);
                        break;
                    case LibMpv.EventId.FileLoaded when _playing == _entry:
                        _loaded = true;
                        _opening?.OnLoaded();
                        Raise(FileLoaded);
                        AddSubtitles();
                        break;
                    case LibMpv.EventId.PlaybackRestart when _loaded:
                        OnOpened();
                        break;
                    case LibMpv.EventId.ClientMessage:
                        OnMessage(Marshal.PtrToStructure<LibMpv.EventClientMessage>(e.Data));
                        break;
                    case LibMpv.EventId.EndFile:
                        var end = Marshal.PtrToStructure<LibMpv.EventEndFile>(e.Data);
                        if (end.Reason == LibMpv.EndFileReason.Error && end.PlaylistEntryId == _entry)
                        {
                            StopWatching();
                            Raise(Ended, new PlaybackEnd(PlaybackEndReason.Failed, Describe(end.Error)));
                        }
                        break;
                }
            }
        }
        finally
        {
            _painter?.Dispose(); // 再生部品より先に。描いた知らせの中で命令を送っていることがあるので、_gate を持たずに待つ
            lock (_gate)
            {
                _disposed = true;
                _destroyed = true;
                LibMpv.mpv_terminate_destroy(_handle);
            }
            _closed.TrySetResult();
        }
    }

    /// <summary>loadfile の返事: 開くファイルの番号を覚える（このあとの知らせを、前のファイルのものと見分ける）。</summary>
    private void OnLoadReply(LibMpv.Event e)
    {
        lock (_gate)
        {
            if (e.ReplyUserdata != _request || _path is null)
                return; // もう次を頼んである・ほかの命令の返事
            _entry = e.Error < 0 ? -1 : LibMpv.EntryOf(e.Data);
        }
        if (e.Error >= 0)
            return;
        StopWatching();
        Raise(Ended, new PlaybackEnd(PlaybackEndReason.Failed, Describe(e.Error)));
    }

    /// <summary>開いて最初のコマが出た（そのあとの移動でも届くので、開いて初めての 1 回だけ）。</summary>
    private void OnOpened()
    {
        if (StopWatching() is { } watch)
            Raise(Opened, watch.Finish());
    }

    /// <summary>測るのをやめ、再生部品の記録は、失敗だけを受け取るようにする。</summary>
    private OpeningWatch? StopWatching()
    {
        lock (_gate)
        {
            if (_opening is not { } watch)
                return null;
            _opening = null;
            if (!_disposed)
                LibMpv.mpv_request_log_messages(_handle, "error");
            return watch;
        }
    }

    internal const string MessageTarget = "mediashelf";

    private static readonly (string Key, string Message)[] MouseBindings =
    [
        ("MBTN_LEFT_DBL", "double-click"),
        ("MOUSE_MOVE", "mouse-move"),
        ("MBTN_RIGHT", "right-click"), // v0.72.0
        ("MBTN_BACK", "back"),
        ("WHEEL_UP", "wheel-up"),
        ("WHEEL_DOWN", "wheel-down"),
    ];

    private void OnMessage(LibMpv.EventClientMessage message)
    {
        if (message.NumArgs < 2 || message.Args == 0)
            return;
        if (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(message.Args)) != MessageTarget)
            return;
        switch (Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(message.Args, nint.Size)))
        {
            case "double-click":
                Raise(Input, PlayerInput.DoubleClick);
                break;
            case "right-click":
                Raise(Input, PlayerInput.RightClick);
                break;
            case "back":
                Raise(Input, PlayerInput.Back);
                break;
            case "wheel-up":
                Raise(Input, PlayerInput.WheelUp);
                break;
            case "wheel-down":
                Raise(Input, PlayerInput.WheelDown);
                break;
            case "mouse-move":
                // 動かしている間ずっと届くので、0.2 秒に 1 回へ間引く
                var now = Environment.TickCount64;
                if (now - _lastMouseMove < 200)
                    return;
                _lastMouseMove = now;
                Raise(Input, PlayerInput.MouseMove);
                break;
        }
    }

    private void OnProperty(ulong id, LibMpv.EventProperty property)
    {
        if (id == 0 || id > (ulong)Observed.Length)
            return;
        var name = Observed[id - 1].Name;
        var has = property.Format != LibMpv.Format.None && property.Data != 0;
        switch (name)
        {
            case "time-pos":
                Position = has ? ReadDouble(property.Data) : 0;
                break;
            case "duration":
                Duration = has ? ReadDouble(property.Data) : null;
                break;
            case "pause":
                IsPaused = has && Marshal.ReadInt32(property.Data) != 0;
                break;
            case "volume":
                if (has && ReadDouble(property.Data) is var volume && !(volume >= 100 && Volume > 100))
                    Volume = volume; // 100 より上は音の加工で足しているので、mpv の値では戻さない
                break;
            case "mute":
                IsMuted = has && Marshal.ReadInt32(property.Data) != 0;
                break;
            case "speed":
                if (has)
                    Speed = ReadDouble(property.Data);
                break;
            case "chapter":
                Chapter = has && Marshal.ReadInt64(property.Data) is var chapter and >= 0 ? (int)chapter : null;
                break;
            case "paused-for-cache":
                var waiting = has && Marshal.ReadInt32(property.Data) != 0;
                IsBuffering = waiting && _loaded;
                if (IsBuffering)
                    _waitStarted = Environment.TickCount64;
                else if (!waiting && _waitStarted is > 0 and var began)
                {
                    _waitStarted = 0;
                    var seconds = (Environment.TickCount64 - began) / 1000.0;
                    if (Stalled is { } stalled)
                        stalled(seconds);
                }
                break;
            case "demuxer-cache-state":
                if (!_loaded)
                    return; // 前のファイルの分は出さない
                var loaded = has ? ParseLoaded(ReadString(property.Data)) : [];
                if (loaded.SequenceEqual(Loaded))
                    return;
                Loaded = loaded;
                break;
            case "track-list":
                Tracks = has ? ParseTracks(ReadString(property.Data)) : [];
                break;
            case "chapter-list":
                Chapters = has ? ParseChapters(ReadString(property.Data)) : [];
                break;
            case "eof-reached":
                // keep-open なので最後まで来ると止まり eof-reached が立つ
                if (has && Marshal.ReadInt32(property.Data) != 0 && _loaded)
                    Raise(Ended, new PlaybackEnd(PlaybackEndReason.Finished));
                break;
        }
        Raise(StateChanged);
    }

    private static double ReadDouble(nint data) => BitConverter.Int64BitsToDouble(Marshal.ReadInt64(data));

    private static string? ReadString(nint data) => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(data));

    /// <summary>mpv の track-list（JSON）。音声ファイルのカバー画像は映像トラックとして数えない。</summary>
    internal static IReadOnlyList<MediaTrack> ParseTracks(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            var tracks = new List<MediaTrack>();
            foreach (var track in document.RootElement.EnumerateArray())
            {
                TrackKind? kind = Text(track, "type") switch
                {
                    "video" when !Flag(track, "albumart") => TrackKind.Video,
                    "audio" => TrackKind.Audio,
                    "sub" => TrackKind.Subtitle,
                    _ => null,
                };
                if (kind is null || !track.TryGetProperty("id", out var id) || !id.TryGetInt64(out var number))
                    continue;
                tracks.Add(new MediaTrack(number, kind.Value, Text(track, "title"), Text(track, "lang"), Text(track, "codec"),
                    Flag(track, "external"), Flag(track, "selected")));
            }
            return tracks;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static IReadOnlyList<MediaChapter> ParseChapters(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.EnumerateArray()
                .Select((c, i) => new MediaChapter(i, Text(c, "title"),
                    c.TryGetProperty("time", out var time) && time.TryGetDouble(out var seconds) ? seconds : 0))
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>mpv の demuxer-cache-state（JSON）の、すぐ移れる所。</summary>
    internal static IReadOnlyList<LoadedRange> ParseLoaded(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("seekable-ranges", out var ranges)
                || ranges.ValueKind != JsonValueKind.Array)
                return [];
            var loaded = new List<LoadedRange>();
            foreach (var range in ranges.EnumerateArray())
            {
                if (range.TryGetProperty("start", out var from) && from.TryGetDouble(out var start)
                    && range.TryGetProperty("end", out var to) && to.TryGetDouble(out var end) && end > start)
                    loaded.Add(new LoadedRange(Math.Max(0, start), end));
            }
            return [.. loaded.OrderBy(r => r.Start)];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>mpv のエラー番号を利用者向けの文にする（client.h の mpv_error）。</summary>
    internal static string Describe(int error) => error switch
    {
        -13 => "ファイルを読み込めませんでした",
        -14 => "音声を出力できません（再生する機器を確かめてください）",
        -15 => "映像を出力できません",
        -16 => "再生できる映像・音声がありません",
        -17 => "対応していない形式か、ファイルが壊れています",
        -18 => "対応していない形式です",
        _ => $"再生できません（{LibMpv.ErrorText(error)}）",
    };

    private static void Raise(Action? handler)
    {
        try
        {
            handler?.Invoke();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 受け手（画面）が閉じた後に届いたイベントは捨てる
        }
    }

    private static void Raise<T>(Action<T>? handler, T value)
    {
        try
        {
            handler?.Invoke(value);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            // 受け手（画面）が閉じた後に届いたイベントは捨てる
        }
    }
}
