using System.Diagnostics;
using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>重複の組の 1 ファイル。IsKept は保管フォルダーの中（ごみ箱へ移さない）。</summary>
public sealed record DuplicateFile(string AssetId, string RootId, string RootName, string RelativePath, string FullPath, long Size,
    string ModifiedAt, bool IsKept, AgeRating AgeRating = AgeRating.Unrated);

/// <summary>中身がまったく同じファイルの組。</summary>
public sealed record DuplicateSet(string Hash, long Size, IReadOnlyList<DuplicateFile> Files);

/// <summary>探した結果。OfflineRoots はつながっていなくて探さなかった登録の数。</summary>
public sealed record DuplicateScan(IReadOnlyList<DuplicateSet> Sets, int Candidates, IReadOnlyList<string> Unreadable, bool Cancelled, int OfflineRoots);

/// <summary>ごみ箱へ移す 1 ファイルと、同じ中身で残すファイル（移す前にどれか 1 つと読み比べる）。</summary>
public sealed record DuplicateRemoval(DuplicateFile File, IReadOnlyList<DuplicateFile> Keep);

public sealed record DuplicateRecycleFailure(DuplicateFile File, string Reason);

public sealed record DuplicateRecycleResult(IReadOnlyList<DuplicateFile> Recycled, IReadOnlyList<DuplicateRecycleFailure> Failed,
    IReadOnlyList<string> RemovedWorkIds, bool Cancelled, string? DatabaseError);

/// <summary>重複ファイル（v1.12.0。2026-11-10 ユーザー希望「重複ファイルがないか探して一覧に出す」「その UI 上で削除することができるようにしたい」）。</summary>
public sealed partial class LibraryService
{
    /// <summary>読んだ結果を DB へ書く間隔（止めても続きから探せるように）。</summary>
    private static readonly TimeSpan HashSaveInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// つながっている登録のファイルから、中身がまったく同じものを探す（ファイルは変えない。UI スレッドの外で呼ぶ）。
    /// 大きさが同じものだけを読み、読んだ結果は覚えて次から読み直さない。
    /// </summary>
    public DuplicateScan FindDuplicates(IProgress<DuplicateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var roots = GetRoots();
        var online = roots.Where(r => r.State == RootState.Online && r.CurrentPath is not null)
            .ToDictionary(r => r.Root.Id, r => (Path: r.CurrentPath!, Name: r.Root.DisplayName));
        progress?.Report(new DuplicateProgress("大きさで絞る", 0, 0, 0, 0, ""));
        var assets = store.GetDuplicateCandidates().Where(a => online.ContainsKey(a.RootId)).ToList();
        var byId = assets.ToDictionary(a => a.Id);
        var candidates = assets.Select(a => new DuplicateCandidate(a.Id, Path.Combine(online[a.RootId].Path, a.RelativePath), a.Size, a.ModifiedAt)).ToList();
        var known = store.GetContentHashes().ToDictionary(p => p.Key, p => new ContentHash(p.Key, p.Value.Size, p.Value.ModifiedAt, p.Value.Quick, p.Value.Full));

        var pending = new List<StoredContentHash>();
        var clock = Stopwatch.StartNew();
        void Flush()
        {
            if (pending.Count == 0)
                return;
            RetryWhileBusy(() => store.SaveContentHashes(pending));
            pending.Clear();
            clock.Restart();
        }

        DuplicateSearchResult result;
        try
        {
            result = DuplicateFinder.Find(candidates, known, hash =>
            {
                pending.Add(new StoredContentHash(hash.Key, hash.Size, hash.Stamp, hash.Quick, hash.Full));
                if (clock.Elapsed >= HashSaveInterval)
                    Flush();
            }, progress, cancellationToken);
        }
        finally
        {
            Flush();
        }

        var policies = GetFolderPolicies();
        var sets = result.Groups.Select(g => new DuplicateSet(g.Hash, g.Size, g.Files.Select(f =>
        {
            var asset = byId[f.Key];
            var policy = policies.Resolve(asset.RootId, asset.RelativePath);
            return new DuplicateFile(asset.Id, asset.RootId, online[asset.RootId].Name, asset.RelativePath, f.FullPath, asset.Size, asset.ModifiedAt,
                policy.Handling == FolderHandling.Keep, policy.AgeRating);
        }).ToList())).ToList();
        var offline = roots.Count(r => r.State != RootState.Online);
        return new DuplicateScan(sets, result.Candidates, result.Unreadable, result.Cancelled, offline);
    }

    /// <summary>
    /// 重複ファイルをごみ箱へ移し、DB から除く。1 件ずつ、移す直前に残すファイルのどれかと中身を読み比べ、同じと確かめられたものだけを移す
    /// （残すファイルがない・違う・読めないときは移さない）。保管フォルダーのファイルは移さない。完全削除はしない。
    /// </summary>
    public DuplicateRecycleResult RecycleDuplicates(IReadOnlyList<DuplicateRemoval> removals, IProgress<(int Done, int Total, string Current)>? progress = null,
        CancellationToken cancellationToken = default) => ChangingFiles(() => RecycleDuplicatesCore(removals, progress, cancellationToken));

    private DuplicateRecycleResult RecycleDuplicatesCore(IReadOnlyList<DuplicateRemoval> removals, IProgress<(int Done, int Total, string Current)>? progress,
        CancellationToken cancellationToken)
    {
        var recycled = new List<DuplicateFile>();
        var failed = new List<DuplicateRecycleFailure>();
        // 同じ回に移すものは、残す側として数えない（組の全部を移さないため）
        var removing = removals.Select(r => r.File.AssetId).ToHashSet();
        var policies = GetFolderPolicies();
        var cancelled = false;
        for (var i = 0; i < removals.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            var (file, keep) = (removals[i].File, removals[i].Keep);
            progress?.Report((i, removals.Count, file.FullPath));
            string? reason;
            try
            {
                reason = RecycleOneDuplicate(file, keep.Where(k => !removing.Contains(k.AssetId)).ToList(), policies, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                break;
            }
            if (reason is null)
                recycled.Add(file);
            else
                failed.Add(new DuplicateRecycleFailure(file, reason));
        }
        progress?.Report((removals.Count, removals.Count, ""));

        IReadOnlyList<string> removedWorks = [];
        string? databaseError = null;
        if (recycled.Count > 0)
        {
            try
            {
                var ids = recycled.Select(f => f.AssetId).ToList();
                RetryWhileBusy(() => removedWorks = store.RemoveAssets(ids));
            }
            catch (SqliteException ex)
            {
                databaseError = $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
            }
        }
        return new DuplicateRecycleResult(recycled, failed, removedWorks, cancelled, databaseError);
    }

    /// <summary>1 ファイルをごみ箱へ移す。移さなかったら理由を返す。</summary>
    private string? RecycleOneDuplicate(DuplicateFile file, IReadOnlyList<DuplicateFile> keep, FolderPolicyResolver policies, CancellationToken cancellationToken)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (policies.Resolve(file.RootId, file.RelativePath).Handling == FolderHandling.Keep)
            return "保管フォルダーのファイルは移しません";
        if (!File.Exists(file.FullPath))
            return "見つかりません（すでに移したか、消したようです）";
        if (keep.Count == 0)
            return "残すファイルがないので移しません";
        string? lastProblem = null;
        DuplicateFile? same = null;
        foreach (var other in keep)
        {
            if (string.Equals(Path.GetFullPath(other.FullPath), Path.GetFullPath(file.FullPath), StringComparison.OrdinalIgnoreCase))
                continue;
            if (!File.Exists(other.FullPath))
            {
                lastProblem = $"残すファイルが見つかりません: {other.FullPath}";
                continue;
            }
            var (outcome, detail) = ContentVerifier.CompareBytes(file.FullPath, other.FullPath, cancellationToken: cancellationToken);
            if (outcome == VerifyOutcome.Same)
            {
                same = other;
                break;
            }
            lastProblem = outcome switch
            {
                VerifyOutcome.Different => "残すファイルと中身が違っていました（探したあとで変わったようです）",
                VerifyOutcome.SourceUnreadable => $"読めませんでした: {detail}",
                _ => $"残すファイルを読めませんでした: {detail}",
            };
        }
        if (same is null)
            return (lastProblem ?? "残すファイルがないので移しません") + "。移していません";
        if (recycleBin.CheckAvailable(file.FullPath) is { } unavailable)
            return $"{unavailable}（移していません）";

        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(file.FullPath, "") };
        journal.Append(new JournalEntry(id, UtcNow(), "duplicate-recycle", "planned", moves));
        var error = recycleBin.MoveToRecycleBin([file.FullPath]);
        if (error is null && File.Exists(file.FullPath))
            error = "ごみ箱へ移せませんでした";
        journal.Append(new JournalEntry(id, UtcNow(), "duplicate-recycle", error is null ? "done" : "failed", moves, error));
        return error;
    }
}
