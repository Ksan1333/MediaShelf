namespace MediaShelf.Playback;

/// <summary>
/// 再生部品（mpv）を作る。Reuse のもの（動画のプレイヤー）は、閉じてもしばらく残し、同じウィンドウで次に開く動画で使い回す。
/// 1 本ごとに作り直すと、Direct3D とシェーダーの用意で、開くたびに 0.3〜1 秒待つため。
/// </summary>
/// <param name="shaderCache">映像を描く部品（シェーダー）の控えを置くフォルダー。</param>
/// <param name="stalled">再生の途中で、読み込みを待って止まった（秒数）。</param>
/// <param name="deviceLost">GPU のドライバーが落ちた。その再生部品は、使い回さない。</param>
public sealed class MpvPlayerFactory(string? shaderCache = null, Action<double>? stalled = null, Action? deviceLost = null) : IMediaPlayerFactory
{
    /// <summary>閉じたあと残しておく長さ（過ぎたら GPU とメモリを空ける）。</summary>
    internal TimeSpan KeepFor { get; init; } = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly Lock _making = new(); // 裏で用意している間に開いたら、2 つ目を作らずに、できあがるのを待つ
    private (MpvPlayer Player, PlayerOptions Options)? _kept;
    private Timer? _limit;

    public IMediaPlayer Create(PlayerOptions options)
    {
        if (!IsReusable(options))
            return Make(options);
        MpvPlayer player;
        lock (_making)
        {
            if (Take(options) is { } kept)
            {
                kept.Wake(options);
                player = kept;
            }
            else
            {
                player = Make(options);
            }
        }
        return new Session(player, p => Keep(p, options));
    }

    public void Prepare(PlayerOptions options)
    {
        if (!IsReusable(options))
            return;
        lock (_making)
        {
            lock (_gate)
            {
                if (_kept is { } kept && Fits(kept.Player, kept.Options, options))
                    return;
            }
            Keep(Make(options), options);
        }
    }

    public void Forget(nint window = 0)
    {
        MpvPlayer? old;
        lock (_gate)
        {
            if (_kept is not { } kept || window != 0 && kept.Options.VideoWindow != window)
                return;
            (old, _kept) = (kept.Player, null);
            StopTimer();
        }
        old.Dispose();
    }

    public SoundSide? FindOnlySide(string path, CancellationToken cancel) => Sound.RememberedOnlySide(path, cancel);

    private static bool IsReusable(PlayerOptions options) => options is { Reuse: true, VideoEnabled: true, Screen: null };

    /// <summary>設定が同じ（音量と速さは、使い回すときに合わせられる）で、まだ使えるか。</summary>
    private static bool Fits(MpvPlayer player, PlayerOptions kept, PlayerOptions wanted) =>
        player.IsReusable && kept with { Volume = wanted.Volume, Speed = wanted.Speed } == wanted;

    /// <summary>作った数（テスト用。使い回せているかを確かめる）。</summary>
    internal int Made { get; private set; }

    private MpvPlayer Make(PlayerOptions options)
    {
        var player = MpvPlayer.Create(options, shaderCache);
        Made++;
        if (stalled is not null)
            player.Stalled += stalled;
        if (deviceLost is not null)
            player.DeviceLost += deviceLost;
        return player;
    }

    private MpvPlayer? Take(PlayerOptions options)
    {
        MpvPlayer? old;
        lock (_gate)
        {
            if (_kept is not { } kept)
                return null;
            _kept = null;
            StopTimer();
            if (Fits(kept.Player, kept.Options, options))
                return kept.Player;
            old = kept.Player;
        }
        old.Dispose();
        return null;
    }

    private void Keep(MpvPlayer player, PlayerOptions options)
    {
        if (!player.IsReusable)
        {
            player.Dispose();
            return;
        }
        MpvPlayer? old;
        lock (_gate)
        {
            old = _kept?.Player;
            _kept = (player, options);
            _limit ??= new Timer(_ => Forget());
            _limit.Change(KeepFor, Timeout.InfiniteTimeSpan);
        }
        old?.Dispose();
    }

    private void StopTimer() => _limit?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

    /// <summary>
    /// 使い回す再生部品の、動画 1 本分の窓口。閉じたあとの操作は届かず、次の動画の知らせも届かない。
    /// </summary>
    private sealed class Session : IMediaPlayer
    {
        private readonly MpvPlayer _player;
        private readonly Action<MpvPlayer> _giveBack;
        private bool _closed;

        public Session(MpvPlayer player, Action<MpvPlayer> giveBack)
        {
            (_player, _giveBack) = (player, giveBack);
            player.StateChanged += OnStateChanged;
            player.FileLoaded += OnFileLoaded;
            player.Opened += OnOpened;
            player.Ended += OnEnded;
            player.Input += OnInput;
        }

        public double Position => _player.Position;
        public double? Duration => _player.Duration;
        public bool IsPaused => _player.IsPaused;
        public double Volume => _player.Volume;
        public bool IsMuted => _player.IsMuted;
        public double Speed => _player.Speed;
        public int? Chapter => _player.Chapter;
        public IReadOnlyList<MediaTrack> Tracks => _player.Tracks;
        public IReadOnlyList<MediaChapter> Chapters => _player.Chapters;
        public IReadOnlyList<LoadedRange> Loaded => _player.Loaded;
        public bool IsBuffering => _player.IsBuffering;

        public event Action? StateChanged;
        public event Action? FileLoaded;
        public event Action<OpeningTimes>? Opened;
        public event Action<PlaybackEnd>? Ended;
        public event Action<PlayerInput>? Input;

        private void OnStateChanged() => StateChanged?.Invoke();
        private void OnFileLoaded() => FileLoaded?.Invoke();
        private void OnOpened(OpeningTimes times) => Opened?.Invoke(times);
        private void OnEnded(PlaybackEnd end) => Ended?.Invoke(end);
        private void OnInput(PlayerInput input) => Input?.Invoke(input);

        private MpvPlayer? Open => _closed ? null : _player;

        public void Load(string path, double start = 0, bool paused = false) => Open?.Load(path, start, paused);
        public void LoadNear(string path, double start) => Open?.LoadNear(path, start);
        public void AddSubtitleOnLoad(string? path) => Open?.AddSubtitleOnLoad(path);
        public void SetPaused(bool paused) => Open?.SetPaused(paused);
        public void Seek(double seconds) => Open?.Seek(seconds);
        public void SeekNear(double seconds) => Open?.SeekNear(seconds);
        public void Step(bool back) => Open?.Step(back);
        public void SetLoop((double Start, double End)? part) => Open?.SetLoop(part);
        public bool HasReadAhead(double seconds) => Open?.HasReadAhead(seconds) ?? true;
        public void SetVolume(double volume) => Open?.SetVolume(volume);
        public void SetBothSides(bool on) => Open?.SetBothSides(on);
        public void SetMuted(bool muted) => Open?.SetMuted(muted);
        public void SetSpeed(double speed) => Open?.SetSpeed(speed);
        public void SelectTrack(TrackKind kind, long? id) => Open?.SelectTrack(kind, id);
        public void SetChapter(int index) => Open?.SetChapter(index);
        public bool SaveFrame(string path) => Open?.SaveFrame(path) ?? false;

        public void Dispose()
        {
            if (_closed)
                return;
            _closed = true;
            _player.StateChanged -= OnStateChanged;
            _player.FileLoaded -= OnFileLoaded;
            _player.Opened -= OnOpened;
            _player.Ended -= OnEnded;
            _player.Input -= OnInput;
            _player.Rest();
            _giveBack(_player);
        }
    }
}
