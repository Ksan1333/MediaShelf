using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Organizing;

namespace MediaShelf.App.Services;

/// <summary>巻をまとめた結果（まとめた zip の数・入れた巻の数・まとめられなかったシリーズの理由）。</summary>
public sealed record VolumeMergeSummary(int Bundles, int Volumes, IReadOnlyList<string> Errors);

/// <summary>
/// まとめている途中の様子（2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくい」）。
/// Index / Count は何シリーズ目か、Series はシリーズ（まんが）の名前、Step は段階（書き込み・確認・ごみ箱へ）、Entry は扱っている巻、
/// Done / Total はこのシリーズの仕事のバイト数、OverallDone / OverallTotal はすべてのシリーズの仕事のバイト数（どれも書く分と読み直す分）。
/// Finished はそのシリーズを終えた知らせ（Error があればまとめられなかった）。
/// </summary>
public sealed record VolumeMergeProgress(int Index, int Count, string Series, string Step, string Entry, long Done, long Total,
    long OverallDone, long OverallTotal, bool Finished = false, string? Error = null);

// 同じシリーズの巻の書庫を 1 つの zip にまとめる（ADR 0015。2026-12-01 ユーザー希望「走査するたびに1つのファイルにまとめることは可能か？
// rarではなくzipにするのは？同名のがあれば(1)とかつけて」「MediaShelf内のサイドバーから巻の削除や名前変更もできるようにしたい」）。
// フォルダーの設定「巻を 1 つの zip にまとめる」を付けたフォルダーだけ、走査の前にまとめる（元の書庫はごみ箱へ。ごみ箱に入らなければまとめない）。
public sealed partial class LibraryService
{
    /// <summary>
    /// 走査の前にまとめるシリーズ。まとめるフォルダーは、フォルダーの設定「巻をまとめる」を付けたフォルダー（そのフォルダーだけ）と、
    /// 「巻をまとめる」を選んだ本のメディア（2026-12-01 ユーザー希望「メディアがドキュメントの場合に、設定で巻をまとめるか否か選べると👍」）の
    /// 対象フォルダーとその中のすべてのフォルダー（除外するフォルダー・@tmp・隠しフォルダーは除く）。走査する範囲の外・保管のフォルダーではまとめない。
    /// 書庫を入れている途中のフォルダー（<see cref="VolumeBundles.IsReceiving"/>）はまとめず、receiving に足す。
    /// folders はフォルダーだけの走査のときの範囲（null はルート全体）。ディスクを見るので画面のスレッドでは呼ばない。
    /// </summary>
    public IReadOnlyList<VolumeBundlePlan> PlanVolumeMerges(RootStatus root, IReadOnlyCollection<string>? folders, ICollection<string>? receiving = null)
    {
        if (root.State != RootState.Online || root.CurrentPath is not { } rootPath || recycleBin is null)
            return [];
        lock (_bundleGate) // 巻を消している間は、ごみ箱へ移すために取り出した巻がフォルダーにある（まとめる相手に数えない）
            return PlanVolumeMerges(root, rootPath, folders, receiving);
    }

    private List<VolumeBundlePlan> PlanVolumeMerges(RootStatus root, string rootPath, IReadOnlyCollection<string>? folders, ICollection<string>? receiving)
    {
        var rootId = root.Root.Id;
        var allSettings = store.GetFolderSettings();
        var candidates = new List<string>(allSettings.Where(s => s.RootId == rootId && s.MergeVolumes == true)
            .Select(s => s.RelativePath.Replace('/', '\\').Trim('\\')));
        foreach (var media in store.GetMediaDefinitions().Where(m => m.MergeVolumes && !m.Hidden && m.OpenAs == MediaKind.Manga))
        {
            var excluded = NormalizeFolders(media.ExcludedFolders.Where(f => f.RootId == rootId).Select(f => f.RelativePath));
            foreach (var start in NormalizeFolders(media.Folders.Where(f => f.RootId == rootId).Select(f => f.RelativePath)))
            {
                foreach (var relative in FolderAndBelow(rootPath, start))
                {
                    if (!excluded.Any(e => IsInScopeFolder(relative, e)))
                        candidates.Add(relative);
                }
            }
        }
        if (candidates.Count == 0)
            return [];
        var policies = new FolderPolicyResolver(allSettings);
        var scope = ScanScope(root);
        var parts = folders is null ? null : NormalizeFolders(folders);
        var plans = new List<VolumeBundlePlan>();
        foreach (var relative in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (parts is not null && !parts.Any(p => IsInScopeFolder(relative, p)))
                continue;
            if (scope is not null && !scope.Contains(relative))
                continue;
            if (policies.Resolve(rootId, relative).Handling == FolderHandling.Keep)
                continue;
            var folder = relative.Length == 0 ? rootPath : Path.Combine(rootPath, relative);
            if (!Directory.Exists(folder))
                continue;
            try
            {
                if (VolumeBundles.Plan(folder) is not { Count: > 0 } found)
                    continue;
                if (VolumeBundles.IsReceiving(folder, VolumeBundles.ArrivalWait))
                    receiving?.Add(folder);
                else
                    plans.AddRange(found);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めないフォルダーはまとめない（走査は続ける）
            }
        }
        return plans;
    }

    /// <summary>ルートからの相対パスの start と、その中のすべてのフォルダー（@tmp の中・隠しフォルダー・読めないフォルダーは除く）。</summary>
    private static IEnumerable<string> FolderAndBelow(string rootPath, string start)
    {
        var full = start.Length == 0 ? rootPath : Path.Combine(rootPath, start);
        if (!Directory.Exists(full) || IsTempPath(start))
            yield break;
        yield return start;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        foreach (var directory in Directory.EnumerateDirectories(full, "*", options))
        {
            var relative = Path.GetRelativePath(rootPath, directory);
            if (!IsTempPath(relative))
                yield return relative;
        }
    }

    private static bool IsTempPath(string relative) =>
        relative.Split('\\', '/').Any(part => part.Equals(FolderPolicyResolver.TempFolderName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// まとめる（1 シリーズずつ。plans はルートとシリーズの組で、ルートをまたいでよい。まとめた元の書庫の作品はライブラリから除く。
    /// まとめた zip は、このあとの走査で作品になる）。progress には何シリーズ目か・段階・巻・バイト数を渡す。
    /// </summary>
    public VolumeMergeSummary MergeVolumes(IReadOnlyList<(RootStatus Root, VolumeBundlePlan Plan)> plans, IProgress<VolumeMergeProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (recycleBin is null)
            return new VolumeMergeSummary(0, 0, []);
        var sizes = plans.Select(p => p.Plan.Members.Sum(m => File.Exists(m) ? new FileInfo(m).Length * 2 : 0)).ToList();
        var overallTotal = sizes.Sum();
        long finishedWork = 0;
        int bundles = 0, volumes = 0;
        var errors = new List<string>();
        for (var k = 0; k < plans.Count; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (root, plan) = plans[k];
            var index = k;
            var before = finishedWork;
            VolumeBundleResult result;
            using (OwnChanges.Begin())
            lock (_bundleGate)
            {
                try
                {
                    progress?.Report(new VolumeMergeProgress(index, plans.Count, plan.Key, "準備", "", 0, sizes[k], before, overallTotal));
                    result = VolumeBundles.Execute(plan, recycleBin,
                        new SyncProgress<VolumeBundleProgress>(p => progress?.Report(new VolumeMergeProgress(index, plans.Count, plan.Key, p.Step, p.Entry,
                            p.Done, p.Total, before + Math.Min(p.Done, sizes[index]), overallTotal))),
                        cancellationToken);
                }
                finally
                {
                    Interlocked.Increment(ref _fileChanges);
                }
            }
            finishedWork += sizes[k];
            string? failed = null;
            if (result.Error is { } error)
                failed = error;
            else
            {
                bundles++;
                volumes += result.AddedEntries;
                if (result.RecycleError is { } recycleError)
                    failed = $"まとめましたが、元の書庫をごみ箱へ移せませんでした（{recycleError}）";
                else if (root.CurrentPath is { } rootPath)
                {
                    try
                    {
                        var gone = plan.ToRecycle.Select(p => Path.GetRelativePath(rootPath, p));
                        foreach (var id in store.FindWorkIds(root.Root.Id, gone))
                            RetryWhileBusy(() => store.RemoveWork(id));
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException)
                    {
                        // 走査で「見つからない」になる
                    }
                }
            }
            if (failed is not null)
                errors.Add($"「{plan.Key}」: {failed}");
            progress?.Report(new VolumeMergeProgress(index, plans.Count, plan.Key, failed is null ? "完了" : "まとめられない",
                Path.GetFileName(plan.Target), sizes[k], sizes[k], finishedWork, overallTotal, Finished: true, Error: failed));
        }
        return new VolumeMergeSummary(bundles, volumes, errors);
    }

    /// <summary>まとめた書庫（作品）の中の巻の名前を変える。失敗したら理由。</summary>
    public string? RenameBookVolume(WorkSummary work, IReadOnlyList<RootStatus> roots, string entryName, string newName) =>
        BundlePathOf(work, roots, out var path) is { } error ? error
            : RewritingBundle(path, () => VolumeBundles.RenameEntry(path, entryName, newName));

    /// <summary>まとめた書庫（作品）の中の巻を消す（取り出してごみ箱へ）。失敗したら理由。</summary>
    public string? DeleteBookVolumes(WorkSummary work, IReadOnlyList<RootStatus> roots, IReadOnlyCollection<string> entryNames) =>
        recycleBin is null ? "ごみ箱が使えません"
            : BundlePathOf(work, roots, out var path) is { } error ? error
            : RewritingBundle(path, () => VolumeBundles.DeleteEntries(path, entryNames, recycleBin));

    /// <summary>巻を変えるために書き直している zip（開く側が待つ。この集まりを lock して見る）。</summary>
    private readonly HashSet<string> _rewritingBundles = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>まとめた zip を書き直す処理（巻をまとめる・巻の名前の変更・巻の削除）を重ねない。待つ順は、これ → _fileChangeGate。</summary>
    private readonly Lock _bundleGate = new();

    private string? RewritingBundle(string path, Func<string?> change)
    {
        lock (_rewritingBundles)
            _rewritingBundles.Add(path);
        try
        {
            lock (_bundleGate)
                return ChangingFiles(change);
        }
        finally
        {
            lock (_rewritingBundles)
            {
                _rewritingBundles.Remove(path);
                Monitor.PulseAll(_rewritingBundles);
            }
        }
    }

    /// <summary>
    /// 巻を変えるために zip を書き直している間は、済むまで待つ。途中で開くと、消した巻のある古い zip を読み、そのうえ開いた分が入れ替えを妨げる
    /// （2026-12-19 ユーザー指摘「zipの再編後に同じ漫画を開いたら、削除したはずの巻がのこっていた」）。画面のスレッドでは呼ばない。
    /// </summary>
    private void WaitForRewriting(string path)
    {
        lock (_rewritingBundles)
        {
            while (_rewritingBundles.Contains(path))
                Monitor.Wait(_rewritingBundles);
        }
    }

    /// <summary>巻を変えられる zip の場所（変えられなければ理由）。</summary>
    private string? BundlePathOf(WorkSummary work, IReadOnlyList<RootStatus> roots, out string path)
    {
        path = "";
        if (KeptReason(work) is { } kept)
            return kept;
        if (work.Unit != WorkUnit.File || RootPathOf(work, roots) is not { } rootPath)
            return "ドライブが接続されていません";
        path = Path.Combine(rootPath, work.SourcePath);
        if (!string.Equals(Path.GetExtension(path), ".zip", StringComparison.OrdinalIgnoreCase))
            return "巻の名前の変更・削除は、まとめた zip の巻だけできます（rar・7z は書き換えられません）";
        return File.Exists(path) ? null : "ファイルが見つかりません";
    }

    /// <summary>呼んだスレッドですぐ知らせる進み具合（Progress は画面のスレッドへ送るので、裏の処理の中で使う）。</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
