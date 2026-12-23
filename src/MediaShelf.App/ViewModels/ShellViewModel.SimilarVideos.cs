using System.IO;
using System.Text.Json;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.App.Services;
using MediaShelf.Core.Features;
using MediaShelf.Core.Jobs;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 重複の画面の「似ている動画」（docs/design/features/video-duplicates.md）。動画を調べるのは長くかかるので、重複と似ている画像の結果を出したあとに、
/// 別の裏の作業で調べる。調べている間も、ほかの組は選べる。
/// </summary>
public partial class ShellViewModel
{
    public const string SimilarVideoKind = "似ている動画";

    /// <summary>左のツリーで選んだ動画の組の鍵の頭（うしろは組の鍵）。</summary>
    public const string SimilarVideoPrefix = "simvideo:";

    /// <summary>左のツリーに並べる動画の組の数の上限。</summary>
    private const int MaxVideoNodes = 200;

    private readonly List<DuplicateGroupRow> _similarVideoRows = [];
    private BackgroundJob? _similarVideoJob;
    private string? _similarVideoKey;

    /// <summary>似ている動画も探すか（設定に覚える）。機能を切っているときは探さない。</summary>
    [ObservableProperty]
    public partial bool FindSimilarVideos { get; set; } = true;

    partial void OnFindSimilarVideosChanged(bool value) => SaveSettings();

    public bool HasSimilarVideos => IsFeatureOn(Feature.SimilarVideos);

    private bool SearchesVideos => HasSimilarVideos && FindSimilarVideos;

    public bool IsSimilarVideoKindShown => DuplicateKind == SimilarVideoKind;

    /// <summary>動画を調べている（重複の結果はもう出ている）。</summary>
    public bool IsFindingSimilarVideos => _similarVideoJob is not null;

    /// <summary>動画を調べ終わるまで（テスト用）。</summary>
    internal Task SimilarVideosFound { get; private set; } = Task.CompletedTask;

    private async Task RunSimilarVideosAsync(DuplicateSearch search, DuplicateScan scan)
    {
        var activity = BeginActivity("似ている動画を探しています…", CancelSimilarVideosCommand);
        JobTurns? running = null;
        DuplicateScan? found = null;
        string? problem = null;
        BackgroundJob? job = null;
        try
        {
            var progress = new ThrottledProgress<DuplicateProgress>(p =>
            {
                activity.Text = $"似ている動画を探しています（{p.Phase}）";
                activity.Show(p.TotalFiles == 0 ? null : Percent(p), null, p.TotalFiles > 1);
                activity.Detail = $"{p.DoneFiles:N0} / {p.TotalFiles:N0} 本";
                running?.Report(activity.Percent, p.Phase, null, p.TotalFiles > 1);
            });
            // 途中で閉じたら、次は重複を探す所から続ける（どちらも、調べた分は覚えている）
            job = _similarVideoJob = Jobs.Queue.AddOnce("似ている動画を探す", JobPriority.Started, turns =>
            {
                running = turns;
                try
                {
                    found = _library.FindSimilarVideos(scan, progress, turns.Cancel, new JobReads(turns));
                }
                catch (Exception ex)
                {
                    problem = ex is OperationCanceledException ? null : ex.Message;
                    throw new JobFailedException(ex.Message);
                }
                return Task.CompletedTask;
            }, DuplicateJobs, JsonSerializer.Serialize(search));
            activity.Job = job;
            RaiseDuplicateState();
            await job.Completion;
        }
        finally
        {
            EndActivity(activity);
            if (_similarVideoJob == job)
                _similarVideoJob = null;
            RaiseDuplicateState();
        }
        if (_duplicateScan is null || !ReferenceEquals(_duplicateScan.FindVideos, scan.FindVideos))
            return; // 調べている間に、フォルダーを変えた・探し直した
        ApplySimilarVideos(found ?? scan with { Cancelled = true });
        StatusText = problem is not null ? $"動画を調べられませんでした: {problem}"
            : found is { Cancelled: false }
            ? $"{SimilarVideoKind}を調べ終わりました（{_similarVideoRows.Count:N0} 組）"
            : "似ている動画を探すのを中止しました（次は続きから探します）";
    }

    [RelayCommand]
    private void CancelSimilarVideos()
    {
        if (_similarVideoJob is { } job)
            Jobs.Queue.Stop(job);
    }

    /// <summary>動画を調べた結果を足す（重複・似ている画像の組と、その選びは変えない）。</summary>
    private void ApplySimilarVideos(DuplicateScan found)
    {
        _duplicateScan = _duplicateScan! with
        {
            SimilarVideoSets = found.SimilarVideoSets,
            SearchedSimilarVideos = found.SearchedSimilarVideos,
            SimilarVideos = found.SimilarVideos,
            SimilarVideoUnreadable = found.SimilarVideoUnreadable,
            SimilarVideoProblem = found.Cancelled ? "動画は途中までしか調べていません（次は続きから探します）" : found.SimilarVideoProblem,
        };
        _similarVideoRows.Clear();
        _duplicateIgnoredRows.RemoveAll(g => g.IsSimilarVideo);
        foreach (var set in found.SimilarVideoSets)
        {
            if (IsLockedDuplicate(set.Files))
                continue;
            var group = new DuplicateGroupRow(set);
            foreach (var file in set.Files)
            {
                var row = new DuplicateFileRow(file, group, CanCheckDuplicate, OnDuplicateRowToggled, RequestDuplicateThumbnail, DuplicateFolderText(DuplicateFileRow.FolderTextOf(file)))
                {
                    RequestStrip = LoadStrip,
                };
                row.SetKeepSide(IsInDuplicateKeepFolder(file.FullPath));
                group.Files.Add(row);
            }
            if (IsIgnoredDuplicate(group.Set))
            {
                group.SetIgnored(true);
                _duplicateIgnoredRows.Add(group);
            }
            else
                _similarVideoRows.Add(group);
        }
        if (_similarVideoKey is { } key && !_similarVideoRows.Any(g => g.Set.Hash == key))
            _similarVideoKey = null;
        ShowDuplicates();
    }

    private void ClearSimilarVideos()
    {
        _similarVideoRows.Clear();
        _similarVideoKey = null;
        CancelSimilarVideos(); // 前の範囲の分はやめる（調べた分は覚えている）
    }

    /// <summary>左のツリーで動画の組を選んだ: その組だけを出す。</summary>
    private void SetSimilarVideo(string key)
    {
        if (DuplicateDecisionFilter == DuplicateIgnoredFilter)
            DuplicateDecisionFilter = "すべて";
        (_duplicatePairKey, _duplicateDirKey, _duplicatePage) = (null, null, 0);
        DuplicateKind = SimilarVideoKind;
        _similarVideoKey = key[SimilarVideoPrefix.Length..];
        ShowDuplicates();
    }

    private IEnumerable<DuplicateGroupRow> SimilarVideoKindRows() =>
        _similarVideoKey is { } key ? _similarVideoRows.Where(g => g.Set.Hash == key) : _similarVideoRows;

    private SideTreeNode? BuildSimilarVideoNode()
    {
        if (!HasDuplicateResult || (_similarVideoRows.Count == 0 && !IsFindingSimilarVideos))
            return null;
        var node = new SideTreeNode(SideNodeKind.Group, SimilarVideoKind, SimilarVideoKind, IsFindingSimilarVideos ? null : _similarVideoRows.Count,
            toolTip: "画質・形式・長さが違うだけの、同じ内容の動画の組。1 組ずつ見て選んでください")
        { Glyph = "\uE714", SideText = IsFindingSimilarVideos ? "…" : null };
        foreach (var group in _similarVideoRows.Take(MaxVideoNodes))
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, group.TitleText, SimilarVideoPrefix + group.Set.Hash, toolTip: group.TitleText)
            {
                Glyph = "\uE714",
                SubHeader = group.VideoSummaryText,
            });
        if (_similarVideoRows.Count > MaxVideoNodes)
            node.Children.Add(new SideTreeNode(SideNodeKind.Group, $"ほか {_similarVideoRows.Count - MaxVideoNodes:N0} 組", SimilarVideoKind) { Glyph = "" });
        return node;
    }

    private IEnumerable<string> SimilarVideoDetails(DuplicateScan scan)
    {
        if (IsFindingSimilarVideos)
            yield return "動画は裏で調べています。終わると左に「似ている動画」が出ます。この間も、ほかの組を選べます";
        else if (scan.SimilarVideoProblem is { } problem)
            yield return problem;
        else if (scan.SearchedSimilarVideos)
            yield return $"動画 {scan.SimilarVideos:N0} 本を比べ、{SimilarVideoKind}は {(_similarVideoRows.Count > 0 ? $"{_similarVideoRows.Count:N0} 組ありました（左の「{SimilarVideoKind}」）" : "ありませんでした")}";
        if (scan.SimilarVideoUnreadable > 0)
            yield return $"読めなかった動画 {scan.SimilarVideoUnreadable:N0} 本は比べていません";
    }

    /// <summary>2 本を並べて見る（左は残す提案）。</summary>
    [RelayCommand]
    private void CompareVideos(DuplicateGroupRow? group)
    {
        if (group is not { IsSimilarVideo: true, Files.Count: > 1 } || _players is null)
            return;
        _dialogs.CompareVideos(new VideoCompareViewModel(_players, group.TitleText, [.. group.Files.OrderBy(f => f.IsSuggested ? 0 : 1)]));
    }

    // ---- カードの 5 コマの帯 ----

    /// <summary>帯に出すコマ（カードのスクラブと同じ置き場所・同じ位置の 10 枚のうちの 5 枚）。</summary>
    private static readonly int[] StripFrames = [1, 3, 5, 7, 9];

    private void LoadStrip(DuplicateFileRow row) => _ = LoadStripAsync(row);

    internal async Task LoadStripAsync(DuplicateFileRow row)
    {
        var folder = await FramesOfAsync(row.File.FullPath, CancellationToken.None, StripFrames);
        if (folder is not null)
            row.SetStrip(await Task.Run(() => (IReadOnlyList<ImageSource?>)[.. StripFrames.Select(i => LoadFrame(Path.Combine(folder, i + ".jpg")))]));
    }
}
