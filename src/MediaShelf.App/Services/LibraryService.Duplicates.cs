using System.Diagnostics;
using System.IO;
using MediaShelf.App.Collect;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>
/// 重複の組の 1 ファイル。BaseName は探したフォルダーの名前、RelativePath はそこからの場所。Stamp は更新日時（UTC の Tick）。
/// IsKept はライブラリの保管フォルダーの中（ごみ箱へ移さない）。
/// CreatedUtc は作成日時（2026-11-20 重複画面の段階①。エクスプローラーでコピーすると更新日時はそのままで、作成日時がコピーした時刻になるので、
/// 「一番古いもの」を見分けるのに使う。フォルダーをたどるときに読んだ情報から取り、ファイルは開き直さない）。
/// </summary>
public sealed record DuplicateFile(string FullPath, string BaseName, string RelativePath, long Size, string Stamp, bool IsKept, DateTime CreatedUtc)
{
    /// <summary>
    /// 場所の種類（2026-11-20 重複画面の段階②。自動で選ぶ規則「ライブラリの中」で、整理対象 → 新着の整理 → ライブラリの外の順に残す）。
    /// 探したときのフォルダーの設定で決める（保管は IsKept）。
    /// </summary>
    public DuplicatePlace Place { get; init; } = DuplicatePlace.Outside;

    /// <summary>似ている画像の組で、組のほかの画像との一致度のうち一番高いもの（0〜1。2026-11-24。中身が同じ組では 0）。</summary>
    public float Similarity { get; init; }

    /// <summary>画像の幅・高さ（ピクセル。似ている画像の組だけ。2026-11-24。分からなければ 0）。</summary>
    public int PixelWidth { get; init; }

    public int PixelHeight { get; init; }

    /// <summary>似ている動画の組で、長さ・ビットレート・形式など。</summary>
    public VideoProbe? Video { get; init; }

    /// <summary>似ている動画の組で、ほかの動画の一部なら、その何秒めから始まるか。</summary>
    public double? PartAt { get; init; }

    /// <summary>
    /// 似ている画像の組で、このファイルと中身がまったく同じほかのファイル（2026-11-24。組には 1 枚だけ入れるので、ここに残りを持つ。
    /// 中身が同じ組の側でこのファイルを移しても、どれかが残っていれば「残す画像」がある）。
    /// </summary>
    public IReadOnlyList<string> SameContent { get; init; } = [];

    /// <summary>更新日時（UTC。Stamp が読めなければ DateTime.MinValue）。</summary>
    public DateTime ModifiedUtc => long.TryParse(Stamp, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ticks)
        && ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks
        ? new DateTime(ticks, DateTimeKind.Utc)
        : DateTime.MinValue;
}

/// <summary>中身がまったく同じファイルの組。</summary>
public sealed record DuplicateSet(string Hash, long Size, IReadOnlyList<DuplicateFile> Files);

/// <summary>
/// 探した結果。Files は見つけたファイルの数、MissingFolders は見つからなかった（つながっていない）フォルダー。
/// BackupTargets は完全バックアップの先なので探さなかった場所（2026-11-20 重複画面の段階①。選んだフォルダーが先かその中ならそのフォルダー、
/// 選んだフォルダーの中に先があればその先）。
/// </summary>
public sealed record DuplicateScan(IReadOnlyList<DuplicateSet> Sets, int Files, IReadOnlyList<string> Unreadable, bool Cancelled,
    IReadOnlyList<string> MissingFolders, IReadOnlyList<string> BackupTargets)
{
    /// <summary>似ている画像の組（2026-11-24。探さなかったときは空）。</summary>
    public IReadOnlyList<SimilarImageSet> SimilarSets { get; init; } = [];

    /// <summary>似ている画像を探したか（探さない設定・モデルがないときは false）。</summary>
    public bool SearchedSimilar { get; init; }

    /// <summary>似ている画像を探したときに比べた画像の数と、読めなかった画像の数。</summary>
    public int SimilarImages { get; init; }

    public int SimilarUnreadable { get; init; }

    /// <summary>似ている画像を探せなかった訳（モデルがないなど。なければ null）。</summary>
    public string? SimilarProblem { get; init; }

    /// <summary>似ている動画の組と、探したか・比べた本数・読めなかった本数・探せなかった訳。</summary>
    public IReadOnlyList<SimilarVideoSet> SimilarVideoSets { get; init; } = [];

    public bool SearchedSimilarVideos { get; init; }

    public int SimilarVideos { get; init; }

    public int SimilarVideoUnreadable { get; init; }

    public string? SimilarVideoProblem { get; init; }

    /// <summary>この結果のファイルから、続けて似ている動画を探す（長くかかるので、呼ぶ側が別の作業にする）。</summary>
    internal Func<IProgress<DuplicateProgress>?, CancellationToken, JobReads?, DuplicateScan>? FindVideos { get; init; }
}

/// <summary>
/// 似ている画像の組（2026-11-24 ユーザー希望「Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい」）。Files は一致度の高い順で、
/// それぞれの Similarity・PixelWidth・PixelHeight が入る。中身がまったく同じファイルは 1 枚だけ入れる（ほかは中身が同じ組に出る）。
/// Key は組を見分ける文字列（ファイルのパスを並べたもの）。
/// </summary>
public sealed record SimilarImageSet(string Key, IReadOnlyList<DuplicateFile> Files, float MinScore, float MaxScore);

/// <summary>
/// 重複のファイルと作品のつながり（2026-11-20 重複画面の段階①）。WorksOf はファイル（フルパス。大文字小文字を区別しない）が入っている作品で、
/// ライブラリのフォルダーの外のファイルと、作品に入っていないファイルは入れない。
/// </summary>
public sealed record DuplicateWorkLinks(IReadOnlyDictionary<string, IReadOnlyList<LinkedWork>> WorksOf)
{
    public static DuplicateWorkLinks None { get; } = new(new Dictionary<string, IReadOnlyList<LinkedWork>>(StringComparer.OrdinalIgnoreCase));
}

/// <summary>
/// 選んだファイルをごみ箱へ移したときの作品への影響（確認画面の集計。2026-11-20 重複画面の段階①）。作品は、ファイルが 1 つも残らなくなったときだけ
/// 作品ごと消える（CatalogStore.RemoveAssets。タグなども一緒に消え、ごみ箱から戻しても戻らない）。
/// FilesLeavingWorks は残る作品から外れるファイルの数、WorksLosingFiles はその作品の数、RemovedWorks は作品ごと消える作品（題名の順）、
/// FilesOutsideWorks は作品に入っていないファイル（ライブラリの外など。DB は変わらない）の数。
/// </summary>
public sealed record DuplicateRemovalEffect(int FilesLeavingWorks, int WorksLosingFiles, IReadOnlyList<LinkedWork> RemovedWorks, int FilesOutsideWorks)
{
    /// <summary>手で付けた情報のある作品が作品ごと消えるか（確認のボタンを「作品ごとごみ箱へ移す」にする）。</summary>
    public bool RemovesManualInfo => RemovedWorks.Any(w => w.Manual != ManualWorkInfo.None);

    /// <summary>
    /// alreadyRemoving は先に確かめて、まだ移し終えていないファイル（2026-11-21: ごみ箱へ移している間にもう一度押せるようにした）。数には入れないが、作品のファイルの数からは引く
    /// （同じ作品の残りを両方で移すと作品ごと消える）。links には、そのファイルの分も読んでおく（移し終えたものは DB から消えているので数えない）。
    /// </summary>
    public static DuplicateRemovalEffect Of(IEnumerable<string> removing, DuplicateWorkLinks links, IEnumerable<string>? alreadyRemoving = null)
    {
        var paths = removing.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var own = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var earlier = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var path in (alreadyRemoving ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Where(p => !own.Contains(p)))
            if (links.WorksOf.TryGetValue(path, out var linked))
                foreach (var work in linked)
                    earlier[work.Id] = earlier.GetValueOrDefault(work.Id) + 1;
        var works = new Dictionary<string, (LinkedWork Work, int Removed)>(StringComparer.Ordinal);
        var outside = 0;
        foreach (var path in paths)
        {
            if (!links.WorksOf.TryGetValue(path, out var linked) || linked.Count == 0)
            {
                outside++;
                continue;
            }
            foreach (var work in linked)
                works[work.Id] = (work, works.GetValueOrDefault(work.Id).Removed + 1);
        }
        var removed = works.Values.Where(w => w.Removed + earlier.GetValueOrDefault(w.Work.Id) >= w.Work.FileCount).Select(w => w.Work.Id).ToHashSet(StringComparer.Ordinal);
        var leaving = paths.Count(p => links.WorksOf.TryGetValue(p, out var linked) && linked.Any(w => !removed.Contains(w.Id)));
        return new DuplicateRemovalEffect(leaving, works.Count - removed.Count,
            [.. works.Values.Where(w => removed.Contains(w.Work.Id)).Select(w => w.Work).OrderBy(w => w.Title, ExplorerOrder.Instance).ThenBy(w => w.Id, StringComparer.Ordinal)],
            outside);
    }
}

/// <summary>
/// ごみ箱へ移す 1 ファイルと、同じ中身で残すファイル（移す前にどれか 1 つと読み比べる）。Similar は似ている画像の組のファイル（2026-11-24。中身は違うので
/// 読み比べず、残すファイルがあることと、探したときから変わっていないことだけを確かめる）。
/// </summary>
public sealed record DuplicateRemoval(DuplicateFile File, IReadOnlyList<DuplicateFile> Keep, bool Similar = false);

public sealed record DuplicateRecycleFailure(DuplicateFile File, string Reason);

/// <summary>ごみ箱へ移している進み具合。File は、今のファイルを残す側と読み比べた割合（0〜100）。</summary>
public sealed record DuplicateRecycleProgress(int Done, int Total, string Current, double File)
{
    public double Percent => Total == 0 ? 0 : Done >= Total ? 100 : 100 * (Done + (File / 100)) / Total;
}

public sealed record DuplicateRecycleResult(IReadOnlyList<DuplicateFile> Recycled, IReadOnlyList<DuplicateRecycleFailure> Failed,
    IReadOnlyList<string> RemovedWorkIds, bool Cancelled, string? DatabaseError);

/// <summary>
/// 重複のごみ箱で移したのに DB に残っていたファイルを直した結果（2026-11-22）。Checked は確かめたファイル、Removed はライブラリから外したファイル、
/// Waiting はドライブがつながっていないので、つながってから直すファイル。DatabaseError は DB に書けなかった（覚えたまま、あとでまた試す）。
/// </summary>
public sealed record RecycleReconcileResult(int Checked, int Removed, IReadOnlyList<string> RemovedWorkIds, int Waiting, string? DatabaseError)
{
    public static readonly RecycleReconcileResult None = new(0, 0, [], 0, null);
}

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
    /// 2026-11-20 重複画面の段階①: 完全バックアップの先は探さない（先は元と同じ中身なので全部が重複に出る。間違えて元の側を消すと、次のバックアップで
    /// 先の側も消える）。選んだフォルダーが先かその中なら使わず、選んだフォルダーの中にある先はたどらない（どちらも BackupTargets に入れる）。
    /// 2026-11-21 ユーザー希望「除外フォルダを選びたい」: excluded（除外するフォルダー）の中はたどらない。選んだフォルダーが別の選んだフォルダーの中でも、
    /// 除外したフォルダーの中なら外側からはたどらないので、それはそれで探す（わざわざ選んだフォルダーなので）。
    /// </summary>
    public DuplicateScan FindDuplicates(IReadOnlyList<string> folders, IProgress<DuplicateProgress>? progress = null, CancellationToken cancellationToken = default) =>
        FindDuplicates(folders, [], progress, cancellationToken);

    public DuplicateScan FindDuplicates(IReadOnlyList<string> folders, IReadOnlyList<string> excluded, IProgress<DuplicateProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        FindDuplicates(folders, excluded, false, progress, cancellationToken);

    /// <summary>findSimilar なら、中身が同じファイルのあとで似ている画像も探す（2026-11-24。手順 4。<see cref="FindSimilarImages"/>）。</summary>
    /// <param name="reads">裏の作業の列に乗せるとき: フォルダー・ファイルを 1 つ読むごとに順番をもらう。</param>
    public DuplicateScan FindDuplicates(IReadOnlyList<string> folders, IReadOnlyList<string> excluded, bool findSimilar, IProgress<DuplicateProgress>? progress = null,
        CancellationToken cancellationToken = default, JobReads? reads = null)
    {
        var excludedSet = excluded.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        var bases = new List<string>();
        var targets = MirrorTargetFolders();
        var skipped = new List<string>();
        foreach (var folder in folders.Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f))).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (IsInsideAny(folder, targets))
                skipped.Add(folder);
            else if (Directory.Exists(folder))
                bases.Add(folder);
            else
                missing.Add(folder);
        }
        bases = bases.Where(b => !bases.Any(other => other != b && IsUnderFolder(b, other) && !IsInsideAny(b, excludedSet.Where(e => IsUnderFolder(e, other))))).ToList();
        var targetSet = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);

        // ① フォルダーをたどる
        var unreadable = new List<string>();
        var found = new List<(string Base, FileInfo File)>();
        var clock = Stopwatch.StartNew();
        try
        {
            foreach (var root in bases)
            {
                WalkFiles(root, sub =>
                {
                    if (!targetSet.Contains(sub))
                        return !excludedSet.Contains(sub); // 除外するフォルダー（その下はたどらない）
                    skipped.Add(sub); // 完全バックアップの先（その下はたどらない）
                    return false;
                }, file => found.Add((root, file)), directory =>
                {
                    if (clock.ElapsedMilliseconds <= 200)
                        return;
                    progress?.Report(new DuplicateProgress("ファイルを数える", found.Count, 0, 0, 0, directory, 1));
                    clock.Restart();
                }, unreadable, reads, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            return new DuplicateScan([], found.Count, unreadable, true, missing, skipped);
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
            }, progress, cancellationToken, reads is null ? null : reads.Read);
        }
        finally
        {
            Flush();
        }

        var libraryRoots = LibraryRootsOnline();
        var policies = GetFolderPolicies();
        DuplicateFile FileOf(string key, string stamp)
        {
            var (root, file) = byKey[key];
            var handling = LibraryPlace(libraryRoots, file.FullName) is { } place ? policies.Resolve(place.RootId, place.RelativePath).Handling : (FolderHandling?)null;
            return new DuplicateFile(file.FullName, Path.GetFileName(root) is { Length: > 0 } name ? name : root, Path.GetRelativePath(root, file.FullName),
                file.Length, stamp, handling == FolderHandling.Keep, file.CreationTimeUtc)
            {
                Place = handling switch { null => DuplicatePlace.Outside, FolderHandling.Inbox => DuplicatePlace.Inbox, _ => DuplicatePlace.Organize },
            };
        }
        var sets = result.Groups.Select(g => new DuplicateSet(g.Hash, g.Size, g.Files.Select(f => FileOf(f.Key, f.Stamp)).ToList())).ToList();
        unreadable.AddRange(result.Unreadable);
        var scan = new DuplicateScan(sets, found.Count, unreadable, result.Cancelled, missing, skipped);
        if (result.Cancelled)
            return scan;
        scan = scan with { FindVideos = (p, cancel, r) => FindSimilarVideos(scan, candidates, result.Groups, bases, FileOf, p, cancel, r) };
        return findSimilar ? FindSimilarImages(scan, candidates, result.Groups, FileOf, progress, cancellationToken, reads) : scan;
    }

    /// <summary>
    /// フォルダーの中の、中身のあるファイルをたどる（システムのもの・リンク・コピーの途中のものは除く）。enter はその中へ入るか、
    /// visited はフォルダーを 1 つ読むごとに呼ぶ。読めなかったフォルダーは unreadable に入れる。
    /// </summary>
    private static void WalkFiles(string root, Func<string, bool> enter, Action<FileInfo> found, Action<string> visited, List<string> unreadable,
        JobReads? reads, CancellationToken cancellationToken)
    {
        var stack = new Stack<DirectoryInfo>([new DirectoryInfo(root)]);
        while (stack.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<FileSystemInfo> entries = [];
            try
            {
                void List() => entries = [.. directory.EnumerateFileSystemInfos()];
                if (reads is null)
                    List();
                else
                    reads.Read(root, List);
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
                {
                    if (enter(sub.FullName) && !KeptOriginals.IsHere(sub.FullName))
                        stack.Push(sub);
                }
                else if (entry is FileInfo file && file.Length > 0)
                    found(file);
            }
            visited(directory.FullName);
        }
    }

    /// <summary>
    /// 完全バックアップの先の今の場所（つながっていて、フォルダーがあるものだけ。2026-11-20 重複画面の段階①: 重複を探す範囲から外す）。
    /// ドライブに問い合わせるので UI スレッドの外で呼ぶ。
    /// </summary>
    public IReadOnlyList<string> MirrorTargetFolders() =>
        [.. GetMirrorPairs()
            .Select(p => MirrorFolderOf(p.TargetVolumeId, p.TargetPath, "バックアップ先").Path)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>path が folders のどれかか、その中か（重複を探すフォルダーが完全バックアップの先の側か。2026-11-20 重複画面の段階①）。</summary>
    public static bool IsInsideAny(string path, IEnumerable<string> folders)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return folders.Any(f => string.Equals(full, Path.TrimEndingDirectorySeparator(f), StringComparison.OrdinalIgnoreCase) || IsUnderFolder(full, f));
    }

    /// <summary>
    /// 重複のファイルが入っている作品を、まとめて 1 回で読む（2026-11-20 重複画面の段階①。確認画面の集計と、まとめて選ぶときの安全の確かめに使う。
    /// UI スレッドの外で呼ぶ）。ライブラリのフォルダーの外のファイルと、作品に入っていないファイルはつながりなし。
    /// </summary>
    public DuplicateWorkLinks ReadDuplicateWorkLinks(IEnumerable<string> fullPaths)
    {
        var roots = LibraryRootsOnline();
        var places = new Dictionary<(string RootId, string Key), (string Path, string Relative)>();
        foreach (var path in fullPaths)
        {
            if (LibraryPlace(roots, path) is { } place)
                places.TryAdd((place.RootId, CatalogStore.PathKey(place.RelativePath)), (path, place.RelativePath));
        }
        if (places.Count == 0)
            return DuplicateWorkLinks.None;
        var (links, works) = store.ReadFileWorks([.. places.Select(p => (p.Key.RootId, p.Value.Relative))]);
        var worksOf = new Dictionary<string, List<LinkedWork>>(StringComparer.OrdinalIgnoreCase);
        foreach (var link in links)
        {
            if (!places.TryGetValue((link.RootId, CatalogStore.PathKey(link.RelativePath)), out var place) || !works.TryGetValue(link.WorkId, out var work))
                continue;
            if (!worksOf.TryGetValue(place.Path, out var list))
                worksOf[place.Path] = list = [];
            list.Add(work);
        }
        return new DuplicateWorkLinks(worksOf.ToDictionary(p => p.Key, p => (IReadOnlyList<LinkedWork>)p.Value, StringComparer.OrdinalIgnoreCase));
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
    public DuplicateRecycleResult RecycleDuplicates(IReadOnlyList<DuplicateRemoval> removals, IProgress<DuplicateRecycleProgress>? progress = null,
        CancellationToken cancellationToken = default, JobReads? reads = null) => reads is null
        ? ChangingFiles(() => RecycleDuplicatesCore(removals, progress, cancellationToken, null))
        : RecycleDuplicatesCore(removals, progress, cancellationToken, reads);

    /// <param name="reads">
    /// 裏の作業の列に乗せるとき: 1 件ごとに、先にディスクの順番、次に鍵（ChangingFiles）をもらう。鍵を持ったまま順番を待つと、ほかの削除や移動まで待たせる。
    /// 始まる前に止めると OperationCanceledException。
    /// </param>
    private DuplicateRecycleResult RecycleDuplicatesCore(IReadOnlyList<DuplicateRemoval> removals, IProgress<DuplicateRecycleProgress>? progress,
        CancellationToken cancellationToken, JobReads? reads)
    {
        T Turn<T>(IEnumerable<string> paths, Func<T> work)
        {
            if (reads is null)
                return work();
            T result = default!;
            reads.Recycle(paths, () => result = ChangingFiles(work));
            return result;
        }
        var recycled = new List<DuplicateFile>();
        var failed = new List<DuplicateRecycleFailure>();
        // 同じ回に移すものは、残す側として数えない（組の全部を移さないため）
        var removing = removals.Select(r => r.File.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var cancelled = false;
        // 2026-11-22: 移す前に、DB から外す予定として覚える（DB が使用中で外せなかった・途中で落ちたときに、あとで ReconcileRecycledDuplicates が直す。
        // 移さなかったファイルはまだあるので、直すときに覚えから外れる）
        var planned = removals.Select(r => r.File.FullPath).ToList();
        var (libraryRoots, policies) = Turn(planned.Take(1), () =>
        {
            RememberPendingRecycles(planned);
            return (LibraryRootsOnline(), GetFolderPolicies());
        });
        CrashLog.Write($"重複のごみ箱: {removals.Count:N0} 件を移し始めた"); // 2026-11-22: 落ちたときに、移している最中か・DB の更新中かを見分ける
        for (var i = 0; i < removals.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                cancelled = true;
                break;
            }
            LetOthersGo();
            var (file, keep, similar) = (removals[i].File, removals[i].Keep, removals[i].Similar);
            var index = i;
            void Compared(double part) => progress?.Report(new(index, removals.Count, file.FullPath, part));
            Compared(0);
            string? reason;
            try
            {
                reason = Turn(keep.Select(k => k.FullPath).Prepend(file.FullPath), () =>
                {
                    var kept = LibraryPlace(libraryRoots, file.FullPath) is { } place && policies.Resolve(place.RootId, place.RelativePath).Handling == FolderHandling.Keep;
                    return kept ? "保管フォルダーのファイルは移しません"
                        : RecycleOneDuplicate(file, KeepCandidates(keep, similar).Where(k => !removing.Contains(k.FullPath)).ToList(), Compared, cancellationToken, similar);
                });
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
        progress?.Report(new(removals.Count, removals.Count, "", 100));
        CrashLog.Write($"重複のごみ箱: 移し終えた（移した {recycled.Count:N0} 件・移さなかった {failed.Count:N0} 件{(cancelled ? "・途中でやめた" : "")}）");

        IReadOnlyList<string> removedWorks = [];
        string? databaseError = null;
        try
        {
            // 2026-11-22: 1 回だけ試す（使用中なら 30 秒ほどであきらめ、覚えた分をあとで直す）。前は 3 回・90 秒ほど待ち、そのあいだ次に押した分も待たせていた
            // （2026-11-21 22:17〜22:30 に AI のタグ付けと同時に移したとき、毎回 90 秒待って失敗し、移したファイルが DB に残った）
            var watch = Stopwatch.StartNew();
            // 止めたあとでも外すので、順番はもらわない（鍵だけ）
            (_, removedWorks) = reads is null ? Forget() : ChangingFiles(Forget);
            (int, IReadOnlyList<string>) Forget() => ForgetRecycled(recycled.Select(f => f.FullPath).ToList(), libraryRoots);
            ForgetPendingRecycles(planned);
            if (recycled.Count > 0)
                CrashLog.Write($"重複のごみ箱: ライブラリから外した（作品ごと外した {removedWorks.Count:N0} 作品・{watch.Elapsed.TotalSeconds:0.0} 秒）");
        }
        catch (SqliteException ex)
        {
            LogDatabaseFailure($"重複のごみ箱で移した {recycled.Count:N0} 件をライブラリから外す", ex);
            databaseError = (IsDatabaseBusy(ex) ? "DB が使用中で" : "DB に書けず") + "、まだライブラリから外せていません（あとで自動で外します）";
        }
        return new DuplicateRecycleResult(recycled, failed, removedWorks, cancelled, databaseError);
    }

    /// <summary>
    /// 残すファイルの候補。似ている画像の組なら、残すファイルと中身がまったく同じほかのファイルも入れる（2026-11-24: 組には中身が同じファイルを 1 枚だけ
    /// 入れるので、その 1 枚を中身が同じ組の側で同時に移しても、ほかの写しが残っていれば残す画像がある）。
    /// </summary>
    private static IEnumerable<DuplicateFile> KeepCandidates(IReadOnlyList<DuplicateFile> keep, bool similar) =>
        similar ? keep.Concat(keep.SelectMany(k => k.SameContent.Select(path => k with { FullPath = path, SameContent = [] }))) : keep;

    /// <summary>操作の記録で、重複のごみ箱の操作の名前。</summary>
    public const string DuplicateRecycleOperation = "duplicate-recycle";

    /// <summary>
    /// ごみ箱へ移したファイルを DB から外す（読んだ結果を忘れ、ライブラリのファイルなら作品から外す。ほかのファイルがない作品は作品ごと外す）。
    /// 外したファイルの数と、作品ごと外した作品。DB に書けなければ SqliteException（1 回だけ試す）。
    /// </summary>
    private (int Files, IReadOnlyList<string> RemovedWorks) ForgetRecycled(IReadOnlyList<string> paths, List<(string RootId, string Path)> libraryRoots)
    {
        if (paths.Count == 0)
            return (0, []);
        store.ForgetContentHashes(paths.Select(p => p.ToUpperInvariant()).ToList());
        var places = new List<(string RootId, string RelativePath)>();
        foreach (var path in paths)
        {
            if (LibraryPlace(libraryRoots, path) is { } place)
                places.Add(place);
        }
        var assets = store.FindAssetIds(places);
        return (assets.Count, assets.Count > 0 ? store.RemoveAssets(assets) : []);
    }

    /// <summary>
    /// ごみ箱へ移す（移した）のに、まだ DB から外していないファイルの覚え（2026-11-22）。移す前に書き、DB から外せたら消す。
    /// DB が使用中で外せなかった・途中で落ちたときは残り、ReconcileRecycledDuplicates が直す。操作の記録の隣に置く（記録がなければ覚えない）。
    /// </summary>
    private string? PendingRecyclesPath => journal is null ? null : Path.Combine(Path.GetDirectoryName(journal.FilePath)!, "pending-recycle.json");

    private readonly Lock _pendingRecyclesGate = new();

    /// <summary>覚えているファイル（読めなければ空）。</summary>
    public IReadOnlyCollection<string> PendingRecycles()
    {
        lock (_pendingRecyclesGate)
            return ReadPendingRecycles();
    }

    private HashSet<string> ReadPendingRecycles()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (PendingRecyclesPath is not { } path || !File.Exists(path))
            return set;
        try
        {
            set.UnionWith(System.Text.Json.JsonSerializer.Deserialize<List<string>>(File.ReadAllText(path)) ?? []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            CrashLog.Write($"重複のごみ箱の覚えを読めなかった: {ex.Message}");
        }
        return set;
    }

    private void RememberPendingRecycles(IEnumerable<string> paths) => ChangePendingRecycles(set => set.UnionWith(paths));

    private void ForgetPendingRecycles(IEnumerable<string> paths) => ChangePendingRecycles(set => set.ExceptWith(paths));

    /// <summary>覚えを書き換える（なくなったらファイルを消す）。書けなくても、移す・外す処理は止めない（crash.log に残す）。</summary>
    private void ChangePendingRecycles(Action<HashSet<string>> change)
    {
        if (PendingRecyclesPath is not { } path)
            return;
        lock (_pendingRecyclesGate)
        {
            var set = ReadPendingRecycles();
            var before = set.Count;
            change(set);
            // 足すか外すだけなので、数が同じなら何も変わっていない（ふだんの「覚えがなく、外すものもない」はここで終わり、ファイルを書かない）。
            // 空なのにファイルがある（読めなかった）ときは消す
            if (set.Count == before && (set.Count > 0 || !File.Exists(path)))
                return;
            try
            {
                if (set.Count == 0)
                {
                    File.Delete(path);
                    return;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + ".tmp";
                File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(set.Order(StringComparer.OrdinalIgnoreCase).ToList(), PendingJsonOptions));
                File.Move(temp, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                CrashLog.Write($"重複のごみ箱の覚えを書けなかった: {ex.Message}");
            }
        }
    }

    private static readonly System.Text.Json.JsonSerializerOptions PendingJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 日本語のパスを読めるまま残す
    };

    /// <summary>
    /// 重複のごみ箱で移したのに DB に残っているファイルを、ライブラリから外す（2026-11-22）。fromJournal なら操作の記録の「ごみ箱へ移した」の全部
    /// （この版より前に DB に残った分。起動のとき一度だけ）、でなければ覚えておいた分（DB が使用中で外せなかった・途中で落ちた分）。
    /// ファイルがもうなく、そのドライブがつながっているものだけを、移したときと同じように外す。またあるファイル（ごみ箱から戻した・移さなかった）は覚えから外し、
    /// ドライブがつながっていないものは覚えたまま次に回す。DB に書けなければ覚えたまま（記録から読んだ分も覚える）で、DatabaseError を返す。
    /// </summary>
    public RecycleReconcileResult ReconcileRecycledDuplicates(bool fromJournal = false)
    {
        if (journal is null)
            return RecycleReconcileResult.None;
        IEnumerable<string> listed = fromJournal
            ? journal.ReadDone(DuplicateRecycleOperation).SelectMany(e => e.Moves).Select(m => m.From).Where(p => !string.IsNullOrEmpty(p))
            : PendingRecycles();
        var paths = listed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (paths.Count == 0)
            return RecycleReconcileResult.None;
        // ディスクを見るのは、ファイルを変える操作を待たせないように、ロックの外で
        var (gone, there, waiting) = (new List<string>(), new List<string>(), new List<string>());
        foreach (var path in paths)
        {
            if (File.Exists(path))
                there.Add(path);
            else if (Path.GetPathRoot(path) is { Length: > 0 } drive && Directory.Exists(drive))
                gone.Add(path);
            else
                waiting.Add(path);
        }
        return ChangingFiles(() =>
        {
            // ロックを待つ間に移されたファイル（同時に移していた分。その DB の更新が失敗していれば覚えに残っている）は、外す側へ
            foreach (var path in there.Where(p => !File.Exists(p)).ToList())
            {
                there.Remove(path);
                gone.Add(path);
            }
            int removed;
            IReadOnlyList<string> removedWorks;
            try
            {
                (removed, removedWorks) = ForgetRecycled(gone, LibraryRootsOnline());
            }
            catch (SqliteException ex)
            {
                LogDatabaseFailure($"重複のごみ箱で移した分をあとでライブラリから外す（{gone.Count:N0} 件）", ex);
                if (fromJournal)
                    RememberPendingRecycles(gone.Concat(waiting));
                return new RecycleReconcileResult(paths.Count, 0, [], waiting.Count, ex.Message);
            }
            ForgetPendingRecycles(gone.Concat(there));
            if (fromJournal && waiting.Count > 0)
                RememberPendingRecycles(waiting);
            if (removed > 0 || waiting.Count > 0)
                CrashLog.Write($"重複のごみ箱で移したのに DB に残っていた {removed:N0} 件をライブラリから外した（確かめた {paths.Count:N0} 件・"
                    + $"ドライブがつながっていないので次に回す {waiting.Count:N0} 件{(fromJournal ? "・操作の記録から" : "")}）");
            return new RecycleReconcileResult(paths.Count, removed, removedWorks, waiting.Count, null);
        });
    }

    /// <summary>
    /// 1 ファイルをごみ箱へ移す。移さなかったら理由を返す。similar は似ている画像の組のファイル（2026-11-24）: 中身は違うので読み比べず、
    /// 残すファイルが 1 つでもあることと、このファイルが探したときから変わっていない（大きさと更新日時が同じ）ことを確かめる。
    /// </summary>
    private string? RecycleOneDuplicate(DuplicateFile file, IReadOnlyList<DuplicateFile> keep, Action<double> compared, CancellationToken cancellationToken, bool similar = false)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (!File.Exists(file.FullPath))
            return "見つかりません（すでに移したか、消したようです）";
        string? lastProblem = null;
        DuplicateFile? same = null;
        if (similar)
        {
            var info = new FileInfo(file.FullPath);
            if (info.Length != file.Size || info.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) != file.Stamp)
                return "探したあとで変わっていました。移していません";
            same = keep.FirstOrDefault(k => !string.Equals(Path.GetFullPath(k.FullPath), Path.GetFullPath(file.FullPath), StringComparison.OrdinalIgnoreCase)
                && File.Exists(k.FullPath));
            lastProblem = "残す画像が見つかりません";
        }
        foreach (var other in similar ? [] : keep)
        {
            if (string.Equals(Path.GetFullPath(other.FullPath), Path.GetFullPath(file.FullPath), StringComparison.OrdinalIgnoreCase))
                continue;
            if (!File.Exists(other.FullPath))
            {
                lastProblem = $"残すファイルが見つかりません: {other.FullPath}";
                continue;
            }
            var (outcome, detail) = ContentVerifier.CompareBytes(file.FullPath, other.FullPath, new ProgressRelay<long>(read =>
            {
                LetOthersGo();
                compared(file.Size > 0 ? 100.0 * Math.Min(read, file.Size) / file.Size : 100);
            }), cancellationToken);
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
        journal.Append(new JournalEntry(id, UtcNow(), DuplicateRecycleOperation, "planned", moves));
        var error = recycleBin.MoveToRecycleBin([file.FullPath]);
        if (error is null && File.Exists(file.FullPath))
            error = "ごみ箱へ移せませんでした";
        journal.Append(new JournalEntry(id, UtcNow(), DuplicateRecycleOperation, error is null ? "done" : "failed", moves, error));
        return error;
    }
}
