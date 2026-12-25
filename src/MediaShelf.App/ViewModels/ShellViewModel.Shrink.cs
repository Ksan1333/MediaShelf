using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>前に容量を減らせるものを調べたときのこと（設定に覚える）。Bytes は、空けられる見込み。</summary>
public sealed record ShrinkMemo(DateTime AtUtc, long Bytes);

/// <summary>変換する前のファイルを残す日数。</summary>
public sealed record ShrinkKeepOption(int Days)
{
    public string Label => $"{Days} 日";
}

/// <summary>変換の型のカード。</summary>
public sealed partial class ShrinkKindCard(ShrinkKind kind, string title, string note) : ObservableObject
{
    public ShrinkKind Kind { get; } = kind;

    public string Title { get; } = title;

    public string Note { get; } = note;

    [ObservableProperty]
    public partial string SavingText { get; set; } = "…";

    [ObservableProperty]
    public partial bool IsChosen { get; set; }
}

/// <summary>
/// 容量を減らすの 1 行。絵は、初めて画面に出たときに読む。ダブルクリックで開く。
/// 2026-12-21 ユーザー「元に戻せるものをダブルタップとかで開けるようにしてほしい。後はサムネも表示してほしい」
/// </summary>
/// <param name="filePath">絵を出し、開くファイル（null ならどちらもしない）。</param>
public abstract class ShrinkFileRow(string? filePath, Action<ShrinkFileRow>? requestThumbnail) : ObservableObject
{
    private BitmapSource? _thumbnail;
    private bool _thumbnailRequested;

    public string? FilePath { get; } = filePath;

    public BitmapSource? Thumbnail
    {
        get
        {
            if (!_thumbnailRequested && FilePath is not null && requestThumbnail is not null)
            {
                _thumbnailRequested = true;
                requestThumbnail(this);
            }
            return _thumbnail;
        }
    }

    /// <summary>頼んだ絵を読まなかった（通り過ぎた）: 次に画面に出たとき、もう一度頼む。</summary>
    internal void AskThumbnailAgain() => _thumbnailRequested = false;

    internal void SetThumbnail(BitmapSource? image)
    {
        _thumbnail = image;
        OnPropertyChanged(nameof(Thumbnail));
    }
}

/// <summary>変換すると小さくなりそうなファイルの 1 行。</summary>
/// <param name="fit">動画を縮める先（縮めないなら null）。</param>
public sealed partial class ShrinkRow(ShrinkCandidate file, ShrinkKind kind, ShrinkFit? fit, Action changed, Action<ShrinkFileRow>? requestThumbnail = null)
    : ShrinkFileRow(file.Path, requestThumbnail)
{
    public ShrinkCandidate File { get; } = file;

    public string Name { get; } = Path.GetFileName(file.Path);

    public string InfoText { get; } = file.Video is { } v
        ? $"{v.CodecText}・{v.BitRateText}・{v.Width}×{v.Height}" + (fit is { } box && box.Shrinks(v.Width, v.Height) && box.Apply(v.Width, v.Height) is var (w, h) ? $" → {w}×{h}" : "")
        : Path.GetExtension(file.Path).TrimStart('.').ToUpperInvariant();

    public string SizeText { get; } = MoveExecutor.FormatBytes(file.Size);

    public string SavingText { get; } = "−" + MoveExecutor.FormatBytes(file.SavingOf(kind, fit is not null));

    [ObservableProperty]
    public partial bool IsChosen { get; set; }

    partial void OnIsChosenChanged(bool value) => changed();
}

/// <summary>「変換前」に残している元のファイルの 1 行。絵と、ダブルクリックで開くのは変換したほう（できを確かめる）。</summary>
public sealed class ShrinkKeptRow(KeptOriginal kept, DateTime nowUtc, int days, Action<ShrinkFileRow>? requestThumbnail = null)
    : ShrinkFileRow(kept.MadeFullPath, requestThumbnail)
{
    public ShrinkJob Job { get; } = kept.Job;

    /// <summary>「変換前」に残している元のファイル（ドライブがつながっていなければ null）。</summary>
    public string? OriginalPath { get; } = kept.FullPath;

    public string Name { get; } = Path.GetFileName(kept.Job.SourcePath);

    public string ToolTip { get; } = kept.FullPath ?? "ドライブがつながっていません";

    public bool IsConnected { get; } = kept.FullPath is not null;

    public int DaysLeft { get; } = Math.Max(0, days - (int)(nowUtc - kept.Job.MadeAtUtc).TotalDays);

    public string SizeText => $"{MoveExecutor.FormatBytes(Job.SizeBefore)} → {MoveExecutor.FormatBytes(Job.SizeAfter)}";

    public string StateText => !IsConnected ? "ドライブがつながっていません" : DaysLeft == 0 ? "もう消せます" : $"あと {DaysLeft} 日";
}

// 容量を減らす変換（docs/design/features/shrink.md）。お手入れの中の 1 枚。元のファイルは「変換前」に残し、日数がたっても、一覧を確かめて押すまで消さない。
public sealed partial class ShellViewModel
{
    public const string ShrinkLabel = "容量を減らす";
    public const int ShrinkKeepDefault = 30;

    /// <summary>「試しに変換」で見る場面（動画の長さに対する割合。押すたびに次へ）。</summary>
    private static readonly double[] TrialScenes = [0.33, 0.66, 0.15, 0.85, 0.5];

    private readonly CareCard _shrinkCare = new(ShrinkLabel, "\uE73F", "大きすぎる動画と画像を、見た目をほぼ変えずに小さくする");
    private readonly List<string> _shrinkFolders = [];
    private ShrinkMemo? _lastShrink;
    private ShrinkSurvey? _shrinkSurvey;
    private BackgroundJob? _shrinkJob;
    private int _shrinkKeepDays = ShrinkKeepDefault;
    private int _trialScene;
    private long _shrinkFreed;

    public bool IsShrinkPage => SelectedNav?.IsShrink == true;

    /// <summary>画面を開いたときの読み込み（テストで待つ）。</summary>
    internal Task ShrinkLoading { get; private set; } = Task.CompletedTask;

    public IReadOnlyList<ShrinkKindCard> ShrinkKinds { get; } =
    [
        new(ShrinkKind.Video, "動画「おすすめ」", "H.265・GPU があれば速く変換") { IsChosen = true },
        new(ShrinkKind.SmallerVideo, "動画「より小さく」", "AV1・時間がかかり、古いスマホでは見られないことがある"),
        new(ShrinkKind.Picture, "画像「劣化なし」", "WebP・見た目はまったく同じ"),
    ];

    private ShrinkKind ChosenShrink => ShrinkKinds.First(k => k.IsChosen).Kind;

    // ---- 画面の大きさまで縮める（2026-12-21 ユーザー「4K 動画もあると思うんだけど、ディスプレイ性能的にそこまで描けてない気がする」） ----

    /// <summary>いちばん大きいディスプレイの大きさ（テスト・見本では差し替える）。</summary>
    internal static Func<ShrinkFit> ScreenSize { get; set; } = Screens.Largest;

    private ShrinkFit? _screenFit;
    private bool _shrinkFitScreen;

    private ShrinkFit ScreenFit => _screenFit ??= ScreenSize();

    /// <summary>動画を画面の大きさまで縮める（初めは切。設定に覚える）。</summary>
    public bool ShrinkFitScreen
    {
        get => _shrinkFitScreen;
        set
        {
            if (value == _shrinkFitScreen || IsShrinkBusy)
            {
                OnPropertyChanged();
                return;
            }
            _shrinkFitScreen = value;
            OnPropertyChanged();
            SaveSettings();
            ShowShrinkRows();
        }
    }

    public string ShrinkFitText => $"画面の大きさまで縮める（{ScreenFit} まで）";

    public string ShrinkFitNote => "それより大きい動画（4K など）だけを縮めます。今の画面で見る分には変わりませんが、縮めた細かさは戻せません";

    /// <summary>動画の型を選んでいる（画像は縮めない）。</summary>
    public bool CanFitShrink => ChosenShrink != ShrinkKind.Picture;

    /// <summary>調べている・変換している間は変えない。</summary>
    public bool CanFitShrinkNow => !IsShrinkBusy;

    /// <summary>今の選び方で縮める先（縮めないなら null）。</summary>
    private ShrinkFit? ActiveFit(ShrinkKind kind) => _shrinkFitScreen && kind != ShrinkKind.Picture ? ScreenFit : null;

    [ObservableProperty]
    public partial IReadOnlyList<ShrinkRow> ShrinkRows { get; private set; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTryShrink))]
    public partial ShrinkRow? FocusedShrink { get; set; }

    partial void OnFocusedShrinkChanged(ShrinkRow? value)
    {
        _trialScene = 0;
        (TrialBefore, TrialAfter) = (null, null);
        TrialText = value is null ? "一覧から 1 つ選ぶと、変換する前と後を見比べられます。" : $"「{value.Name}」を少しだけ変換して、見比べます。元のファイルは変えません。";
    }

    /// <summary>調べている・変換している。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShrinkHeading), nameof(ShrinkAction), nameof(CanShrinkChosen), nameof(CanTouchOriginals), nameof(CanFitShrinkNow))]
    public partial bool IsShrinkBusy { get; private set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsShrinkCounting))]
    public partial double? ShrinkPercent { get; private set; }

    public bool IsShrinkCounting => ShrinkPercent is null;

    /// <summary>今のファイルの進み具合（調べている間は null）。</summary>
    [ObservableProperty]
    public partial double? ShrinkFilePercent { get; private set; }

    /// <summary>いくつものファイルを扱っている（1 つだけの変換は、棒を 1 本にする）。</summary>
    [ObservableProperty]
    public partial bool IsShrinkMany { get; private set; }

    /// <summary>進み具合（全体・文・今のファイル・いくつものファイルか）。</summary>
    private delegate void ShrinkReport(double? percent, string text, double? file, bool many);

    [ObservableProperty]
    public partial string ShrinkProgressText { get; private set; } = "";

    public string ShrinkHeading => IsShrinkBusy ? _shrinkSurvey is null ? "調べています…" : "変換しています…"
        : _shrinkSurvey is null ? _lastShrink is { } last ? $"{Ago(DateTime.UtcNow - last.AtUtc)}に調べました" : "まだ調べていません"
        : ShrinkTotal is > 0 and var total ? $"約 {MoveExecutor.FormatBytes(total)} 空けられる見込み" : "小さくできるファイルは見つかりませんでした";

    public string ShrinkNote => $"動画は画質が少し落ちます。元のファイルは同じドライブの「変換前」に {_shrinkKeepDays} 日残り、その間はいつでも戻せます。空くのは、そのあと消したときです。";

    public string ShrinkAction => IsShrinkBusy ? "中止" : _shrinkSurvey is null ? "調べる" : "調べ直す";

    /// <summary>空けられる見込み（1 つのファイルは、減るほうの型で数える）。</summary>
    private long ShrinkTotal => _shrinkSurvey?.Candidates.Sum(c => c.IsPicture ? c.Saving : Math.Max(c.SavingOf(ShrinkKind.Video, _shrinkFitScreen), c.SavingOf(ShrinkKind.SmallerVideo, _shrinkFitScreen))) ?? 0;

    public string ShrinkSkippedText
    {
        get
        {
            if (_shrinkSurvey is not { } survey)
                return "";
            List<string> parts = [];
            if (survey.Problem is { } problem)
                parts.Add(problem + "。");
            if (survey.Broken > 0)
                parts.Add($"壊れた疑いのある・読めない {survey.Broken:N0} 件は変換しません（「ファイルの見張り」で確かめられます）。");
            if (survey.Protected > 0)
                parts.Add($"保管フォルダー・ゲームの中などの {survey.Protected:N0} 件は変換しません。");
            if (survey.Refused > 0)
                parts.Add($"前に変換できなかった {survey.Refused:N0} 件は出していません。");
            return string.Join("\n", parts);
        }
    }

    private List<ShrinkRow> ChosenShrinkRows => [.. ShrinkRows.Where(r => r.IsChosen)];

    public bool CanShrinkChosen => !IsShrinkBusy && ShrinkRows.Any(r => r.IsChosen);

    public string ShrinkChosenText => ChosenShrinkRows is { Count: > 0 } rows ? $"選んだ {rows.Count:N0} 件を変換…" : "変換…";

    /// <summary>すべて選んだか（一部だけなら null）。</summary>
    public bool? AllShrinkChosen
    {
        get => ShrinkRows.Count(r => r.IsChosen) is var n && n == 0 ? false : n == ShrinkRows.Count ? true : null;
        set
        {
            _choosingAll = true;
            foreach (var row in ShrinkRows)
                row.IsChosen = value == true;
            _choosingAll = false;
            RaiseShrinkChoice();
        }
    }

    private bool _choosingAll;

    private void RaiseShrinkChoice()
    {
        if (_choosingAll)
            return;
        OnPropertyChanged(nameof(AllShrinkChosen));
        OnPropertyChanged(nameof(CanShrinkChosen));
        OnPropertyChanged(nameof(ShrinkChosenText));
    }

    private void RaiseShrink()
    {
        foreach (var name in new[] { nameof(ShrinkHeading), nameof(ShrinkAction), nameof(ShrinkSkippedText), nameof(ShrinkFolderText), nameof(ShrinkFolders), nameof(ShrinkNote) })
            OnPropertyChanged(name);
        RaiseShrinkChoice();
    }

    // ---- 行の絵と、開く ----

    private Action<ShrinkFileRow>? _requestShrinkThumbnail;

    private Action<ShrinkFileRow>? RequestShrinkThumbnail => _thumbnails is null ? null : _requestShrinkThumbnail ??= row => _ = LoadShrinkThumbnailAsync(row);

    private async Task LoadShrinkThumbnailAsync(ShrinkFileRow row)
    {
        if (row.FilePath is not { } path || _thumbnails is not { } thumbnails)
            return;
        string? stamp = null;
        string? Stamp() => stamp ??= File.Exists(path) ? File.GetLastWriteTimeUtc(path).Ticks.ToString(CultureInfo.InvariantCulture) : null;
        try
        {
            row.SetThumbnail(await ReadThumbnailAsync(() => Stamp() is { } s ? thumbnails.LoadCachedFile(path, s) : null,
                () => Stamp() is { } s ? thumbnails.MakeFile(path, s) : null));
        }
        catch (OperationCanceledException)
        {
            row.AskThumbnailAgain();
        }
    }

    /// <summary>行のファイルを、いつものアプリで開く（元に戻せるものは、変換したほう）。</summary>
    [RelayCommand]
    private void OpenShrinkFile(ShrinkFileRow? row)
    {
        if (row?.FilePath is { } path)
            OpenFileOrInApp(path);
        else if (row is ShrinkKeptRow)
            StatusText = "ドライブがつながっていません";
    }

    /// <summary>「変換前」に残している元のファイルを開く（見比べる）。</summary>
    [RelayCommand]
    private void OpenShrinkOriginal(ShrinkKeptRow? row)
    {
        if (row?.OriginalPath is { } path)
            OpenFileOrInApp(path);
        else if (row is not null)
            StatusText = "ドライブがつながっていません";
    }

    [RelayCommand]
    private void RevealShrinkFile(ShrinkFileRow? row)
    {
        if (row?.FilePath is { } path)
            ShowPlaceOf(path);
    }

    // ---- 調べるフォルダー ----

    public IReadOnlyList<string> ShrinkFolders => [.. _shrinkFolders];

    public string ShrinkFolderText => _shrinkFolders.Count == 0 ? "調べるフォルダー：すべて" : $"調べるフォルダー：{_shrinkFolders.Count:N0} か所";

    [RelayCommand]
    private void AddShrinkFolder()
    {
        foreach (var path in _dialogs.PickFolders("容量を減らすものを調べるフォルダーを選ぶ"))
            if (!_shrinkFolders.Contains(path, StringComparer.OrdinalIgnoreCase))
                _shrinkFolders.Add(path);
        RaiseShrink();
        SaveSettings();
    }

    [RelayCommand]
    private void RemoveShrinkFolder(string? path)
    {
        if (path is null || !_shrinkFolders.Remove(path))
            return;
        RaiseShrink();
        SaveSettings();
    }

    // ---- 調べる ----

    [RelayCommand]
    private void ChooseShrinkKind(ShrinkKindCard? card)
    {
        if (card is null || card.IsChosen || IsShrinkBusy)
            return;
        foreach (var kind in ShrinkKinds)
            kind.IsChosen = kind == card;
        ShowShrinkRows();
    }

    private void ShowShrinkRows()
    {
        var (kind, fit) = (ChosenShrink, ActiveFit(ChosenShrink));
        ShrinkRows = _shrinkSurvey is { } survey
            ? [.. survey.Candidates.Where(c => c.SavingOf(kind, fit is not null) > 0).OrderByDescending(c => c.SavingOf(kind, fit is not null)).Select(c => new ShrinkRow(c, kind, fit, RaiseShrinkChoice, RequestShrinkThumbnail))] : [];
        OnPropertyChanged(nameof(CanFitShrink));
        ShowShrinkSavings();
        FocusedShrink = ShrinkRows.FirstOrDefault();
        RaiseShrink();
    }

    private void ShowShrinkSavings()
    {
        foreach (var card in ShrinkKinds)
            card.SavingText = _shrinkSurvey is null ? "見込み —" : $"見込み {MoveExecutor.FormatBytes(_shrinkSurvey.Candidates.Sum(c => c.SavingOf(card.Kind, ActiveFit(card.Kind) is not null)))}";
    }

    /// <summary>「調べる」・「中止」。</summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleShrinkAsync()
    {
        if (IsShrinkBusy)
            StopShrinking();
        else
            await FindShrinkableAsync();
    }

    private void StopShrinking()
    {
        if (_shrinkJob is { } job)
            Jobs.Queue.Stop(job);
    }

    private async Task FindShrinkableAsync()
    {
        if (IsShrinkBusy || !IsFeatureOn(Feature.Shrink))
            return;
        _shrinkSurvey = null;
        ShowShrinkRows();
        IReadOnlyList<string> folders = [.. _shrinkFolders];
        var screen = ScreenFit;
        ShrinkSurvey? found = null;
        var error = await RunShrinkJobAsync("小さくできるファイルを調べる", (turns, report) =>
            found = _library.FindShrinkable(folders, (done, total) => report(100.0 * done / total, $"{done:N0} / {total:N0} 件", null, total > 1), new JobReads(turns), turns.Cancel, screen));
        if (found is not null)
        {
            _shrinkSurvey = found;
            _lastShrink = new ShrinkMemo(DateTime.UtcNow, ShrinkTotal);
            SaveSettings();
        }
        else
            StatusText = error is null ? "調べるのを中止しました" : $"調べられませんでした: {error}";
        ShowShrinkRows();
        RefreshCare();
    }

    /// <summary>列に並べて行い、進み具合を画面と「裏の作業」に出す。失敗したら理由（中止は null）。</summary>
    private async Task<string?> RunShrinkJobAsync(string name, Action<JobTurns, ShrinkReport> work)
    {
        (ShrinkPercent, ShrinkProgressText, ShrinkFilePercent, IsShrinkMany) = (null, "順番を待っています", null, false);
        IsShrinkBusy = true;
        string? error = null;
        var activity = BeginActivity(name + "…", ToggleShrinkCommand);
        var progress = new ThrottledProgress<(double? Percent, string Text, double? File, bool Many)>(p =>
        {
            if (!IsShrinkBusy)
                return;
            (ShrinkPercent, ShrinkProgressText, ShrinkFilePercent, IsShrinkMany) = p;
            activity.Show(p.Percent, p.File, p.Many);
            activity.Detail = p.Text;
        });
        try
        {
            var job = _shrinkJob = Jobs.Queue.AddOnce(name, JobPriority.Started, turns =>
            {
                JobDisks.Forget();
                try
                {
                    work(turns, (percent, text, file, many) =>
                    {
                        turns.Report(percent, text, file, many);
                        ((IProgress<(double?, string, double?, bool)>)progress).Report((percent, text, file, many));
                    });
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    CrashLog.Write($"{name}: {ex}");
                    throw new JobFailedException(error = ex.Message);
                }
                return Task.CompletedTask;
            });
            activity.Job = job;
            await job.Completion;
            return error;
        }
        finally
        {
            EndActivity(activity);
            _shrinkJob = null;
            IsShrinkBusy = false;
        }
    }

    // ---- 変換する ----

    [RelayCommand]
    private async Task ShrinkChosenAsync()
    {
        var (rows, kind) = (ChosenShrinkRows, ChosenShrink);
        if (rows.Count == 0 || IsShrinkBusy)
            return;
        var fit = ActiveFit(kind);
        List<ShrinkCandidate> files = [.. rows.Select(r => r.File)];
        var shortBackups = await Task.Run(() => _library.FindShortBackups(files, kind, fit is not null));
        List<string> details =
        [
            $"型: {ShrinkKinds.First(k => k.Kind == kind).Title}",
            .. fit is { } box ? [$"{box} より大きい動画は、{box} まで縮めます（縮めた細かさは戻せません）"] : Array.Empty<string>(),
            $"{MoveExecutor.FormatBytes(files.Sum(f => f.Size))} → 約 {MoveExecutor.FormatBytes(files.Sum(f => f.Size - f.SavingOf(kind, fit is not null)))}（見込み）",
            .. shortBackups.Select(d => $"バックアップ先 {d} の空きが足りなくなるかもしれません（次にバックアップするとき、新しい方と古い方の両方が入ります）"),
        ];
        if (!_dialogs.Confirm($"{rows.Count:N0} 件を変換しますか？", $"元のファイルは「変換前」に {_shrinkKeepDays} 日残り、いつでも戻せます。タグ・お気に入り・続きからは、そのまま引き継ぎます。", details, "変換する"))
            return;
        ShrinkRun? run = null;
        var error = await RunShrinkJobAsync("容量を減らす変換", (turns, report) =>
            run = _library.Shrink([.. files.Select(f => f.Path)], kind, () => Create is { Run.IsActive: true }, p => report(100 * (p.Done + (p.Part ?? 0)) / p.Total,
                $"{p.Done + 1:N0} / {p.Total:N0} 件・{Path.GetFileName(p.Path)}{(p.Part is null ? "・生成が終わるのを待っています" : "")}", 100 * (p.Part ?? 0), p.Total > 1), turns, turns.Cancel, fit));
        await AfterShrunkAsync(files, run, error);
    }

    private async Task AfterShrunkAsync(IReadOnlyList<ShrinkCandidate> files, ShrinkRun? run, string? error)
    {
        if (run is null)
        {
            StatusText = error is null ? "変換を中止しました" : $"変換できませんでした: {error}";
            return;
        }
        if (run.Done.Count > 0)
        {
            await MergeWorksAsync([.. run.Done.Select(j => j.WorkId).OfType<string>().Distinct()]);
            IReadOnlyList<string> ids = [.. run.Done.Select(j => j.Id)];
            var label = run.Done.Count == 1 ? $"「{UndoName(Path.GetFileName(run.Done[0].SourcePath))}」を小さくした" : $"{run.Done.Count:N0} 件を小さくした";
            PushUndo(new UndoStep(label, run.Done.Count == 1 ? "元のファイルに戻しました" : $"{run.Done.Count:N0} 件を元のファイルに戻しました", () => RestoreOriginalsAsync(ids)));
        }
        // 変換したもの・できなかったものは、一覧から外す（並べた順に進むので、途中で止めたら先頭から終えた数だけ）
        // 2026-12-21: 何万件の候補を画面のスレッドで比べて 1 秒ほど止まった（crash.log）ので、裏で比べる
        if (_shrinkSurvey is { } survey)
        {
            var done = run.Done.Count + run.Failed.Count;
            var left = await Task.Run(() =>
            {
                var gone = files.Take(done).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return survey with { Candidates = [.. survey.Candidates.Where(c => !gone.Contains(c.Path))] };
            });
            if (ReferenceEquals(_shrinkSurvey, survey)) // 比べている間に調べ直していなければ
                _shrinkSurvey = left;
        }
        ShowShrinkRows();
        await LoadKeptOriginalsAsync();
        var saved = run.Done.Sum(j => j.SizeBefore - j.SizeAfter);
        StatusText = (run.Cancelled ? "途中で止めました。" : "") + $"{run.Done.Count:N0} 件を小さくしました（{_shrinkKeepDays} 日後に {MoveExecutor.FormatBytes(saved)} 空く見込み）";
        if (run.Failed.Count > 0)
            _dialogs.Confirm($"{run.Failed.Count:N0} 件は変換できませんでした", "元のファイルはそのままです。", [.. run.Failed.Take(50).Select(f => $"{Path.GetFileName(f.Path)}: {f.Problem}")], "閉じる");
    }

    // ---- 残している元のファイル ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasKeptOriginals), nameof(KeptOriginalsHeading), nameof(CanDeleteOriginals), nameof(CanDeleteAllOriginals), nameof(DeleteOriginalsText))]
    public partial IReadOnlyList<ShrinkKeptRow> KeptOriginals { get; private set; } = [];

    public bool HasKeptOriginals => KeptOriginals.Count > 0;

    /// <summary>日数がたって、もう消せるもの。</summary>
    private List<ShrinkKeptRow> DueOriginals => [.. KeptOriginals.Where(k => k.IsConnected && k.DaysLeft == 0)];

    public string KeptOriginalsHeading => $"元に戻せるもの（{KeptOriginals.Count:N0} 件・消すと {MoveExecutor.FormatBytes(KeptOriginals.Sum(k => k.Job.SizeBefore))} 空く）";

    public string ShrinkFreedText => _shrinkFreed > 0 ? $"これまでに空けた大きさ {MoveExecutor.FormatBytes(_shrinkFreed)}" : "";

    public bool CanTouchOriginals => !IsShrinkBusy;

    public bool CanDeleteOriginals => DueOriginals.Count > 0;

    public bool CanDeleteAllOriginals => KeptOriginals.Any(k => k.IsConnected);

    public string DeleteOriginalsText => DueOriginals is { Count: > 0 } due ? $"{_shrinkKeepDays} 日たった {due.Count:N0} 件を消す…" : $"{_shrinkKeepDays} 日たったものを消す…";

    public static IReadOnlyList<ShrinkKeepOption> ShrinkKeepOptions { get; } = [new(7), new(30), new(90)];

    public ShrinkKeepOption ShrinkKeep
    {
        get => ShrinkKeepOptions.FirstOrDefault(o => o.Days == _shrinkKeepDays) ?? ShrinkKeepOptions[1];
        set
        {
            if (value is null || value.Days == _shrinkKeepDays)
                return;
            _shrinkKeepDays = value.Days;
            OnPropertyChanged();
            RaiseShrink();
            SaveSettings();
            ShrinkLoading = LoadKeptOriginalsAsync();
        }
    }

    internal async Task LoadKeptOriginalsAsync()
    {
        if (!IsFeatureOn(Feature.Shrink) || _library is null)
            return;
        var (kept, freed) = await Task.Run(_library.GetKeptOriginals);
        ShowKeptOriginals(kept, freed);
    }

    private void ShowKeptOriginals(IReadOnlyList<KeptOriginal> kept, long freed)
    {
        _shrinkFreed = freed;
        KeptOriginals = [.. kept.Select(k => new ShrinkKeptRow(k, DateTime.UtcNow, _shrinkKeepDays, RequestShrinkThumbnail))];
        OnPropertyChanged(nameof(ShrinkFreedText));
        RefreshCare();
    }

    [RelayCommand]
    private async Task RestoreShrunkAsync(ShrinkKeptRow? row)
    {
        if (row is null || IsShrinkBusy)
            return;
        var error = await RestoreOriginalsAsync([row.Job.Id]);
        StatusText = error is null ? $"「{row.Name}」を元のファイルに戻しました" : $"戻せませんでした: {error}";
    }

    [RelayCommand]
    private async Task RestoreAllShrunkAsync()
    {
        var rows = KeptOriginals.Where(k => k.IsConnected).ToList();
        if (rows.Count == 0 || IsShrinkBusy
            || !_dialogs.Confirm($"{rows.Count:N0} 件を元のファイルに戻しますか？", "変換したファイルを消して、元のファイルに戻します。空く見込みだった大きさは空きません。", [], "戻す"))
            return;
        var error = await RestoreOriginalsAsync([.. rows.Select(r => r.Job.Id)]);
        StatusText = error is null ? $"{rows.Count:N0} 件を元のファイルに戻しました" : $"戻せなかったものがあります: {error}";
    }

    private async Task<string?> RestoreOriginalsAsync(IReadOnlyList<string> ids)
    {
        var (works, failed) = await Task.Run(() => _library.RestoreOriginals(ids));
        if (works.Count > 0)
            await MergeWorksAsync([.. works.Distinct()]);
        await LoadKeptOriginalsAsync();
        return failed.Count == 0 ? null : string.Join("・", failed.Take(3).Select(f => $"{f.Name}（{f.Problem}）")) + (failed.Count > 3 ? $" ほか {failed.Count - 3:N0} 件" : "");
    }

    /// <summary>日数がたった元のファイルを、一覧で確かめてから完全に消す。</summary>
    [RelayCommand]
    private Task DeleteOriginalsAsync() => DeleteKeptAsync(DueOriginals);

    /// <summary>日数を待たずに、元に戻せるものをすべて消す（2026-12-23 ユーザー希望「元に戻さずすべて削除するボタンがほしい」）。</summary>
    [RelayCommand]
    private Task DeleteAllOriginalsAsync() => DeleteKeptAsync([.. KeptOriginals.Where(k => k.IsConnected)]);

    private async Task DeleteKeptAsync(IReadOnlyList<ShrinkKeptRow> rows)
    {
        if (rows.Count == 0 || IsShrinkBusy)
            return;
        var early = rows.Count(k => k.DaysLeft > 0);
        if (!_dialogs.Confirm($"元のファイル {rows.Count:N0} 件を完全に消しますか？",
                $"変換したファイルは残り、{MoveExecutor.FormatBytes(rows.Sum(k => k.Job.SizeBefore))} 空きます。消すと、元の画質には戻せません（ごみ箱には入りません）。"
                + (early > 0 ? $"\n残しておく {_shrinkKeepDays} 日がまだたっていないものが {early:N0} 件あります。" : ""),
                [.. rows.Take(200).Select(k => $"{k.Name}（{k.SizeText}）"), .. rows.Count > 200 ? [$"ほか {rows.Count - 200:N0} 件"] : Array.Empty<string>()], "完全に消す"))
            return;
        var ids = rows.Select(k => k.Job.Id).ToList();
        var (_, failed) = await Task.Run(() => _library.DeleteOriginals(ids));
        await LoadKeptOriginalsAsync();
        StatusText = $"元のファイル {rows.Count - failed.Count:N0} 件を消しました" + (failed.Count > 0 ? $"（{failed.Count:N0} 件は残しました: {failed[0].Problem}）" : "");
    }

    // ---- 試しに変換 ----

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTrial))]
    public partial ImageSource? TrialBefore { get; private set; }

    [ObservableProperty]
    public partial ImageSource? TrialAfter { get; private set; }

    [ObservableProperty]
    public partial string TrialBeforeText { get; private set; } = "";

    [ObservableProperty]
    public partial string TrialAfterText { get; private set; } = "";

    [ObservableProperty]
    public partial string TrialText { get; private set; } = "一覧から 1 つ選ぶと、変換する前と後を見比べられます。";

    /// <summary>絵を縮めずに見る（細かい所の違いを見るため）。</summary>
    [ObservableProperty]
    public partial bool TrialActualSize { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanTryShrink), nameof(TrialAction))]
    public partial bool IsTryingShrink { get; private set; }

    public bool HasTrial => TrialBefore is not null;

    public bool CanTryShrink => !IsTryingShrink && FocusedShrink is not null;

    public string TrialAction => IsTryingShrink ? "変換しています…" : HasTrial && ChosenShrink != ShrinkKind.Picture ? "別の場面で試す" : "試しに変換";

    partial void OnTrialBeforeChanged(ImageSource? value) => OnPropertyChanged(nameof(TrialAction));

    [RelayCommand]
    private async Task TryShrinkAsync()
    {
        if (FocusedShrink is not { } row || IsTryingShrink)
            return;
        var (kind, file) = (ChosenShrink, row.File);
        var fit = ActiveFit(kind);
        var start = Math.Max(0, (file.Video?.Seconds ?? 0) * TrialScenes[_trialScene] - 5);
        IsTryingShrink = true;
        try
        {
            ShrinkTrial? trial = null;
            (ImageSource Before, ImageSource After)? pictures = null;
            string? error = null;
            var job = Jobs.Queue.AddOnce("試しに変換", JobPriority.Started, turns =>
            {
                try
                {
                    turns.Run([kind == ShrinkKind.Video ? JobResource.Gpu : JobResource.HeavyCpu], () => trial = _library.TryShrink(file, kind, start, turns.Cancel, fit));
                    if (trial is { Problem: null })
                        pictures = (PictureOf(trial.Before), PictureOf(trial.After));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new JobFailedException(error = ex.Message);
                }
                return Task.CompletedTask;
            });
            await job.Completion;
            if (FocusedShrink != row || ChosenShrink != kind || ActiveFit(kind) != fit)
                return; // 待つ間に、ほかのものを選んだ
            if (pictures is not { } shown || trial is null)
            {
                if (trial is { Refused: true, Problem: { } why })
                    DropShrinkRow(row, why);
                else
                    TrialText = error ?? trial?.Problem ?? "試すのを中止しました";
                return;
            }
            _trialScene = (_trialScene + 1) % TrialScenes.Length;
            (TrialAfter, TrialBefore) = (shown.After, shown.Before);
            (TrialBeforeText, TrialAfterText) = file.Video is { } video
                ? ($"元 {video.BitRateText}", $"変換後 {(video with { BitRate = (long)(trial.ExpectedSize * 8 / video.Seconds) }).BitRateText}") : ("元", "変換後");
            TrialText = $"真ん中の線を動かして見比べます。{MoveExecutor.FormatBytes(file.Size)} → {(file.IsPicture ? "" : "約 ")}{MoveExecutor.FormatBytes(trial.ExpectedSize)}";
        }
        finally
        {
            IsTryingShrink = false;
        }
    }

    /// <summary>変換できないと分かったものを、ほかの行の選択はそのままに一覧から外す。</summary>
    private void DropShrinkRow(ShrinkRow row, string why)
    {
        if (_shrinkSurvey is { } survey)
            _shrinkSurvey = survey with { Candidates = [.. survey.Candidates.Where(c => c != row.File)], Refused = survey.Refused + 1 };
        ShrinkRows = [.. ShrinkRows.Where(r => r != row)];
        ShowShrinkSavings();
        FocusedShrink = null;
        TrialText = $"「{row.Name}」は一覧から外しました。{why}。";
        RaiseShrink();
    }

    private static BitmapImage PictureOf(byte[] png)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }

    // ---- お手入れのカード ----

    private void RefreshShrinkCare(DateTime nowUtc)
    {
        var due = DueOriginals.Count;
        var waiting = KeptOriginals.Sum(k => k.Job.SizeBefore);
        _shrinkCare.State = IsShrinkBusy ? ShrinkHeading
            : _lastShrink is not { } last ? "まだ調べていません"
            : last.Bytes > 0 ? $"約 {MoveExecutor.FormatBytes(last.Bytes)} 空けられます" : "小さくできるものはありません";
        _shrinkCare.Detail = IsShrinkBusy ? ShrinkProgressText
            : due > 0 ? $"元のファイル {due:N0} 件を消せます（{_shrinkKeepDays} 日たちました）"
            : waiting > 0 ? $"元のファイルを残しています（消すと {MoveExecutor.FormatBytes(waiting)} 空く）"
            : _lastShrink is { } memo ? $"{Ago(nowUtc - memo.AtUtc)}に調べた" : "大きすぎる動画と画像を探します";
        (_shrinkCare.Percent, _shrinkCare.IsMany) = (!IsShrinkBusy ? null : ShrinkPercent ?? -1, IsShrinkMany);
        _shrinkCare.Action = IsShrinkBusy ? "中止" : due > 0 || _shrinkSurvey is not null ? "見る" : "調べる";
    }

    /// <summary>画面の書き出し用の見本（名前・数は架空）。</summary>
    internal void SeedShrink()
    {
        static ShrinkCandidate Video(string name, double gb, double seconds, string codec, long rate, int width = 1920, int height = 1080)
        {
            var info = new VideoInfo(seconds, width, height, rate, codec);
            var size = (long)(gb * (1L << 30));
            return new(@"D:\見本\動画\" + name, size, info, VideoShrinker.ExpectedSaving(info, size, ShrinkKind.Video), VideoShrinker.ExpectedSaving(info, size, ShrinkKind.SmallerVideo),
                VideoShrinker.ExpectedSaving(info, size, ShrinkKind.Video, ScreenSize()), VideoShrinker.ExpectedSaving(info, size, ShrinkKind.SmallerVideo, ScreenSize()));
        }
        _shrinkSurvey = new(
        [
            Video("見本のライブ.mov", 62, 3620, "prores", 147_000_000), Video("見本の発表会.m2ts", 18.2, 6500, "h264", 24_000_000),
            Video("見本の運動会.mov", 3.2, 860, "h264", 32_000_000), Video("見本の録画.mp4", 1.1, 790, "h264", 12_000_000),
            Video("見本の旅行 4K.mp4", 4.6, 1400, "h264", 27_000_000, 3840, 2160),
            new(@"D:\見本\絵\見本の絵.bmp", 48_000_000, null, 29_000_000, 0),
        ], 12, 3, 0);
        _lastShrink = new(DateTime.UtcNow.AddDays(-2), ShrinkTotal);
        ShowShrinkRows();
        foreach (var row in ShrinkRows.Take(3))
            row.IsChosen = true;
        FocusedShrink = ShrinkRows.ElementAtOrDefault(1);
        static KeptOriginal Kept(string name, double before, double after, int days) =>
            new(new(name, null, "", @"動画\" + name, @"変換前\動画\" + name, "", "", (long)(before * (1L << 30)), (long)(after * (1L << 30)), DateTime.UtcNow.AddDays(-days), ShrinkState.Kept), @"D:\変換前\動画\" + name);
        ShowKeptOriginals([Kept("見本の遠足.mov", 8.4, 2.9, 7), Kept("見本の卒業式.mov", 12.5, 4.1, 31)], 41L << 30);
        static BitmapSource Sample(byte shade)
        {
            var (w, h) = (640, 360);
            var pixels = new byte[w * h * 4];
            for (var i = 0; i < w * h; i++)
                (pixels[i * 4], pixels[(i * 4) + 1], pixels[(i * 4) + 2], pixels[(i * 4) + 3]) = ((byte)(120 + (i / w / 4)), (byte)(90 + shade), (byte)(60 + (i % w / 8)), 255);
            var picture = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, pixels, w * 4);
            picture.Freeze();
            return picture;
        }
        (TrialAfter, TrialBefore) = (Sample(8), Sample(0));
        foreach (var (row, i) in ShrinkRows.Cast<ShrinkFileRow>().Concat(KeptOriginals).Select((r, i) => (r, i)))
            row.SetThumbnail(Sample((byte)(i * 20)));
        (TrialBeforeText, TrialAfterText) = ("元 24 Mbps", "変換後 8.3 Mbps");
        TrialText = "真ん中の線を動かして見比べます。18.2 GB → 約 6.3 GB";
        RefreshCare();
    }
}
