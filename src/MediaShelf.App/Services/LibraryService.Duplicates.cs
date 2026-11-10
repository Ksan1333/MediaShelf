using System.Diagnostics;
using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>
/// 重複の組の 1 ファイル。BaseName は探したフォルダーの名前、RelativePath はそこからの場所。Stamp は更新日時（UTC の Tick）。
/// IsKept はライブラリの保管フォルダーの中（ごみ箱へ移さない）。
/// </summary>
public sealed record DuplicateFile(string FullPath, string BaseName, string RelativePath, long Size, string Stamp, bool IsKept);

/// <summary>中身がまったく同じファイルの組。</summary>
public sealed record DuplicateSet(string Hash, long Size, IReadOnlyList<DuplicateFile> Files);

/// <summary>探した結果。Files は見つけたファイルの数、MissingFolders は見つからなかった（つながっていない）フォルダー。</summary>
public sealed record DuplicateScan(IReadOnlyList<DuplicateSet> Sets, int Files, IReadOnlyList<string> Unreadable, bool Cancelled,
    IReadOnlyList<string> MissingFolders);

/// <summary>ごみ箱へ移す 1 ファイルと、同じ中身で残すファイル（移す前にどれか 1 つと読み比べる）。</summary>
public sealed record DuplicateRemoval(DuplicateFile File, IReadOnlyList<DuplicateFile> Keep);

public sealed record DuplicateRecycleFailure(DuplicateFile File, string Reason);

public sealed record DuplicateRecycleResult(IReadOnlyList<DuplicateFile> Recycled, IReadOnlyList<DuplicateRecycleFailure> Failed,
    IReadOnlyList<string> RemovedWorkIds, bool Cancelled, string? DatabaseError);

/// <summary>
/// 重複ファイル（v1.12.0。2026-11-10 ユーザー希望「重複ファイルがないか探して一覧に出す」「その UI 上で削除することができるようにしたい」
/// 「任意のフォルダだけを選んで探すようにしてほしい」）。選んだフォルダーの中だけを探す（ライブラリの外でもよい）。
/// </summary>
public sealed partial class LibraryService
{
    /// <summary>読んだ結果を DB へ書く間隔（止めても続きから探せるように）。</summary>
    private static readonly TimeSpan HashSaveInterval = TimeSpan.FromSeconds(3);

    /// <summary>
    /// 選んだフォルダーの中から、中身がまったく同じファイルを探す（ファイルは変えない。UI スレッドの外で呼ぶ）。
    /// 2 つ以上なら、フォルダーをまたいだ重複も探す。中に入っているフォルダーを重ねて選んだときは外側だけを使う（同じファイルを 2 度数えない）。
    /// 大きさが同じものだけを読み、読んだ結果は覚えて次から読み直さない。
    /// </summary>
    public DuplicateScan FindDuplicates(IReadOnlyList<string> folders, IProgress<DuplicateProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var missing = new List<string>();
        var bases = new List<string>();
        foreach (var folder in folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Directory.Exists(folder))
                bases.Add(folder);
            else
                missing.Add(folder);
        }
        bases = bases.Where(b => !bases.Any(other => other != b && IsUnderFolder(b, other))).ToList();

        // ① フォルダーをたどる
        var unreadable = new List<string>();
        var found = new List<(string Base, FileInfo File)>();
        var clock = Stopwatch.StartNew();
        try
        {
            foreach (var root in bases)
            {
                var stack = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
                while (stack.TryPop(out var directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    IEnumerable<FileSystemInfo> entries;
                    try
                    {
                        entries = directory.EnumerateFileSystemInfos().ToList();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        unreadable.Add(directory.FullName);
                        continue;
                    }
                    foreach (var entry in entries)
                    {
                        if (entry.Attributes.HasFlag(FileAttributes.System) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
                            || entry.Name.EndsWith(MoveExecutor.PartialSuffix, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (entry is DirectoryInfo sub)
                            stack.Push(sub);
                        else if (entry is FileInfo file && file.Length > 0)
                            found.Add((root, file));
                    }
                    if (clock.ElapsedMilliseconds > 200)
                    {
                        progress?.Report(new DuplicateProgress("ファイルを数える", found.Count, 0, 0, 0, directory.FullName, 1));
                        clock.Restart();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            return new DuplicateScan([], found.Count, unreadable, true, missing);
        }

        var byKey = found.ToDictionary(f => f.File.FullName.ToUpperInvariant(), f => f);
        var candidates = found.Select(f => new DuplicateCandidate(f.File.FullName.ToUpperInvariant(), f.File.FullName, f.File.Length,
            f.File.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToList();
        var known = store.GetContentHashes().ToDictionary(p => p.Key, p => new ContentHash(p.Key, p.Value.Size, p.Value.ModifiedAt, p.Value.Quick, p.Value.Full));

        // ② 読み比べる（読んだ結果は数秒ごとに DB へ）
        var pending = new List<StoredContentHash>();
        clock.Restart();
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

        var libraryRoots = LibraryRootsOnline();
        var policies = GetFolderPolicies();
        var sets = result.Groups.Select(g => new DuplicateSet(g.Hash, g.Size, g.Files.Select(f =>
        {
            var (root, file) = byKey[f.Key];
            var kept = LibraryPlace(libraryRoots, file.FullName) is { } place
                && policies.Resolve(place.RootId, place.RelativePath).Handling == FolderHandling.Keep;
            return new DuplicateFile(file.FullName, Path.GetFileName(root) is { Length: > 0 } name ? name : root, Path.GetRelativePath(root, file.FullName),
                file.Length, f.Stamp, kept);
        }).ToList())).ToList();
        unreadable.AddRange(result.Unreadable);
        return new DuplicateScan(sets, found.Count, unreadable, result.Cancelled, missing);
    }

    private static bool IsUnderFolder(string path, string folder) =>
        path.StartsWith(folder.EndsWith('\\') ? folder : folder + "\\", StringComparison.OrdinalIgnoreCase);

    private List<(string RootId, string Path)> LibraryRootsOnline() =>
        GetRoots().Where(r => r.State == RootState.Online && r.CurrentPath is not null)
            .Select(r => (r.Root.Id, Path.TrimEndingDirectorySeparator(r.CurrentPath!))).ToList();

    /// <summary>ライブラリに登録したフォルダーの中なら、その登録と相対パス。</summary>
    private static (string RootId, string RelativePath)? LibraryPlace(List<(string RootId, string Path)> roots, string fullPath)
    {
        foreach (var (id, path) in roots)
        {
            if (IsUnderFolder(fullPath, path))
                return (id, Path.GetRelativePath(path, fullPath));
        }
        return null;
    }

    /// <summary>
    /// 重複ファイルをごみ箱へ移す。1 件ずつ、移す直前に残すファイルのどれかと中身を読み比べ、同じと確かめられたものだけを移す
    /// （残すファイルがない・違う・読めないときは移さない）。保管フォルダーのファイルは移さない。完全削除はしない。
    /// ライブラリのファイルなら、ライブラリからも除く。
    /// </summary>
    public DuplicateRecycleResult RecycleDuplicates(IReadOnlyList<DuplicateRemoval> removals, IProgress<(int Done, int Total, string Current)>? progress = null,
        CancellationToken cancellationToken = default) => ChangingFiles(() => RecycleDuplicatesCore(removals, progress, cancellationToken));

    private DuplicateRecycleResult RecycleDuplicatesCore(IReadOnlyList<DuplicateRemoval> removals, IProgress<(int Done, int Total, string Current)>? progress,
        CancellationToken cancellationToken)
    {
        var recycled = new List<DuplicateFile>();
        var failed = new List<DuplicateRecycleFailure>();
        // 同じ回に移すものは、残す側として数えない（組の全部を移さないため）
        var removing = removals.Select(r => r.File.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var libraryRoots = LibraryRootsOnline();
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
                var kept = LibraryPlace(libraryRoots, file.FullPath) is { } place && policies.Resolve(place.RootId, place.RelativePath).Handling == FolderHandling.Keep;
                reason = kept ? "保管フォルダーのファイルは移しません"
                    : RecycleOneDuplicate(file, keep.Where(k => !removing.Contains(k.FullPath)).ToList(), cancellationToken);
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
                RetryWhileBusy(() => store.ForgetContentHashes(recycled.Select(f => f.FullPath.ToUpperInvariant()).ToList()));
                var assets = recycled
                    .Select(f => LibraryPlace(libraryRoots, f.FullPath) is { } place ? store.FindAssetId(place.RootId, place.RelativePath) : null)
                    .OfType<string>().ToList();
                if (assets.Count > 0)
                    RetryWhileBusy(() => removedWorks = store.RemoveAssets(assets));
            }
            catch (SqliteException ex)
            {
                databaseError = $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
            }
        }
        return new DuplicateRecycleResult(recycled, failed, removedWorks, cancelled, databaseError);
    }

    /// <summary>1 ファイルをごみ箱へ移す。移さなかったら理由を返す。</summary>
    private string? RecycleOneDuplicate(DuplicateFile file, IReadOnlyList<DuplicateFile> keep, CancellationToken cancellationToken)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (!File.Exists(file.FullPath))
            return "見つかりません（すでに移したか、消したようです）";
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
