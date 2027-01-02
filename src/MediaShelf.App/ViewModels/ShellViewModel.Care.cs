using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>前に重複を探したときのこと（設定に覚える）。Bytes は、1 件ずつ残すと空く大きさ。</summary>
public sealed record DuplicateMemo(DateTime AtUtc, int Groups, long Bytes);

/// <summary>お手入れの画面のカード 1 枚。押すと Page の画面に入り、ボタンはその場で始める。</summary>
public sealed partial class CareCard(string page, string glyph, string about) : ObservableObject
{
    public string Page { get; } = page;

    public string Glyph { get; } = glyph;

    /// <summary>何をする所か（マウスを乗せたとき）。</summary>
    public string About { get; } = about;

    /// <summary>今の様子（「9 日前に実行」など）。</summary>
    [ObservableProperty]
    public partial string State { get; set; } = "";

    /// <summary>確かめてほしいことなど（なければ空）。</summary>
    [ObservableProperty]
    public partial string Detail { get; set; } = "";

    [ObservableProperty]
    public partial bool NeedsAttention { get; set; }

    [ObservableProperty]
    public partial string Action { get; set; } = "";

    /// <summary>対象のフォルダー（チェックで選ぶ。掃除にはない。ShellViewModel.CareFolders.cs）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFolders))]
    public partial IReadOnlyList<CareFolder> Folders { get; set; } = [];

    public bool HasFolders => Folders.Count > 0;

    /// <summary>今、フォルダーを選び直せるか（動いている間は選べない）。</summary>
    [ObservableProperty]
    public partial bool CanPick { get; set; } = true;

    /// <summary>進んでいる割合（0〜100。null は進んでいない。-1 は割合が分からない）。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsBusy), nameof(IsIndeterminate))]
    public partial double? Percent { get; set; }

    public bool IsBusy => Percent is not null;

    public bool IsIndeterminate => Percent < 0;

    /// <summary>いくつものファイルを扱っている（棒を黄にする）。</summary>
    [ObservableProperty]
    public partial bool IsMany { get; set; } = true;
}

// ---- お手入れ（2026-12-16 ユーザー「バックアップと重複がなんかいまいちに思ってる。データ整理とかに名前変えてまとめちゃうのどうかな？」→ 案を承認）----
// 左の一覧の「バックアップ」と「重複」を 1 つにまとめ、設定の「データの掃除」もここに移した。開くとカードが並び、押すと細かい画面に入る（↑ で戻る）。
// 途中で止まった操作・中身が合わないファイルは、あるときだけいちばん上に出す。ごみ箱へ移すボタンは、この画面には置かない。
public sealed partial class ShellViewModel
{
    public const string CareLabel = "お手入れ";
    public const string BackupLabel = "バックアップ";
    public const string CleanupLabel = "掃除";

    public bool IsCarePage => SelectedNav?.IsCare == true;

    public bool IsCleanupPage => SelectedNav?.IsCleanup == true;

    private const string PickFolderAction = "フォルダーを選ぶ…";

    private DuplicateMemo? _lastDuplicates;

    private readonly CareCard _backupCare = new(BackupLabel, "", "決めたフォルダーを、別のドライブに同じ形で写しておく");
    private readonly CareCard _duplicateCare = new(DuplicatesHubLabel, "", "中身がまったく同じファイルを探して、片方をごみ箱へ移す");
    private readonly CareCard _cleanupCare = new(CleanupLabel, "", "使っていないサムネイルなど、要らなくなったデータを消す（作品のファイルには触らない）");

    private readonly CareCard _watchCare = new(WatchLabel, "\uE9D9", "変えていないのに中身が変わったファイルと、開けないファイルを探す");

    private readonly CareCard _phoneCare = new(RemoteLabel, "\uE8EA", "スマホから、この PC の作品を見る・端末をつなぐ");

    public IReadOnlyList<CareCard> CareCards =>
        [.. new[] { _backupCare, _duplicateCare, _cleanupCare, _watchCare, _shrinkCare, _phoneCare }.Where(c => FeatureOf(c.Page) is not { } feature || IsFeatureOn(feature))];

    /// <summary>カードの文を今の状態に合わせる（お手入れの画面を出しているときだけ）。</summary>
    internal void RefreshCare() => RefreshCare(DateTime.UtcNow);

    internal void RefreshCare(DateTime nowUtc)
    {
        if (!IsCarePage)
            return;
        RefreshCareFolders();
        var runs = Mirrors.Select(m => m.LastRun).ToList();
        var chosen = Mirrors.Count(m => !_mirrorOffPairs.Contains(m.Pair.Id));
        _backupCare.State = runs.Count == 0 ? "まだ決めていません"
            : runs.OfType<Core.Catalog.BackupRun>().MaxBy(r => r.AtUtc) is { } last ? $"{Ago(nowUtc - last.AtUtc)}に実行" : "まだ実行していません";
        _backupCare.NeedsAttention = runs.Count > 0 && BackupNeedsAttention;
        _backupCare.Detail = BackupProgress is { } running ? running.Title
            : _backupCare.NeedsAttention ? BackupStateTitle
            : runs.Count == 0 ? "写すフォルダーと、写す先を決めます" : $"{runs.Count:N0} 組" + (BackupPlaceCards.Any(c => c.HasAway) ? "・別の場所にもあります" : "");
        _backupCare.Percent = BackupProgress is { } p ? p.IsIndeterminate ? -1 : p.Percent : null;
        _backupCare.Action = BackupProgress is not null ? "中止" : runs.Count == 0 ? PickFolderAction
            : chosen == runs.Count ? "すべてバックアップ…" : chosen == 0 ? "バックアップ…" : $"選んだ {chosen:N0} 組をバックアップ…";

        _duplicateCare.State = IsFindingDuplicates ? "探しています…"
            : _lastDuplicates is not { } memo ? "まだ探していません"
            : memo.Groups == 0 ? "重複はありません" : $"約 {MoveExecutor.FormatBytes(memo.Bytes)} 空けられます";
        _duplicateCare.Detail = IsFindingDuplicates ? DuplicateProgressText
            : _lastDuplicates is { } found ? $"{Ago(nowUtc - found.AtUtc)}に探した" + (found.Groups > 0 ? $"・{found.Groups:N0} 組" : "")
            : "中身が同じファイルを探します";
        // 探すフォルダーを変えたら、前の結果を見るのではなく探し直す
        _duplicateCare.Percent = !IsFindingDuplicates ? null : IsDuplicateProgressIndeterminate ? -1 : DuplicateProgressPercent;
        _duplicateCare.Action = IsFindingDuplicates ? "中止" : _duplicateFolders.Count == 0 ? PickFolderAction
            : IsDuplicateResultCurrent && _duplicateRows.Count > 0 ? "見る" : "探す";

        var measuring = MeasureCleanupCommand.IsRunning;
        _cleanupCare.State = measuring ? "調べています…" : HasCleanup ? ChosenCleanup is null ? "消すものはありません" : CleanupTotalText : "まだ調べていません";
        _cleanupCare.Detail = measuring ? "数十秒かかることがあります" : CleanupNote.Length > 0 ? CleanupNote : "使っていないサムネイルなど";
        _cleanupCare.Percent = measuring ? -1 : null;
        _cleanupCare.Action = HasCleanup && ChosenCleanup is not null ? "見る" : "調べる";
        RefreshWatchCare(nowUtc);
        RefreshShrinkCare(nowUtc);
        var isServing = PhoneServer?.IsRunning() == true;
        _phoneCare.State = isServing ? "動いています" : "止まっています";
        _phoneCare.Detail = isServing ? "スマホから、この PC の作品を見られます" : "開くと、動かす・端末をつなぐ・公開するフォルダーを選ぶができます";
        _phoneCare.Action = "開く";
    }

    /// <summary>お手入れのカードに関わる値（OnPropertyChanged から呼ぶ）。</summary>
    private static bool AffectsCare(string? name) => name is nameof(BackupStateTitle) or nameof(BackupProgress) or nameof(IsFindingDuplicates) or nameof(DuplicateProgressText)
        or nameof(DuplicateTitle) or nameof(Cleanup) or nameof(CleanupNote) or nameof(CleanupTotalText) or nameof(IsCarePage)
        or nameof(DuplicateFolders) or nameof(CanChangeDuplicateFolders) or nameof(WatchProgressText) or nameof(WatchHeading) or nameof(ShrinkProgressText) or nameof(ShrinkHeading);

    /// <summary>カードを押した: その細かい画面へ。</summary>
    [RelayCommand]
    private void OpenCare(CareCard? card)
    {
        if (card is not null)
            ShowCarePage(card.Page);
    }

    private void ShowCarePage(string label) => SelectedNav = _nav.First(n => n.Label == label);

    /// <summary>カードのボタン: その場で始める（決めることが残っているもの・もう結果があるものは、細かい画面へ）。</summary>
    [RelayCommand]
    private async Task RunCareAsync(CareCard? card)
    {
        if (card == _backupCare)
        {
            if (BackupProgress is not null)
                CancelBackupCommand.Execute(null);
            else if (Mirrors.Count == 0)
                await AddMirrorCommand.ExecuteAsync(null);
            else if (Mirrors.Select(m => m.Pair).Where(p => !_mirrorOffPairs.Contains(p.Id)).ToList() is { Count: > 0 } pairs)
                await RunMirrorsAsync(pairs, skipAway: true);
            else
                StatusText = "バックアップするフォルダーにチェックを入れてください";
        }
        else if (card == _duplicateCare)
        {
            if (IsFindingDuplicates)
                CancelDuplicatesCommand.Execute(null);
            else if (_duplicateFolders.Count == 0)
                await AddDuplicateFolderCommand.ExecuteAsync(null);
            else if (IsDuplicateResultCurrent && _duplicateRows.Count > 0)
                ShowCarePage(DuplicatesHubLabel);
            else
                await FindDuplicatesCommand.ExecuteAsync(null);
        }
        else if (card == _cleanupCare)
        {
            if (HasCleanup && ChosenCleanup is not null)
                ShowCarePage(CleanupLabel);
            else if (!MeasureCleanupCommand.IsRunning)
            {
                var measuring = MeasureCleanupCommand.ExecuteAsync(null);
                RefreshCare();
                await measuring;
            }
        }
        else if (card == _watchCare)
        {
            if (!IsWatching && WatchProblemCount > 0)
                ShowCarePage(WatchLabel);
            else
                await ToggleWatchCommand.ExecuteAsync(null);
        }
        else if (card == _shrinkCare)
        {
            if (!IsShrinkBusy)
                ShowCarePage(ShrinkLabel);
            if (IsShrinkBusy || card.Action != "見る")
                await ToggleShrinkCommand.ExecuteAsync(null);
        }
        else if (card == _phoneCare)
        {
            ShowCarePage(RemoteLabel);
        }
        RefreshCare();
    }

    /// <summary>いちばん上の知らせ（途中で止まった操作・中身が合わないファイル）を押した: バックアップの画面のその節へ。</summary>
    [RelayCommand]
    private void OpenBackupSection(string? section)
    {
        ShowCarePage(BackupLabel);
        SelectBackupSection(section);
    }

    /// <summary>重複を探し終わった・ごみ箱へ移したあと: お手入れに出す数を覚える。</summary>
    private void RememberDuplicates()
    {
        if (_duplicateScan is not { Cancelled: false })
            return;
        var at = IsFindingDuplicates || _lastDuplicates is null ? DateTime.UtcNow : _lastDuplicates.AtUtc;
        _lastDuplicates = new DuplicateMemo(at, _duplicateRows.Count, _duplicateRows.Sum(g => g.Set.Size * Math.Max(0, g.Files.Count - 1)));
        SaveSettings();
        RefreshCare();
    }

    /// <summary>画面の書き出し用の見本（数は架空）。</summary>
    internal void SeedCare()
    {
        _lastDuplicates = new DuplicateMemo(DateTime.UtcNow.AddDays(-25), 128, 3_400_000_000);
        _duplicateFolders.AddRange([@"E:\架空の棚\画像", @"E:\架空の棚\動画", @"F:\架空の控え"]);
        _duplicateOffFolders.Add(@"F:\架空の控え");
        SeedWatch();
        SeedShrink();
        RefreshCare();
    }
}
