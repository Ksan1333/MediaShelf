using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Playback;

namespace MediaShelf.App.ViewModels;

/// <summary>ドラッグの間、再生の位置の知らせでスライダーを動かさないでほしい相手（シークバー。Views.SliderPress が呼ぶ）。</summary>
public interface IScrubTarget
{
    void BeginScrub();

    void EndScrub();
}

/// <summary>音声の繰り返し（§5.6）。</summary>
public enum RepeatMode { Off, All, One }

/// <summary>
/// アプリ内のプレイヤー（§5.4 動画 / §5.6 音声）。1 つの作品の動画・音声を Items の順に再生する。
/// 再生のスレッドから届く状態は UI スレッドへまとめて移す（位置は 1 コマごとに届くので、溜まった分は 1 回にまとめる）。
/// 続きから: 再生中は 5 秒ごと・一時停止・曲の切り替えで位置を知らせる（ProgressChanged）。最後まで再生したら先頭を知らせる。
/// 最後まで再生したら、次の曲（話）へ進む。次の作品へは自動では進まない（§5.4 自動連続再生は既定で無効。v0.28.0 から設定で選べる: PlaylistFinished）。
/// </summary>
public sealed partial class PlayerViewModel : ObservableObject, IDisposable, IScrubTarget
{
    public static readonly IReadOnlyList<double> SpeedSteps = [0.5, 0.75, 1, 1.25, 1.5, 1.75, 2];
    public const double SeekStep = 10;
    public const double VolumeStep = 5;
    private const double SaveInterval = 5;
    /// <summary>前の曲へ: これより進んでいたら曲の先頭へ戻す（音楽プレイヤーと同じ）。</summary>
    private const double RestartThreshold = 3;

    private readonly IMediaPlayer _player;
    private readonly SynchronizationContext? _ui;
    private int _syncPending;
    private bool _syncing;
    private bool _disposed;
    private double _lastReported = double.NaN;
    private const long ScrubSeekInterval = 120;
    private double? _scrub;
    private long _lastScrubSeek;

    /// <param name="startNear">続きから: startSeconds の近くの、すぐ出せるコマから始める（早く映る）。</param>
    public PlayerViewModel(IMediaPlayer player, string title, IReadOnlyList<PlaylistItem> items, bool isVideo, int startIndex = 0, double startSeconds = 0,
        bool startPaused = false, Func<string, string?>? transcriptSubtitle = null, SideFix? sides = null, bool startNear = false)
    {
        _player = player;
        _sides = sides;
        TranscriptSubtitle = transcriptSubtitle;
        // UI スレッド（WPF のディスパッチャー）で作ったときだけ、知らせをそこへ移す。それ以外（テスト）はその場で処理する
        _ui = SynchronizationContext.Current as DispatcherSynchronizationContext;
        Title = title;
        Items = items;
        IsVideo = isVideo;
        ItemTitle = "";
        TimeText = "";
        AudioTracks = [];
        SubtitleTracks = [];
        Chapters = [];
        LoadedRanges = [];
        // 2026-11-23: 最初の値はプレイヤーから写すだけ（プレイヤーへ送り返さず、音量の設定も書き換えない）
        _syncing = true;
        Volume = player.Volume;
        Speed = player.Speed;
        _syncing = false;
        player.StateChanged += OnStateChanged;
        player.FileLoaded += () => Post(OnLoaded);
        player.Opened += times => Post(() =>
        {
            if (!_disposed)
                Opened?.Invoke(times);
        });
        player.Ended += end => Post(() => OnEnded(end));
        player.Input += input => Post(() =>
        {
            if (!_disposed)
                Input?.Invoke(input);
        });
        Play(Math.Clamp(startIndex, 0, items.Count - 1), Math.Max(0, startSeconds), startPaused, startNear);
    }

    /// <summary>作品のタイトル。</summary>
    public string Title { get; }

    public IReadOnlyList<PlaylistItem> Items { get; }

    public bool IsVideo { get; }

    public bool HasManyItems => Items.Count > 1;

    /// <summary>seconds 秒先まで読んであるか（終わりまで読んだ・閉じたときも true）。画面のスレッドでは呼ばない。</summary>
    public bool HasReadAhead(double seconds) => _disposed || _player.HasReadAhead(seconds);

    /// <summary>続きからに保存する位置（最後まで再生したら先頭）。</summary>
    public (int Index, double Seconds) ResumePoint => IsFinished ? (0, 0) : (Index, Position);

    /// <summary>続きからの記録と最後に合わせた時刻（<see cref="ViewerViewModel.SyncedUtc"/> と同じ）。</summary>
    internal DateTime SyncedUtc { get; set; }

    /// <summary>スマホの記録に合わせて移ったまま、まだここで再生していない（閉じるときに書き直さない）。</summary>
    internal bool IsFollowing { get; private set; }

    /// <summary>スマホで見た・聴いた所へ、止めたまま移る（見たのはここではないので、続きからは書き直さない）。</summary>
    internal void FollowTo(int index, double seconds)
    {
        if (index != Index || IsFinished)
            Play(index, seconds, paused: true, follow: true);
        else
            Seek(seconds);
        IsFollowing = true;
    }

    /// <summary>今の位置（index 番目の曲・話の seconds 秒）を保存してほしい。</summary>
    public event Action<int, double>? ProgressChanged;

    /// <summary>前後の作品（次の話など）を開く（+1 次・-1 前）。</summary>
    public event Action<int>? WorkRequested;

    /// <summary>音量を変えた（次の再生にも使うため設定に保存する）。</summary>
    public event Action<double>? VolumeChanged;

    public event Action? CloseRequested;

    /// <summary>作品の最後まで再生し終えた（次の作品へ自動で進むとき。v0.28.0）。</summary>
    public event Action? PlaylistFinished;

    /// <summary>映像の上でダブルクリックした・マウスを動かした（v0.28.0。UI スレッドで届く）。</summary>
    public event Action<PlayerInput>? Input;

    /// <summary>最初のコマが出た（開くのにかかった時間）。</summary>
    public event Action<OpeningTimes>? Opened;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ItemText))]
    public partial int Index { get; private set; }

    /// <summary>今の曲・話の名前。</summary>
    [ObservableProperty]
    public partial string ItemTitle { get; private set; }

    /// <summary>「2 / 5」。1 つだけなら空。</summary>
    public string ItemText => HasManyItems ? $"{Index + 1} / {Items.Count}" : "";

    [ObservableProperty]
    public partial bool IsPaused { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaiting))]
    public partial bool IsLoading { get; private set; }

    /// <summary>再生の途中で、読み込みを待って止まっている。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsWaiting))]
    public partial bool IsBuffering { get; private set; }

    /// <summary>「読み込んでいます…」を出すとき。</summary>
    public bool IsWaiting => IsLoading || IsBuffering;

    /// <summary>メモリに読み込めている所（シークバーに薄く出す。ここへは、すぐ移れる）。</summary>
    [ObservableProperty]
    public partial IReadOnlyList<LoadedRange> LoadedRanges { get; private set; }

    /// <summary>最後まで再生し終えた。</summary>
    [ObservableProperty]
    public partial bool IsFinished { get; private set; }

    /// <summary>開けなかったときの理由。</summary>
    [ObservableProperty]
    public partial string? Error { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeekPosition))]
    public partial double Position { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SeekMaximum))]
    public partial double Duration { get; private set; }

    /// <summary>「1:23 / 45:00」。</summary>
    [ObservableProperty]
    public partial string TimeText { get; private set; }

    /// <summary>位置のスライダー。動かすとその位置へ移る。ドラッグの間は、つまみの位置を再生の位置で上書きしない。</summary>
    public double SeekPosition
    {
        get => _scrub ?? Position;
        set
        {
            if (_syncing)
                return;
            if (_scrub is not null)
            {
                _scrub = value;
                UpdateTime();
                // ドラッグの間は映像も追わせるが、シークは間引く（押しっぱなしで動かしても再生側を詰まらせない）
                var now = Environment.TickCount64;
                if (now - _lastScrubSeek >= ScrubSeekInterval)
                {
                    _lastScrubSeek = now;
                    IsFinished = false;
                    _player.SeekNear(Math.Clamp(value, 0, Duration > 0 ? Duration : double.MaxValue)); // 正確な位置へは、離したときに移る
                }
                return;
            }
            if (Math.Abs(value - Position) > 0.25)
                Seek(value);
        }
    }

    public double SeekMaximum => Math.Max(Duration, 0.001);

    /// <summary>シークバーのドラッグの始まり（2026-11-08 ユーザー指摘「シークバーが押しづらい」: 再生の知らせでつまみが引き戻されていた）。</summary>
    public void BeginScrub()
    {
        _scrub = Position;
        _lastScrubSeek = 0;
    }

    /// <summary>シークバーのドラッグの終わり: 離した位置へ移り、再生の知らせが届くまでもその位置を出す。</summary>
    public void EndScrub()
    {
        if (_scrub is not { } target)
            return;
        _scrub = null;
        Seek(target);
        if (Position != target)
            Position = target;
        else
            OnPropertyChanged(nameof(SeekPosition));
        UpdateTime();
    }

    /// <summary>音量（0〜200。100 より上は、元の音より大きくする）。変えると再生にも反映する。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeSlider), nameof(IsBoosted), nameof(VolumeText), nameof(VolumeToolTip))]
    public partial double Volume { get; set; }

    [ObservableProperty]
    public partial bool IsMuted { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedText))]
    public partial double Speed { get; private set; }

    public string SpeedText => Speed.ToString("0.##", CultureInfo.InvariantCulture) + "x";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RepeatText))]
    public partial RepeatMode Repeat { get; private set; }

    public string RepeatText => Repeat switch
    {
        RepeatMode.All => "全曲を繰り返す",
        RepeatMode.One => "1 曲を繰り返す",
        _ => "繰り返しなし",
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasManyAudioTracks))]
    public partial IReadOnlyList<MediaTrack> AudioTracks { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSubtitles))]
    public partial IReadOnlyList<MediaTrack> SubtitleTracks { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasChapters))]
    public partial IReadOnlyList<MediaChapter> Chapters { get; private set; }

    [ObservableProperty]
    public partial int? Chapter { get; private set; }

    /// <summary>再生している作品（ミニプレイヤーのサムネイル用。年齢区分のぼかしも作品に従う）。</summary>
    public WorkRow? Work { get; init; }

    /// <summary>文字に起こした文の字幕のファイル（なければ null）。字幕の一覧に「文字起こし」として足す（2026-12-21）。</summary>
    public Func<string, string?>? TranscriptSubtitle { get; }

    public bool HasManyAudioTracks => AudioTracks.Count > 1;

    public bool HasSubtitles => SubtitleTracks.Count > 0;

    public bool HasChapters => Chapters.Count > 0;

    // ---- 操作 ----

    [RelayCommand]
    public void TogglePause()
    {
        if (IsFinished)
        {
            // 最後まで再生した後は、最初から
            Play(0, 0);
            return;
        }
        if (Error is not null)
        {
            Play(Index, Position); // 読めなかったファイルは、もう一度読み込む（つなぎ直したディスクなど）
            return;
        }
        _player.SetPaused(!IsPaused);
    }

    public void Seek(double seconds)
    {
        _stepTarget = null;
        MoveTo(seconds);
    }

    private void MoveTo(double seconds)
    {
        IsFinished = IsFollowing = false;
        _player.Seek(Math.Clamp(seconds, 0, Duration > 0 ? Duration : double.MaxValue));
    }

    /// <summary>続けて回した・押したとみなす間（ミリ秒）。</summary>
    private const long StepKeepMs = 800;

    private double? _stepTarget;
    private long _lastStep;

    /// <summary>進む・戻るの元の位置。シークの結果が届く前に続けて押しても、押した回数だけ動くよう、前の行き先から数える。</summary>
    private double StepBase => _stepTarget is { } target && Environment.TickCount64 - _lastStep < StepKeepMs ? target : Position;

    private void StepTo(double seconds)
    {
        _lastStep = Environment.TickCount64;
        _stepTarget = Math.Clamp(seconds, 0, Duration > 0 ? Duration : double.MaxValue);
        MoveTo(_stepTarget.Value);
    }

    /// <summary>
    /// 映像の上のホイール（2026-11-08 ユーザー希望「動画上でスクロールしたら動画が進んだり戻ったりしてほしい」）: 1 目盛り 10 秒。notches は正で進む。
    /// シークの結果が届く前に続けて回しても目盛りを失わないよう、続けて回している間は前の行き先から数える。
    /// 回しすぎて次の話へ移らないよう、終わりの 1 秒前で止める。
    /// </summary>
    public void SeekByWheel(int notches)
    {
        if (notches == 0 || Duration <= 0 || _scrub is not null)
            return;
        var last = Math.Max(Duration - 1, 0);
        var next = Math.Clamp(StepBase + (notches * SeekStep), 0, last);
        if (notches > 0 && next <= StepBase)
            return; // もう終わりの近く: 巻き戻さない
        StepTo(next);
    }

    /// <summary>チャプターの一覧などから、その位置へ移る。</summary>
    [RelayCommand]
    private void SeekTo(double seconds) => Seek(seconds);

    [RelayCommand]
    private void SeekForward() => StepTo(StepBase + SeekStep);

    [RelayCommand]
    private void SeekBackward() => StepTo(StepBase - SeekStep);

    [RelayCommand]
    private void VolumeUp() => Volume = Math.Min(Volume < 100 ? 100 : Sound.MaxVolume, Volume + VolumeStep); // 100 では 1 度止まる

    [RelayCommand]
    private void VolumeDown() => Volume = Math.Max(0, Volume - VolumeStep);

    partial void OnVolumeChanged(double value)
    {
        if (_syncing)
            return;
        _player.SetVolume(value);
        VolumeChanged?.Invoke(value);
    }

    [RelayCommand]
    private void ToggleMute() => _player.SetMuted(!IsMuted);

    [RelayCommand]
    private void Faster() => ChangeSpeed(+1);

    [RelayCommand]
    private void Slower() => ChangeSpeed(-1);

    [RelayCommand]
    private void ResetSpeed() => _player.SetSpeed(1);

    /// <summary>速度のメニューから選ぶ。</summary>
    [RelayCommand]
    private void SetSpeed(double speed) => _player.SetSpeed(speed);

    /// <summary>押すたびに 1 段速くし、いちばん速いときは等速に戻す（ミニプレイヤーの速度ボタン）。</summary>
    [RelayCommand]
    private void CycleSpeed()
    {
        if (Speed >= SpeedSteps[^1])
            _player.SetSpeed(1);
        else
            ChangeSpeed(+1);
    }

    private void ChangeSpeed(int delta)
    {
        var current = SpeedSteps.Select((s, i) => (s, i)).MinBy(x => Math.Abs(x.s - Speed)).i;
        _player.SetSpeed(SpeedSteps[Math.Clamp(current + delta, 0, SpeedSteps.Count - 1)]);
    }

    /// <summary>
    /// 作品の最後まで再生したら、一覧で次の作品へ進む（v0.65.0: 設定の「再生」カードから再生バーへ移した）。
    /// 値は画面全体の設定（ShellViewModel.AutoNextWork）と同じにする。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AutoNextWorkText))]
    public partial bool AutoNextWork { get; set; }

    public string AutoNextWorkText => AutoNextWork ? "自動で次の作品へ: 入（最後まで再生したら一覧の次の作品へ）" : "自動で次の作品へ: 切";

    [RelayCommand]
    private void ToggleAutoNextWork() => AutoNextWork = !AutoNextWork;

    [RelayCommand]
    private void CycleRepeat() => Repeat = Repeat switch
    {
        RepeatMode.Off => RepeatMode.All,
        RepeatMode.All => RepeatMode.One,
        _ => RepeatMode.Off,
    };

    /// <summary>次の曲・話。最後なら、全曲の繰り返しのときだけ最初へ戻る。</summary>
    [RelayCommand]
    public void NextItem()
    {
        if (Index + 1 < Items.Count)
            Play(Index + 1, 0);
        else if (Repeat == RepeatMode.All && Items.Count > 1)
            Play(0, 0);
    }

    /// <summary>前の曲・話。少し進んでいたら今の曲の先頭へ戻る。</summary>
    [RelayCommand]
    public void PreviousItem()
    {
        if (Position > RestartThreshold || Index == 0)
            Seek(0);
        else
            Play(Index - 1, 0);
    }

    [RelayCommand]
    private void PlayItem(PlaylistItem? item)
    {
        var index = item is null ? -1 : IndexOf(item);
        if (index >= 0)
            Play(index, 0);
    }

    private int IndexOf(PlaylistItem item)
    {
        for (var i = 0; i < Items.Count; i++)
        {
            if (ReferenceEquals(Items[i], item))
                return i;
        }
        return -1;
    }

    /// <summary>トラックを選ぶ（null の字幕は「字幕なし」）。</summary>
    [RelayCommand]
    private void SelectTrack(MediaTrack? track)
    {
        if (track is not null)
            _player.SelectTrack(track.Kind, track.Id);
    }

    [RelayCommand]
    private void HideSubtitles() => _player.SelectTrack(TrackKind.Subtitle, null);

    [RelayCommand]
    private void NextChapter()
    {
        if (Chapters.Count > 0 && (Chapter ?? -1) + 1 < Chapters.Count)
            _player.SetChapter((Chapter ?? -1) + 1);
    }

    [RelayCommand]
    private void PreviousChapter()
    {
        if (Chapters.Count == 0)
            return;
        // チャプターの先頭から少し進んでいたらその先頭へ、そうでなければ前のチャプターへ
        var current = Chapter ?? 0;
        var restart = current < Chapters.Count && Position - Chapters[current].Time > RestartThreshold;
        _player.SetChapter(Math.Max(0, restart ? current : current - 1));
    }

    [RelayCommand]
    private void NextWork() => WorkRequested?.Invoke(+1);

    [RelayCommand]
    private void PreviousWork() => WorkRequested?.Invoke(-1);

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke();

    /// <summary>流していれば止める（動画の編集を開いたとき）。</summary>
    public void Pause()
    {
        if (!_player.IsPaused)
            _player.SetPaused(true);
    }

    /// <summary>止めていれば再生する（再生中の同じ動画をもう一度開いたとき）。</summary>
    public void Resume()
    {
        if (_player.IsPaused && !IsFinished)
            _player.SetPaused(false);
    }

    /// <summary>今のコマを画像に書き出す（画面書き出し・確認用）。</summary>
    public bool SaveFrame(string path) => _player.SaveFrame(path);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _sideSearch?.Cancel();
        _player.Dispose();
    }

    // ---- 再生からの知らせ ----

    private void Play(int index, double start, bool paused = false, bool near = false, bool follow = false)
    {
        if (Items.Count == 0)
            return;
        IsFollowing = follow;
        Index = index;
        ItemTitle = Items[index].Title;
        _stepTarget = null;
        IsFinished = false;
        IsLoading = true;
        Error = null;
        Position = start;
        Duration = 0;
        (LoadedRanges, IsBuffering) = ([], false);
        UpdateTime();
        if (IsVideo && TranscriptSubtitle?.Invoke(Items[index].Path) is { } subtitle)
            _player.AddSubtitleOnLoad(subtitle);
        LookForSide(index);
        if (near && start > 0 && !paused)
            _player.LoadNear(Items[index].Path, start);
        else
            _player.Load(Items[index].Path, start, paused);
        Report(start);
    }

    private void OnStateChanged()
    {
        if (_ui is null)
        {
            Sync();
            return;
        }
        // 溜まった知らせは 1 回にまとめて UI スレッドで読む
        if (Interlocked.Exchange(ref _syncPending, 1) == 0)
            _ui.Post(_ => Sync(), null);
    }

    private void Post(Action action)
    {
        if (_ui is null)
            action();
        else
            _ui.Post(_ => action(), null);
    }

    private void Sync()
    {
        Interlocked.Exchange(ref _syncPending, 0);
        if (_disposed)
            return;
        var wasPaused = IsPaused;
        _syncing = true;
        try
        {
            if (!IsLoading)
                Position = _player.Position;
            Duration = _player.Duration ?? 0;
            IsBuffering = !IsLoading && _player.IsBuffering;
            LoadedRanges = IsLoading ? [] : _player.Loaded;
            IsPaused = _player.IsPaused || Error is not null;
            Volume = _player.Volume;
            IsMuted = _player.IsMuted;
            Speed = _player.Speed;
            Chapter = _player.Chapter;
            var tracks = _player.Tracks;
            if (!ReferenceEquals(tracks, _tracks))
            {
                _tracks = tracks;
                AudioTracks = tracks.Where(t => t.Kind == TrackKind.Audio).ToList();
                SubtitleTracks = tracks.Where(t => t.Kind == TrackKind.Subtitle).ToList();
            }
            if (!ReferenceEquals(_player.Chapters, Chapters))
                Chapters = _player.Chapters;
            UpdateTime();
        }
        finally
        {
            _syncing = false;
        }
        if (IsLoading || IsFinished)
            return;
        if (!IsPaused)
            IsFollowing = false; // ここで流し始めた
        // 一時停止したとき・再生中は一定の間隔で、続きからの位置を知らせる
        if ((IsPaused && !wasPaused) || (!IsPaused && !(Math.Abs(Position - _lastReported) < SaveInterval)))
            Report(Position);
    }

    private IReadOnlyList<MediaTrack>? _tracks;

    private void OnLoaded()
    {
        if (_disposed)
            return;
        IsLoading = false;
        Sync();
    }

    private void OnEnded(PlaybackEnd end)
    {
        if (_disposed)
            return;
        IsLoading = false;
        if (end.Reason == PlaybackEndReason.Failed)
        {
            Error = end.Error;
            IsPaused = true; // 再生のボタンを「‖」のままにしない（鳴っていない）
            return;
        }
        if (Repeat == RepeatMode.One)
        {
            Seek(0);
            _player.SetPaused(false);
        }
        else if (Index + 1 < Items.Count)
        {
            Play(Index + 1, 0);
        }
        else if (Repeat == RepeatMode.All)
        {
            Play(0, 0);
        }
        else
        {
            // 最後まで再生した: 次に開くときは最初から
            IsFinished = true;
            Report(0, index: 0);
            PlaylistFinished?.Invoke();
        }
    }

    private void Report(double seconds, int? index = null)
    {
        _lastReported = seconds;
        if (!IsFollowing)
            ProgressChanged?.Invoke(index ?? Index, seconds);
    }

    private void UpdateTime()
    {
        var shown = _scrub ?? Position;
        TimeText = Duration > 0 ? $"{Clock(shown)} / {Clock(Duration)}" : Clock(shown);
    }

    /// <summary>「1:05」「1:02:03」。</summary>
    public static string Clock(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
        return time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time:mm\\:ss}" : $"{(int)time.TotalMinutes}:{time:ss}";
    }
}
