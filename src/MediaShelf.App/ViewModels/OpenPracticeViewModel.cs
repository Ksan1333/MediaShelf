using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace MediaShelf.App.ViewModels;

/// <summary>練習の作品（架空）。Kind は 動画 / 音声 / マンガ / ゲーム。Resume は一覧に出す続きから（動画だけ）。</summary>
public sealed partial class OpenPracticeWork(string title, string kind, string opens) : ObservableObject
{
    public string Title { get; } = title;
    public string Kind { get; } = kind;
    public string Opens { get; } = opens;

    [ObservableProperty]
    public partial string Resume { get; set; } = "";
}

/// <summary>練習の音声のトラック。</summary>
public sealed record OpenPracticeTrack(int Index, string Name, string Length);

/// <summary>
/// ガイド 7 章「観る・聴く・読む・遊ぶ」の練習（v0.49.0。2026-10-30 ユーザー希望: ダミーデータで再生する方法などを学べるように）。
/// 架空の 4 作品（動画・音声・マンガ・ゲーム）で、再生と続きから・トラックと版を選ぶ・ページ送りとしおり・起動の確認を試す。
/// キーは本番と同じ（動画: Space 再生／停止・← → 10 秒・Esc 閉じる。マンガ: 右開きなので ← か Space で次・→ で前・B でしおり）。
/// ファイルにもプレイヤーにも触れず、ゲームも起動しない（メモリの中だけ）。
/// </summary>
public sealed partial class OpenPracticeViewModel : ObservableObject
{
    public const double VideoLength = 24 * 60;
    public const int MangaPages = 8;

    public OpenPracticeViewModel() => Reset();

    public IReadOnlyList<OpenPracticeWork> Works { get; } =
    [
        new("架空アニメ - 01", "動画", "プレイヤーで開く"),
        new("[RJ00000001] 架空の音声作品", "音声", "下から出るシート"),
        new("架空のまんが 第1巻", "マンガ", "ビューアで開く"),
        new("架空のゲーム", "ゲーム", "起動の確認"),
    ];

    /// <summary>開いている作品（なければ null）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVideoOpen), nameof(IsAudioOpen), nameof(IsMangaOpen), nameof(IsGameOpen), nameof(IsNothingOpen))]
    public partial OpenPracticeWork? Opened { get; private set; }

    public bool IsVideoOpen => Opened?.Kind == "動画";
    public bool IsAudioOpen => Opened?.Kind == "音声";
    public bool IsMangaOpen => Opened?.Kind == "マンガ";
    public bool IsGameOpen => Opened?.Kind == "ゲーム";
    public bool IsNothingOpen => Opened is null;

    // ---- 動画 ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText), nameof(Progress))]
    public partial double Position { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayGlyph))]
    public partial bool IsPlaying { get; private set; }

    /// <summary>続きからの位置（閉じたときに残す。0 なら最初から）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ResumeText))]
    public partial double SavedPosition { get; private set; }

    public string PositionText => $"{PlayerViewModel.Clock(Position)} / {PlayerViewModel.Clock(VideoLength)}";
    public double Progress => Position / VideoLength;
    public string PlayGlyph => IsPlaying ? "" : "";

    /// <summary>作品の一覧に出す続きから（本番のカードの「続きから」と同じ）。</summary>
    public string ResumeText => SavedPosition > 0 ? $"続きから {PlayerViewModel.Clock(SavedPosition)}" : "";

    partial void OnSavedPositionChanged(double value) => Works[0].Resume = ResumeText;

    // ---- 音声 ----

    public IReadOnlyList<string> Versions { get; } = ["mp3", "wav"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Tracks))]
    public partial string SelectedVersion { get; set; } = "mp3";

    public IReadOnlyList<OpenPracticeTrack> Tracks =>
    [
        new(0, $"01 架空のプロローグ.{SelectedVersion}", "3:12"),
        new(1, $"02 架空の本編.{SelectedVersion}", "21:40"),
        new(2, $"03 架空のおまけ.{SelectedVersion}", "5:05"),
    ];

    /// <summary>流している曲（流していなければ null）。開いただけでは流さない。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NowPlayingText))]
    public partial OpenPracticeTrack? PlayingTrack { get; private set; }

    public string NowPlayingText => PlayingTrack is { } track ? $"▶ {track.Name}" : "まだ再生していません（開いただけでは流しません）";

    // ---- マンガ ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PageText), nameof(IsBookmarked))]
    public partial int Page { get; private set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBookmarked), nameof(BookmarkText))]
    public partial int? Bookmark { get; private set; }

    public string PageText => $"{Page} / {MangaPages}";
    public bool IsBookmarked => Bookmark == Page;
    public string BookmarkText => Bookmark is { } page ? $"しおり: {page} ページ" : "しおりなし";

    // ---- ゲーム ----

    [ObservableProperty]
    public partial bool IsLaunchConfirmed { get; private set; }

    // ---- 課題 ----

    [ObservableProperty]
    public partial IReadOnlyList<PracticeStep> Steps { get; private set; } = [];

    [ObservableProperty]
    public partial string Message { get; private set; } = "";

    [ObservableProperty]
    public partial string ProgressText { get; private set; } = "";

    [ObservableProperty]
    public partial bool IsComplete { get; private set; }

    private bool _seeked, _resumed;

    /// <summary>作品を開く（一覧のダブルクリック・「開く」と同じ）。</summary>
    [RelayCommand]
    private void Open(OpenPracticeWork? work)
    {
        if (work is null)
            return;
        Close();
        Opened = work;
        switch (work.Kind)
        {
            case "動画":
                Position = SavedPosition;
                IsPlaying = true;
                if (SavedPosition > 0)
                    _resumed = true;
                Update(SavedPosition > 0
                    ? $"「{work.Title}」を {PlayerViewModel.Clock(SavedPosition)} から再生します（続きから）。"
                    : $"「{work.Title}」を再生します。Space で停止、→ で 10 秒進みます。");
                break;
            case "音声":
                Update("下から音声のシートが出ました。開いただけでは流しません。版とトラックを選んで再生します。");
                break;
            case "マンガ":
                Update($"ビューアで開きました（{PageText}）。右開きなので、← か Space で次のページです。");
                break;
            default:
                Update($"「{work.Title}」を起動しますか？ 走査のときや開いただけでは起動しません。");
                break;
        }
    }

    /// <summary>閉じる（Esc）。動画は今の位置を続きからに残す。</summary>
    [RelayCommand]
    private void Close()
    {
        if (Opened is null)
            return;
        var was = Opened;
        if (IsVideoOpen)
        {
            SavedPosition = Position >= VideoLength ? 0 : Position;
            IsPlaying = false;
        }
        Opened = null;
        Update(was.Kind == "動画" && SavedPosition > 0
            ? $"閉じました。続きから {PlayerViewModel.Clock(SavedPosition)} を残しました。もう一度開くと、そこから再生します。"
            : "閉じました。");
    }

    /// <summary>再生・一時停止（Space）。</summary>
    [RelayCommand]
    private void TogglePlay()
    {
        if (!IsVideoOpen)
            return;
        IsPlaying = !IsPlaying;
        Update(IsPlaying ? "再生しています。" : $"{PlayerViewModel.Clock(Position)} で止めました。");
    }

    [RelayCommand]
    private void SeekForward() => Seek(PlayerViewModel.SeekStep);

    [RelayCommand]
    private void SeekBackward() => Seek(-PlayerViewModel.SeekStep);

    private void Seek(double seconds)
    {
        if (!IsVideoOpen)
            return;
        Position = Math.Clamp(Position + seconds, 0, VideoLength);
        if (seconds > 0)
            _seeked = true;
        Update(seconds > 0 ? $"10 秒進めました（{PlayerViewModel.Clock(Position)}）。" : $"10 秒戻しました（{PlayerViewModel.Clock(Position)}）。");
    }

    /// <summary>時間を進める（画面の時計から 1 秒ごとに呼ぶ）。</summary>
    public void Tick(double seconds)
    {
        if (!IsVideoOpen || !IsPlaying)
            return;
        Position = Math.Min(VideoLength, Position + seconds);
        if (Position >= VideoLength)
            IsPlaying = false;
    }

    partial void OnSelectedVersionChanged(string value)
    {
        PlayingTrack = null;
        if (IsAudioOpen)
            Update($"版を「{value}」にしました。トラックを選んで再生します。");
    }

    /// <summary>トラックを再生する（シートのトラックをダブルクリック・▶）。</summary>
    [RelayCommand]
    private void PlayTrack(OpenPracticeTrack? track)
    {
        if (!IsAudioOpen || track is null)
            return;
        PlayingTrack = track;
        Update($"「{track.Name}」を再生します（練習なので音は出ません）。シートをしまうと、下に再生バーが残ります。");
    }

    /// <summary>次のページ（右開き: ← / Space / ↓）。</summary>
    [RelayCommand]
    private void NextPage() => TurnPage(1);

    /// <summary>前のページ（右開き: → / ↑）。</summary>
    [RelayCommand]
    private void PreviousPage() => TurnPage(-1);

    private void TurnPage(int step)
    {
        if (!IsMangaOpen)
            return;
        var next = Math.Clamp(Page + step, 1, MangaPages);
        if (next == Page)
        {
            Update(step > 0 ? "最後のページです。" : "最初のページです。");
            return;
        }
        Page = next;
        Update($"{PageText} ページ。");
    }

    /// <summary>しおり（B）: 今のページに付ける・外す。</summary>
    [RelayCommand]
    private void ToggleBookmark()
    {
        if (!IsMangaOpen)
            return;
        Bookmark = IsBookmarked ? null : Page;
        Update(Bookmark is null ? "しおりを外しました。" : $"{Page} ページにしおりを付けました。");
    }

    /// <summary>起動の確認の「起動する」。練習なので起動しない。</summary>
    [RelayCommand]
    private void Launch()
    {
        if (!IsGameOpen)
            return;
        IsLaunchConfirmed = true;
        Opened = null;
        Update("「起動する」を押しました。練習なので起動しません。本番では、このボタンを押したときだけゲームを起動します。");
    }

    [RelayCommand]
    private void Reset()
    {
        Opened = null;
        Position = 0;
        IsPlaying = false;
        SavedPosition = 0;
        SelectedVersion = "mp3";
        PlayingTrack = null;
        Page = 1;
        Bookmark = null;
        IsLaunchConfirmed = false;
        _seeked = _resumed = false;
        Update("作品を選んで「開く」を押すか、ダブルクリックしてください。");
    }

    private void Update(string message)
    {
        var steps = new (string Title, string Hint, bool Done)[]
        {
            ("動画を開いて、10 秒進める", "「架空アニメ - 01」を開き、→ を押します（← で戻る、Space で停止・再生）。", _seeked),
            ("閉じて、もう一度開く（続きから）", "Esc で閉じると位置が残り、一覧に「続きから」が出ます。もう一度開くと、そこから再生します。", _resumed),
            ("音声の 2 曲目を再生する", "音声作品を開きます（自動では流れません）。版（mp3 / wav）を選び、「02」の ▶ を押します。", PlayingTrack?.Index == 1),
            ("マンガを 5 ページ目まで読んで、しおり", "マンガを開き、← か Space で次のページへ（右開き）。5 ページ目以降で B を押します。", Bookmark >= 5),
            ("ゲームの起動の確認を出す", "ゲームを開くと、すぐには起動せず確認が出ます。「起動する」を押します（練習なので起動しません）。", IsLaunchConfirmed),
        };
        var current = Array.FindIndex(steps, s => !s.Done);
        Steps = steps.Select((s, i) => new PracticeStep(i + 1, s.Title, s.Hint, s.Done, i == current)).ToList();
        ProgressText = $"{steps.Count(s => s.Done)} / {steps.Length}";
        IsComplete = current < 0;
        Message = message + (IsComplete ? "　✓ すべてできました" : "");
    }
}
