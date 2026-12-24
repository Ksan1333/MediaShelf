using System.Diagnostics;
using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>ファイルの見張りの進み具合。Counting の間は、まだ数えている（DoneFiles は見つけた数）。</summary>
public sealed record WatchProgress(bool Counting, int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes, string Current, double? File = null);

/// <summary>見張りの結果。Left は、読むべきなのにまだ読んでいない数（中止・使用中）。Error は始められなかった理由。</summary>
public sealed record WatchResult(int Checked, int Left, bool Cancelled, string? Error = null);

/// <summary>壊れたファイルの見張り（docs/design/features/integrity.md）。ライブラリのフォルダーの中のファイルを読んで、指紋を前と比べる。</summary>
public sealed partial class LibraryService
{
    private int _watchRunning;

    /// <summary>ファイルが開けるかを試すもの（テストでは偽物に替える）。</summary>
    public Func<string, CancellationToken, string?> OpenChecker { get; set; } = FileOpenCheck.Problem;

    /// <summary>移したファイルの指紋を、新しい場所へ引き継ぐか（移す操作の記録から受け取る）。</summary>
    internal bool CarriesHashes { get; } = CarryHashesOf(journal, store, volumes);

    private static bool CarryHashesOf(OperationJournal? journal, CatalogStore store, IVolumeCatalog volumes)
    {
        if (journal is null)
            return false;
        journal.Moved += moves => CarryHashes(store, volumes, moves);
        return true;
    }

    private void CarryHashes(IReadOnlyList<PlannedMove> moves) => CarryHashes(store, volumes, moves);

    private static void CarryHashes(CatalogStore store, IVolumeCatalog volumes, IReadOnlyList<PlannedMove> moves)
    {
        try
        {
            store.RelocateContentHashes([.. moves.Where(m => m.To.Length > 0).Select(m => (m.From, m.To))]);
        }
        catch (SqliteException)
        {
            // 引き継げなくても、次に読み直すだけ（移す操作は失敗にしない）
        }
        CarryOutside(store, volumes, moves);
        CarryTexts(store, moves);
    }

    /// <summary>コレクションに入れたライブラリの外のファイルと、その AI の結果も、移した先を指すようにする。</summary>
    private static void CarryOutside(CatalogStore store, IVolumeCatalog volumes, IReadOnlyList<PlannedMove> moves)
    {
        try
        {
            if (!store.HasOutsideFiles())
                return;
            var place = PlacesOn(volumes);
            store.RelocateOutsideFiles([.. moves.Where(m => m.To.Length > 0).Select(m => (place(m.From), place(m.To)))]);
        }
        catch (SqliteException)
        {
            // 引き継げなくても、移す操作は失敗にしない
        }
    }

    public (int Checked, int Broken, int Unreadable) CountWatched() => store.CountWatched();

    public IReadOnlyList<WatchedFile> GetWatchProblems() => store.GetWatchProblems();

    /// <summary>
    /// ライブラリのフォルダーの中のファイルを調べる（UI スレッドの外で呼ぶ。ファイルは変えない）。まだ読んでいないもの・変わったもの・前から 90 日
    /// たったものだけを読む。読んだ結果は数秒ごとに残すので、止めても続きから調べられる。完全バックアップの先は調べない。
    /// </summary>
    /// <param name="includeProblems">壊れた疑い・読めないものを、日数にかかわらず読み直すか（「調べる」を押したとき）。</param>
    public WatchResult RunWatch(bool includeProblems, IProgress<WatchProgress>? progress = null, CancellationToken cancellationToken = default, JobReads? reads = null)
    {
        if (Interlocked.Exchange(ref _watchRunning, 1) == 1)
            return new WatchResult(0, 0, false, "もう調べています");
        try
        {
            return RunWatchCore(includeProblems, progress, cancellationToken, reads);
        }
        finally
        {
            Volatile.Write(ref _watchRunning, 0);
        }
    }

    private WatchResult RunWatchCore(bool includeProblems, IProgress<WatchProgress>? progress, CancellationToken cancellationToken, JobReads? reads)
    {
        var roots = LibraryRootsOnline().Select(r => r.Path).ToList();
        if (roots.Count == 0)
            return new WatchResult(0, 0, false, "調べるフォルダーがありません（ドライブがつながっていないか、まだ登録していません）");
        var targets = MirrorTargetFolders().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var found = new List<FileInfo>();
        var unreadable = new List<string>();
        var clock = Stopwatch.StartNew();
        var watched = store.GetWatchedFiles();
        var known = store.GetContentHashes();
        var done = 0;
        List<FileInfo> due = [];
        var pending = new List<WatchedFile>();
        void Flush()
        {
            RetryWhileBusy(() => store.SaveWatchedFiles(pending));
            pending.Clear();
            clock.Restart();
        }

        try
        {
            foreach (var root in roots.Where(r => !IsInsideAny(r, targets)))
            {
                WalkFiles(root, folder => !targets.Contains(folder), found.Add, folder =>
                {
                    if (clock.ElapsedMilliseconds <= 200)
                        return;
                    progress?.Report(new WatchProgress(true, found.Count, 0, 0, 0, folder));
                    clock.Restart();
                }, unreadable, reads, cancellationToken);
            }
            ForgetGone(watched, found, roots, unreadable);

            var now = UtcNow();
            // まだ読んでいないものを先に。その中はフォルダーの順（HDD の頭をあまり動かさない）
            due = [.. found.Where(f => FileWatcher.IsDue(watched.GetValueOrDefault(f.FullName.ToUpperInvariant()), f.Length, FileWatcher.StampOf(f.LastWriteTimeUtc), now, includeProblems))
                .OrderBy(f => watched.ContainsKey(f.FullName.ToUpperInvariant()))];
            var total = due.Sum(f => f.Length);
            long bytes = 0;
            var seen = 0;
            clock.Restart();
            foreach (var file in due)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (path, key) = (file.FullName, file.FullName.ToUpperInvariant());
                var (position, before) = (seen, bytes);
                var reading = progress is null ? null : new ProgressRelay<long>(read => progress.Report(new WatchProgress(false, position, due.Count, before + read, total, path,
                    file.Length > 0 ? 100.0 * Math.Min(read, file.Length) / file.Length : 100)));
                progress?.Report(new WatchProgress(false, seen, due.Count, bytes, total, path, 0));
                var stored = known.GetValueOrDefault(key);
                var full = stored is not null && stored.Size == file.Length && stored.ModifiedAt == FileWatcher.StampOf(file.LastWriteTimeUtc) ? stored.Full : null;
                WatchedFile? result = null;
                void Check() => result = FileWatcher.Check(path, watched.GetValueOrDefault(key), full, p => OpenChecker(p, cancellationToken), UtcNow(), reading, cancellationToken);
                if (reads is null)
                    Check();
                else
                    reads.Read(path, Check);
                if (result is { State: not WatchState.Ok })
                    result = result with { CopyPath = GoodCopyOf(result, reads, cancellationToken) };
                if (result is not null)
                {
                    pending.Add(result);
                    done++;
                }
                seen++;
                bytes += file.Length;
                if (clock.Elapsed >= HashSaveInterval)
                    Flush();
            }
            return new WatchResult(done, due.Count - done, false);
        }
        catch (OperationCanceledException)
        {
            return new WatchResult(done, due.Count - done, true);
        }
        finally
        {
            Flush();
        }
    }

    /// <summary>アプリの外で消した・移したファイルの記録を外す（つながっているフォルダーの中で、読めたところだけ）。</summary>
    private void ForgetGone(IReadOnlyDictionary<string, WatchedFile> watched, List<FileInfo> found, List<string> roots, List<string> unreadable)
    {
        var here = found.Select(f => f.FullName.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var gone = watched.Values.Where(f => !here.Contains(f.Key) && roots.Any(r => IsUnderFolder(f.Path, r))
            && !unreadable.Any(u => IsUnderFolder(f.Path, u)) && !File.Exists(f.Path)).Select(f => f.Key).ToList();
        if (gone.Count > 0 && roots.All(Directory.Exists)) // 途中でドライブが外れたら、消えたとは言えない
            RetryWhileBusy(() => store.ForgetContentHashes(gone));
    }

    /// <summary>完全バックアップの先にある、同じファイルの場所（バックアップ元の中にあり、先がつながっていて、ファイルがあるもの）。</summary>
    private IEnumerable<string> BackupCopiesOf(string path)
    {
        foreach (var pair in GetMirrorPairs())
        {
            if (MirrorFolderOf(pair.SourceVolumeId, pair.SourcePath, "").Path is { } source && IsUnderFolder(path, source)
                && MirrorFolderOf(pair.TargetVolumeId, pair.TargetPath, "").Path is { } target
                && Path.Combine(target, Path.GetRelativePath(source, path)) is var copy && File.Exists(copy))
                yield return copy;
        }
    }

    /// <summary>最後に正しかったときの指紋と同じ中身のコピー（読んで確かめる）。なければ null。</summary>
    private string? GoodCopyOf(WatchedFile file, JobReads? reads, CancellationToken cancellationToken)
    {
        // 初めて読んだときから開けないものは、正しい中身が分からない
        if (file.Full is null || file is { State: WatchState.Unreadable, OkAtUtc: null })
            return null;
        foreach (var copy in BackupCopiesOf(file.Path))
        {
            string? hash = null;
            if (reads is null)
                hash = TryHash(copy, cancellationToken);
            else
                reads.Read(copy, () => hash = TryHash(copy, cancellationToken));
            if (hash == file.Full)
                return copy;
        }
        return null;
    }

    private static string? TryHash(string path, CancellationToken cancellationToken)
    {
        try
        {
            return FileWatcher.HashOf(path, cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 壊れたファイルを、バックアップのコピーから戻す（UI スレッドの外で呼ぶ）。コピーの中身が記録の指紋と同じときだけ行う。
    /// コピーを隣に写して照合してから、壊れた方をごみ箱へ移し、元の名前を付ける。戻せなければ理由を返し、元のファイルはそのまま残る。
    /// </summary>
    public string? RestoreFromBackup(string path, CancellationToken cancellationToken = default) => ChangingFiles(() =>
    {
        if (journal is null || recycleBin is null)
            return "ごみ箱が使えません";
        if (store.GetWatchedFile(path) is not { State: not WatchState.Ok, Full: { } full } file)
            return "このファイルの記録がありません。もう一度調べてください";
        var current = new FileInfo(file.Path);
        if (!current.Exists)
            return "ファイルが見つかりません。もう一度調べてください";
        if (current.Length != file.Size || FileWatcher.StampOf(current.LastWriteTimeUtc) != file.ModifiedAt)
            return "調べたあとでファイルが変わっています。もう一度調べてください";
        string? copy;
        try
        {
            copy = GoodCopyOf(file, null, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return "中止しました。元のファイルはそのままです";
        }
        if (copy is null)
            return "バックアップに正しいコピーが見つかりません（つながっていないか、中身が記録と違います）";
        if (recycleBin.CheckFits(file.Path, file.Size) is { } unfit)
            return unfit;
        var result = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied }.Replace(new PlannedMove(copy, file.Path),
            () => recycleBin.MoveToRecycleBin([file.Path]) ?? (File.Exists(file.Path) ? "ごみ箱へ移せませんでした" : null), LettingOthersGo(null), cancellationToken);
        if (!result.Succeeded)
            return result.Error;
        current.Refresh();
        var now = UtcNow();
        RetryWhileBusy(() => store.SaveWatchedFiles([new WatchedFile(file.Path, current.Length, FileWatcher.StampOf(current.LastWriteTimeUtc), full, WatchState.Ok, now, now)]));
        return null;
    });

    /// <summary>照合で中身が違ったとき、記録の指紋と比べて、どちらが壊れているかを答える。記録がなければ「中身が違う」のまま。</summary>
    private string WhichIsBroken(string source, string target, JobReads? reads, CancellationToken cancellationToken)
    {
        var file = new FileInfo(source);
        if (store.GetFullHash(source) is not { } known || !file.Exists || known.Size != file.Length || known.ModifiedAt != FileWatcher.StampOf(file.LastWriteTimeUtc))
            return MirrorVerifyProblem.Different;
        string? sourceHash = null, targetHash = null;
        void Read()
        {
            sourceHash = TryHash(source, cancellationToken);
            targetHash = TryHash(target, cancellationToken);
        }
        if (reads is null)
            Read();
        else
            reads.Read([source, target], Read);
        return sourceHash == known.Full && targetHash != known.Full ? MirrorVerifyProblem.TargetBroken
            : targetHash == known.Full && sourceHash != known.Full ? MirrorVerifyProblem.SourceBroken : MirrorVerifyProblem.Different;
    }
}
