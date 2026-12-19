using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.App.Services;

/// <summary>巻をまとめた結果（まとめたシリーズの数・入れた巻の数・まとめられなかったシリーズの理由）。</summary>
public sealed record VolumeMergeSummary(int Bundles, int Volumes, IReadOnlyList<string> Errors);

/// <summary>
/// まとめている途中の様子（2026-12-01 ユーザー指摘「走査中としかでてなくていまどのまんがをどこまで進めたのかがわかりにくい」）。
/// Index / Count は何シリーズ目か、Series はシリーズ（まんが）の名前、Step は段階（書き込み・確認・ごみ箱へ）、Entry は扱っている巻、
/// Done / Total はこのシリーズの仕事のバイト数、OverallDone / OverallTotal はすべてのシリーズの仕事のバイト数（どれも書く分と読み直す分）。
/// Finished はそのシリーズを終えた知らせ（Error があればまとめられなかった）。
/// </summary>
public sealed record VolumeMergeProgress(int Index, int Count, string Series, string Step, string Entry, long Done, long Total,
    long OverallDone, long OverallTotal, bool Finished = false, string? Error = null);

// 同じシリーズの巻の書庫を、作品のフォルダーに 1 巻 1 zip でまとめる（ADR 0024。前は 1 つの zip にまとめていた: ADR 0015。2026-12-01 ユーザー希望「走査するたびに1つのファイルにまとめることは可能か？
// rarではなくzipにするのは？同名のがあれば(1)とかつけて」「MediaShelf内のサイドバーから巻の削除や名前変更もできるようにしたい」）。
// フォルダーの設定「巻をまとめる」を付けたフォルダーだけ、走査の前にまとめる（元の書庫はごみ箱へ。ごみ箱に入らなければまとめない）。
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
        var plans = new List<VolumeBundlePlan>();
        foreach (var folder in MergeFolders(root, rootPath, folders))
        {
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

    /// <summary>前の形の zip ではないと分かったもの（場所・大きさ・更新日時。毎回中を見ない）。</summary>
    private readonly HashSet<(string, long, DateTime)> _notBundles = [];

    /// <summary>
    /// 前の形（1 つの zip）でまとめた漫画を 1 つ探し、作品のフォルダーにほどく計画にする（手の空いたときに 1 シリーズずつ。ADR 0024）。
    /// 見るのは「巻をまとめる」フォルダーだけ。skip（フルパス）は飛ばす。なければ null。ディスクを見るので画面のスレッドでは呼ばない。
    /// </summary>
    public (RootStatus Root, VolumeBundlePlan Plan)? NextUnbundle(IReadOnlyList<RootStatus> roots, IReadOnlySet<string> skip, CancellationToken cancellationToken)
    {
        if (recycleBin is null)
            return null;
        foreach (var root in roots.Where(r => r.State == RootState.Online))
        {
            if (root.CurrentPath is not { } rootPath)
                continue;
            foreach (var folder in MergeFolders(root, rootPath, null))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    if (VolumeBundles.IsVolumeFolder(folder))
                        continue;
                    foreach (var zip in new DirectoryInfo(folder).EnumerateFiles("*.zip"))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (skip.Contains(zip.FullName) || VolumeBundles.SeriesKey(Path.GetFileNameWithoutExtension(zip.Name)) is not null
                            || _notBundles.Contains((zip.FullName, zip.Length, zip.LastWriteTimeUtc)))
                            continue;
                        if (VolumeBundles.PlanUnbundle(zip.FullName) is { } plan)
                            return (root, plan);
                        _notBundles.Add((zip.FullName, zip.Length, zip.LastWriteTimeUtc));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 読めないフォルダーは飛ばす
                }
            }
        }
        return null;
    }

    /// <summary>巻をまとめるフォルダーのフルパス（folders は範囲。null はルート全体）。</summary>
    private List<string> MergeFolders(RootStatus root, string rootPath, IReadOnlyCollection<string>? folders)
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
        var result = new List<string>();
        foreach (var relative in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (parts is not null && !parts.Any(p => IsInScopeFolder(relative, p)))
                continue;
            if (scope is not null && !scope.Contains(relative))
                continue;
            if (policies.Resolve(rootId, relative).Handling == FolderHandling.Keep)
                continue;
            var folder = relative.Length == 0 ? rootPath : Path.Combine(rootPath, relative);
            if (Directory.Exists(folder))
                result.Add(folder);
        }
        return result;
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
    /// 前の形の zip の作品は、ほどいたフォルダーに付け替える〔タグ・続きからなどは残る〕。作品のフォルダーの中身は、このあとの走査で入る）。progress には何シリーズ目か・段階・巻・バイト数を渡す。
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
                    failed = $"まとめましたが、片づけられなかった元の書庫があります（{recycleError}）";
                RelinkMerged(root, plan);
            }
            if (failed is not null)
                errors.Add($"「{plan.Key}」: {failed}");
            progress?.Report(new VolumeMergeProgress(index, plans.Count, plan.Key, failed is null ? "完了" : "まとめられない",
                Path.GetFileName(plan.Target), sizes[k], sizes[k], finishedWork, overallTotal, Finished: true, Error: failed));
        }
        return new VolumeMergeSummary(bundles, volumes, errors);
    }

    /// <summary>まとめたあと、前の形の zip の作品を作品のフォルダーに付け替え、ほかの元の書庫の作品を除く。</summary>
    private void RelinkMerged(RootStatus root, VolumeBundlePlan plan)
    {
        if (root.CurrentPath is not { } rootPath)
            return;
        string Relative(string path) => Path.GetRelativePath(rootPath, path);
        try
        {
            var target = Relative(plan.Target);
            foreach (var bundle in plan.Bundles.Where(b => !File.Exists(b)))
            {
                if (store.FindWorkIds(root.Root.Id, [target]).Count > 0 || store.FindWorkIds(root.Root.Id, [Relative(bundle)]) is not [var id, ..])
                    continue;
                var parsed = ReadName(CreateNameParser(), target, WorkUnit.Folder, MediaKind.Manga);
                RetryWhileBusy(() => store.RelocateWork(id, [(Relative(bundle), target)], parsed.Title, parsed.Facts, form: (WorkUnit.Folder, WorkDetector.VolumeFolderReason)));
            }
            foreach (var id in store.FindWorkIds(root.Root.Id, plan.Members.Where(m => !File.Exists(m)).Select(Relative)))
                RetryWhileBusy(() => store.RemoveWork(id));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // 走査で「見つからない」になる
        }
    }

    /// <summary>作品の巻の名前を変える。失敗したら理由。</summary>
    public string? RenameBookVolume(WorkSummary work, IReadOnlyList<RootStatus> roots, string entryName, string newName) =>
        ChangeVolumes(work, roots, [entryName], (folder, names, _) => VolumeBundles.RenameVolume(folder, names[0], newName));

    /// <summary>作品の巻をごみ箱へ移す。失敗したら理由。</summary>
    public string? DeleteBookVolumes(WorkSummary work, IReadOnlyList<RootStatus> roots, IReadOnlyCollection<string> entryNames) =>
        ChangeVolumes(work, roots, entryNames, VolumeBundles.DeleteVolumes, deletes: true);

    /// <summary>
    /// 作品のフォルダーの巻を変える。前の形の zip は、先に作品のフォルダーにほどく（zip のままでも全部を書き直すので、かかる時間は同じ。次からは一瞬で変えられる）。
    /// </summary>
    private string? ChangeVolumes(WorkSummary work, IReadOnlyList<RootStatus> roots, IReadOnlyCollection<string> entryNames,
        Func<string, IReadOnlyList<string>, IRecycleBin, string?> change, bool deletes = false)
    {
        if (recycleBin is null)
            return "ごみ箱が使えません";
        work = Latest(work);
        if (BundlePathOf(work, roots, out var path) is { } error)
            return error;
        return RewritingBundle(path, () =>
        {
            if (IsVolumeFolder(work))
                return change(path, [.. entryNames], recycleBin);
            // できない頼み方は、ほどく前に断る
            IReadOnlyList<string> all;
            try
            {
                all = VolumeBundles.EntryNames(path);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return ex.Message;
            }
            if (!entryNames.All(all.Contains))
                return "巻が見つかりません（ほかで変わった可能性があります）";
            if (deletes && entryNames.Distinct(StringComparer.Ordinal).Count() == all.Count)
                return "すべての巻は消せません（作品ごと削除してください）";
            if (VolumeBundles.PlanUnbundle(path) is not { } plan || roots.FirstOrDefault(r => r.Root.Id == work.RootId) is not { } root)
                return "巻を 1 つずつの zip に分けられません（書庫のほかのファイルも入っています）";
            if (VolumeBundles.Execute(plan, recycleBin) is var done && (done.Error ?? (File.Exists(path) ? done.RecycleError : null)) is { } failed)
                return failed;
            RelinkMerged(root, plan);
            List<string> names = [.. entryNames.Select(n => Path.GetFileName(n.Replace('/', '\\')))];
            return names.All(n => File.Exists(Path.Combine(plan.Target, n))) ? change(plan.Target, names, recycleBin)
                : "巻を 1 つずつの zip に分けましたが、名前が変わった巻があるので、まだ変えていません。もう一度選んでください";
        });
    }

    /// <summary>作品の今の場所と単位（画面が持っている情報が、zip をほどく前のままのことがある）。</summary>
    private WorkSummary Latest(WorkSummary work) => ListWorks([work.Id]).FirstOrDefault() ?? work;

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
        if (RootPathOf(work, roots) is not { } rootPath)
            return "ドライブが接続されていません";
        path = Path.Combine(rootPath, work.SourcePath);
        if (IsVolumeFolder(work))
            return Directory.Exists(path) ? null : "フォルダーが見つかりません";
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
