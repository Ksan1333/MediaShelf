using System.IO;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Games;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Reading;
using Microsoft.Data.Sqlite;
using MediaShelf.Scanning;
using MediaShelf.Scanning.Naming;

namespace MediaShelf.App.Services;

public enum RootState
{
    Online,
    /// <summary>ボリュームが接続されていない。データは消さない。</summary>
    Offline,
    /// <summary>ボリュームはあるがフォルダーが見つからない。</summary>
    Missing,
}

public sealed record RootStatus(RootRecord Root, RootState State, string? CurrentPath);

public sealed record AddRootResult(RootRecord? Root, string? Error);

/// <summary>中の登録を上の登録にまとめ直した記録（v0.62.0）。Prefix は上の登録から見た中の登録の場所。</summary>
public sealed record RootMerge(string ChildRootId, string Prefix);

/// <summary>
/// フォルダーを足したときの登録の結果（v0.62.0）。Root は足したフォルダーを含む登録、RelativePath はその中の場所、
/// IsNew は新しく登録したか（走査が要る）、Merged はまとめ直した中の登録。
/// </summary>
public sealed record RegisterFolderResult(RootRecord? Root, string RelativePath, bool IsNew, IReadOnlyList<RootMerge> Merged, string? Error)
{
    public static RegisterFolderResult Fail(string error) => new(null, "", false, [], error);
}

/// <summary>完全バックアップの計画（v1.2.0）。行えないときは Error。</summary>
public sealed record MirrorPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, BackupSyncPlan? Plan, long? FreeBytes);

/// <summary>
/// 完全バックアップの結果。Copied は写したファイルの数、Replaced は置き換えた数、Recycled はバックアップ先のごみ箱フォルダーへ移した数
/// （2026-11-20 段階①から。前は Windows のごみ箱へ移した数）。
/// </summary>
public sealed record MirrorResult(int Copied, int Replaced, int Recycled, int Failed, IReadOnlyList<string> Errors, bool Cancelled = false, int Renamed = 0)
{
    /// <summary>写した大きさ（置き換えた分も。名前を変えただけのものは数えない）。</summary>
    public long CopiedBytes { get; init; }

    /// <summary>ごみ箱フォルダーへ移したもののうち、終わったあと Windows のごみ箱へ入れたファイルの数（2026-11-23）。</summary>
    public int RecycledToBin { get; init; }

    /// <summary>Windows のごみ箱へ入れずにごみ箱フォルダーに残したものがあれば、その理由（2026-11-23）。</summary>
    public string? TrashNote { get; init; }

    /// <summary>かかった時間。</summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>この回にものを移したごみ箱フォルダーの中の日時のフォルダー（移さなければ null）。</summary>
    public string? TrashFolder { get; init; }

    /// <summary>まとめて行ったとき（2026-11-20 段階⑤）の、組ごとのその回のごみ箱フォルダー（移した組の分だけ）。</summary>
    public IReadOnlyList<string> TrashFolders { get; init; } = [];
}

/// <summary>
/// まとめて行う単位（2026-11-20 完全バックアップの改善の段階⑤）。バックアップ先のボリュームが同じ組の計画を 1 つにしたもの。Members は組ごとの比べた結果
/// （計画は組の中の相対パス）、Prefixes は Plan の相対パスの頭に付けた組の番号のフォルダー（Members と同じ順。組が 1 つなら ""）。
/// </summary>
public sealed record MirrorGroup(IReadOnlyList<MirrorPreview> Members, IReadOnlyList<string> Prefixes, BackupSyncPlan Plan)
{
    /// <summary>行うものの数（進み具合の分母。RunMirrorGroup と同じ数え方）。</summary>
    public int Files => Plan.Renames.Count + Plan.ExtraFiles + Plan.Different.Count + Plan.CopyFiles;

    /// <summary>写す大きさ（足りないもの＋置き換えるもの）。</summary>
    public long Bytes => Plan.CopyBytes + Plan.DifferentBytes;
}

/// <summary>まとめて比べた結果（2026-11-20 段階⑤）。Previews は渡した組ごと（同じ順。確認の画面に出す）、Groups は行う単位（行えない組は入らない）。</summary>
public sealed record MirrorBatch(IReadOnlyList<MirrorPreview> Previews, IReadOnlyList<MirrorGroup> Groups);

/// <summary>
/// 中身の照合の計画。Files は読み比べるファイル（続きからなら残りだけ）。NotCompared は揃っていないので比べないものの数、Unreadable は一覧を読めなかったフォルダー。
/// </summary>
public sealed record MirrorVerifyPreview(MirrorPair Pair, string? SourceFolder, string? TargetFolder, string? Error, IReadOnlyList<(string Path, long Bytes)> Files,
    bool Resuming, int NotCompared, IReadOnlyList<string> Unreadable)
{
    public long TotalBytes => Files.Sum(f => f.Bytes);
}

/// <summary>中身の照合の結果。Problems は今回見つけた数、TotalProblems はこの組に残っている数。Stopped は途中で続けられなくなった理由。</summary>
public sealed record MirrorVerifyResult(int Checked, int Problems, int TotalProblems, int Changed, bool Cancelled = false, string? Stopped = null);

/// <summary>再生する 1 つのファイル。Title は作品の中での名前（フォルダーの作品では「mp3 / 01 はじまり」など）。</summary>
public sealed record PlaylistItem(string Path, string Title)
{
    /// <summary>入っているフォルダー（「SEあり / mp3」。直下なら空）。曲の一覧の見出しに使う。</summary>
    public string Group => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[..i] : "";

    /// <summary>フォルダーを除いた曲名。</summary>
    public string Name => Title.LastIndexOf(" / ", StringComparison.Ordinal) is var i and >= 0 ? Title[(i + 3)..] : Title;
}

/// <summary>
/// 作品の中の 1 つのファイル（作品の中身の画面で使う）。RelativePath は作品の中でのパス（区切りは \）。
/// ZIP の中のものは ZipEntry に中での名前が入り、FullPath は ZIP のパス。
/// </summary>
public sealed record ContentEntry(string RelativePath, long SizeBytes, string FullPath, string? ZipEntry = null)
{
    /// <summary>再生に渡す場所（ZIP の中は展開せずに読む mediashelf-zip://）。</summary>
    public string MediaPath => ZipEntry is null ? FullPath : ZipMedia.Url(FullPath, ZipEntry);

    public FileCategory Category => FileClassifier.Classify(RelativePath);
}

/// <summary>
/// ZIP のゲームの展開の結果。Folder は展開してできたゲームの作品（見つからなければ null。ZIP の作品はそのまま）。
/// ZipRecycled は元の ZIP をごみ箱へ移したか。移せなかったとき（保管フォルダーなど）は KeptReason に理由があり、ZIP は解除だけしている。
/// </summary>
public sealed record ExtractResult(string? Error, WorkSummary? Folder, bool ZipRecycled = false, string? KeptReason = null);

/// <summary>ルート登録・走査・作品一覧・作品のファイル操作をまとめる。UI に依存しない（非GUIテスト可能）。</summary>
public sealed partial class LibraryService(CatalogStore store, IVolumeCatalog volumes, DirectoryWalker walker,
    IRecycleBin? recycleBin = null, OperationJournal? journal = null)
{
    /// <summary>作品の一覧の印（前に印を付けたあと DB に書き込みがあれば null。2026-11-19 起動のキャッシュ）。</summary>
    public string? GetWorksToken() => store.GetWorksToken();

    /// <summary>作品の一覧を DB から読む前に呼ぶ: 印を受け取る（このあと書き込みがあれば消える）。</summary>
    public string? BeginWorksSnapshot() => store.BeginWorksSnapshot();

    /// <summary>ルートの登録を外す（v0.59.0。ファイルには触れない。CatalogStore.RemoveRoot）。</summary>
    public void RemoveRoot(string rootId) => store.RemoveRoot(rootId);

    public AddRootResult AddRoot(string folderPath)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return new AddRootResult(null, "フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return new AddRootResult(null, "このドライブは登録できません（ネットワークドライブ等は未対応）");

        // ルートの重複・入れ子は作品の二重登録になるので拒否する
        var key = CatalogStore.PathKey(relative);
        foreach (var existing in store.GetRoots().Where(r => r.VolumeId == volume.VolumeId))
        {
            var existingKey = CatalogStore.PathKey(existing.RelativeRoot);
            if (IsSameOrUnder(key, existingKey) || IsSameOrUnder(existingKey, key))
                return new AddRootResult(null, $"登録済みのルート「{existing.DisplayName}」と重なっています");
        }

        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        return new AddRootResult(store.AddRoot(volume, relative, name), null);
    }

    /// <summary>
    /// フォルダーを足したときの登録（v0.62.0。2026-11-04 ユーザー決定: 「登録したフォルダー」は画面に出さず、メディア・受信箱・R18 で
    /// 足したフォルダーを裏で登録する）。
    /// - 登録したフォルダーの中なら、その登録を返す（新しく登録しない）。
    /// - 中に登録したフォルダーがあれば、足したフォルダーを登録し、中の登録をまとめ直す（作品・タグ・お気に入りは同じ作品のまま）。
    /// addToBuiltinMedia が false なら基本メディアの対象フォルダーに入れない（メディアの対象として足すとき）。
    /// </summary>
    public RegisterFolderResult RegisterFolder(string folderPath, bool addToBuiltinMedia)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));
        if (!Directory.Exists(fullPath))
            return RegisterFolderResult.Fail("フォルダーが見つかりません");
        if (!volumes.TryLocate(fullPath, out var volume, out var relative))
            return RegisterFolderResult.Fail("このドライブのフォルダーは足せません（ネットワークドライブ等は未対応）");
        var key = CatalogStore.PathKey(relative);
        var sameVolume = store.GetRoots().Where(r => r.VolumeId == volume.VolumeId).ToList();
        if (sameVolume.FirstOrDefault(r => IsSameOrUnder(key, CatalogStore.PathKey(r.RelativeRoot))) is { } containing)
        {
            var inside = Path.GetRelativePath(Path.Combine(volume.MountPath, containing.RelativeRoot), fullPath);
            return new RegisterFolderResult(containing, inside == "." ? "" : inside, false, [], null);
        }
        var children = sameVolume.Where(r => IsSameOrUnder(CatalogStore.PathKey(r.RelativeRoot), key)).ToList();
        var name = relative.Length == 0 ? volume.MountPath : Path.GetFileName(fullPath);
        var root = store.AddRoot(volume, relative, name, addToBuiltinMedia);
        var merged = new List<RootMerge>();
        foreach (var child in children)
        {
            var prefix = Path.GetRelativePath(Path.Combine(volume.MountPath, relative), Path.Combine(volume.MountPath, child.RelativeRoot));
            prefix = prefix == "." ? "" : prefix;
            store.MergeRootInto(child.Id, root.Id, prefix);
            merged.Add(new RootMerge(child.Id, prefix));
        }
        return new RegisterFolderResult(root, "", true, merged, null);
    }

    /// <summary>各ルートの現在の場所を、ボリューム GUID から求める（ドライブ文字の変更に追従する）。</summary>
    public IReadOnlyList<RootStatus> GetRoots()
    {
        var mounted = volumes.GetMountedVolumes().ToDictionary(v => v.VolumeId, StringComparer.OrdinalIgnoreCase);
        var result = new List<RootStatus>();
        foreach (var root in store.GetRoots())
        {
            if (!mounted.TryGetValue(root.VolumeId, out var volume))
            {
                result.Add(new RootStatus(root, RootState.Offline, null));
                continue;
            }
            if (!string.Equals(volume.MountPath, root.LastMountPath, StringComparison.OrdinalIgnoreCase))
                store.UpdateVolumeMount(volume);

            var path = Path.Combine(volume.MountPath, root.RelativeRoot);
            result.Add(new RootStatus(root, Directory.Exists(path) ? RootState.Online : RootState.Missing, path));
        }
        return result;
    }

    /// <summary>作品の一覧。フォルダー設定（扱い・既定の年齢区分）を受け継いだ結果を付ける。</summary>
    /// <summary>作品の一覧。ids を渡すとその作品だけを読む。</summary>
    public IReadOnlyList<WorkSummary> ListWorks(IReadOnlyCollection<string>? ids = null, bool includeMissing = true) =>
        WithPolicies(store.ListWorks(ids, includeMissing));

    /// <summary>
    /// ルートの中のフォルダー（"" はルート全体）にある、見つからないではない作品（2026-11-17。走査したフォルダーだけを一覧に入れ替えるのに使う）。
    /// </summary>
    public IReadOnlyList<WorkSummary> ListWorksIn(string rootId, IReadOnlyCollection<string> folders) =>
        store.ListPresentWorkIds(rootId, folders) is { Count: > 0 } ids ? ListWorks(ids, includeMissing: false) : [];

    /// <summary>作品の ID だけ（ListWorks() と同じ作品。見つからない作品も含む）。2026-11-17</summary>
    public HashSet<string> ListWorkIds() => store.ListWorkIds();

    /// <summary>
    /// 確かめるまで新着の整理に出す、集めるで保存した音声作品のフォルダー（2026-11-29。ADR 0013）。画面が collect.db から読んで渡し、
    /// <see cref="WithPolicies"/> が作品に <see cref="WorkSummary.AwaitsReview"/> を付ける。
    /// </summary>
    public SavedForReview ReviewSaves { get; set; } = SavedForReview.Empty;

    /// <summary>作品に今のフォルダーの設定を付ける（DB から読んだ一覧・起動のキャッシュから戻した一覧）。集めるで保存した音声作品の印も付ける。</summary>
    public IReadOnlyList<WorkSummary> WithPolicies(IEnumerable<WorkSummary> works)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        var review = ReviewSaves;
        return works.Select(w => w with
        {
            Policy = policies.Resolve(w.RootId, w.SourcePath, cache),
            AwaitsReview = w.Kind == MediaKind.Audio && review.Covers(w.RootId, w.SourcePath),
        }).ToList();
    }

    // ---- アプリ内で開く（P2） ----

    /// <summary>作品の本体のフルパス（ドライブが接続されていなければ null）。</summary>
    public string? FullPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        RootPathOf(work, roots) is { } rootPath ? Path.Combine(rootPath, work.SourcePath) : null;

    /// <summary>作品を開くときのフルパス。ルートがオンラインでなければ null。</summary>
    public static string? ResolveWorkPath(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        var root = roots.FirstOrDefault(r => r.Root.Id == work.RootId);
        // ファイルの束（v0.44.0）は束の名前のファイルが無いので、束のあるフォルダー
        return root is { State: RootState.Online, CurrentPath: { } path } ? Path.Combine(path, ContainerOf(work)) : null;
    }

    /// <summary>
    /// フルパスのファイル・フォルダーにあたる作品（ほかのアプリから開くとき。v1.13.0）。ライブラリの外なら null。
    /// 作品そのもの → それを含むフォルダーの作品（深いものを優先）→ 同じフォルダーで名前の頭がそろった束の作品、の順に探す。
    /// </summary>
    public static WorkSummary? FindWorkByPath(string path, IEnumerable<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var list = works as IReadOnlyCollection<WorkSummary> ?? works.ToList();
        foreach (var root in roots)
        {
            if (RelativeToRoot(full, root) is not { } relative)
                continue;
            WorkSummary? best = null;
            var bestScore = -1;
            foreach (var work in list)
            {
                if (work.RootId != root.Root.Id)
                    continue;
                var score = MatchScore(work, relative);
                if (score > bestScore)
                    (best, bestScore) = (work, score);
            }
            if (best is not null)
                return best;
        }
        return null;
    }

    /// <summary>
    /// いくつものフルパスにあたる作品をまとめて探す（2026-12-16。キーは渡したパス）。作品そのものか、同じフォルダーで名前の頭がそろった束の作品だけで、
    /// 中にそのファイルのあるフォルダーの作品は入れない。作品は何十万件もあるので、1 つずつ <see cref="FindWorkByPath"/> で探さず、一覧を 1 回だけなめる。
    /// </summary>
    public static Dictionary<string, WorkSummary> FindWorksByPath(IReadOnlyCollection<string> paths, IEnumerable<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var exact = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        var groups = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        var wanted = new Dictionary<string, (Dictionary<string, string> Paths, ILookup<string, (string Name, string Path)> Folders)>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var inside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in paths)
                if (RelativeToRoot(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), root) is { Length: > 0 } relative)
                    inside[relative] = path;
            if (inside.Count > 0)
                wanted[root.Root.Id] = (inside, inside.ToLookup(p => Path.GetDirectoryName(p.Key) ?? "", p => (Path.GetFileName(p.Key), p.Value), StringComparer.OrdinalIgnoreCase));
        }
        if (wanted.Count == 0)
            return exact;
        foreach (var work in works)
        {
            if (!wanted.TryGetValue(work.RootId, out var root))
                continue;
            if (root.Paths.TryGetValue(work.SourcePath, out var path))
                exact[path] = work;
            else if (work.Unit == WorkUnit.Group)
            {
                var name = Path.GetFileName(work.SourcePath);
                foreach (var file in root.Folders[Path.GetDirectoryName(work.SourcePath) ?? ""])
                    if (file.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                        && (!groups.TryGetValue(file.Path, out var other) || other.SourcePath.Length < work.SourcePath.Length))
                        groups[file.Path] = work;
            }
        }
        foreach (var (path, work) in groups)
            exact.TryAdd(path, work);
        return exact;
    }

    /// <summary>パスがどれかの（接続している）ルートの中にあるか。</summary>
    public static bool IsInRoots(string path, IReadOnlyList<RootStatus> roots)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return roots.Any(r => RelativeToRoot(full, r) is not null);
    }

    /// <summary>
    /// フォルダー（フルパス）の直下にある、1 ファイルの作品（キーはファイルのフルパス）。
    /// エクスプローラーから開いたファイルと同じフォルダーのファイルを並べるとき、ライブラリにあるものはその作品として開く（2026-11-21）。
    /// </summary>
    public static Dictionary<string, WorkSummary> FileWorksInFolder(string folder, IEnumerable<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var result = new Dictionary<string, WorkSummary>(StringComparer.OrdinalIgnoreCase);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var list = works as IReadOnlyCollection<WorkSummary> ?? works.ToList();
        foreach (var root in roots)
        {
            if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
                continue;
            var relative = string.Equals(full, Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath)), StringComparison.OrdinalIgnoreCase)
                ? "" : RelativeToRoot(full, root);
            if (relative is null)
                continue;
            foreach (var work in list)
            {
                if (work.RootId == root.Root.Id && work.Unit == WorkUnit.File
                    && string.Equals(Path.GetDirectoryName(work.SourcePath) ?? "", relative, StringComparison.OrdinalIgnoreCase))
                    result.TryAdd(Path.Combine(full, Path.GetFileName(work.SourcePath)), work);
            }
        }
        return result;
    }

    /// <summary>フルパスの、ルートからの相対パス（ルートの中になければ・ルートが接続していなければ null）。</summary>
    private static string? RelativeToRoot(string full, RootStatus root)
    {
        if (root is not { State: RootState.Online, CurrentPath: { } rootPath })
            return null;
        var prefix = Path.GetFullPath(rootPath);
        if (!Path.EndsInDirectorySeparator(prefix))
            prefix += Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? full[prefix.Length..] : null;
    }

    /// <summary>作品が relative（ルートからのパス）にあたるか。あたらなければ -1、あたれば近いほど大きい値。</summary>
    private static int MatchScore(WorkSummary work, string relative)
    {
        if (string.Equals(work.SourcePath, relative, StringComparison.OrdinalIgnoreCase))
            return int.MaxValue;
        switch (work.Unit)
        {
            case WorkUnit.Folder:
                return work.SourcePath.Length > 0 && relative.StartsWith(work.SourcePath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? work.SourcePath.Length : -1;
            case WorkUnit.Group:
                var folder = Path.GetDirectoryName(work.SourcePath) ?? "";
                return string.Equals(Path.GetDirectoryName(relative) ?? "", folder, StringComparison.OrdinalIgnoreCase)
                    && Path.GetFileName(relative).StartsWith(Path.GetFileName(work.SourcePath), StringComparison.OrdinalIgnoreCase)
                    ? work.SourcePath.Length : -1;
            default:
                return -1;
        }
    }

    /// <summary>今の時刻（テストで期限を進める）。</summary>
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>
    /// ライブラリの外のファイル・フォルダー（エクスプローラーから開いたもの。v1.14.0）をごみ箱へ移す。失敗したら理由を返す。
    /// ごみ箱が使えないドライブでは消さない。
    /// </summary>
    public string? RecycleLoose(string full)
    {
        using var own = OwnChanges.Begin();
        if (!File.Exists(full) && !Directory.Exists(full))
            return "見つかりません";
        if (recycleBin is null)
            return "ごみ箱が使えません";
        if (recycleBin.CheckAvailable(full) is { } unavailable)
            return unavailable;
        var error = recycleBin.MoveToRecycleBin([full]);
        if (error is null && (File.Exists(full) || Directory.Exists(full)))
            error = "ごみ箱へ移せませんでした";
        return error;
    }

    /// <summary>ライブラリの外のファイル・フォルダーの名前を変える（v1.14.0）。newName はフォルダーなら名前、ファイルなら拡張子を除いた名前。</summary>
    public static (string? Error, string? NewPath) PlanLooseRename(string full, string newName)
    {
        var isFolder = Directory.Exists(full);
        var name = newName.Trim();
        if (name.Length == 0)
            return ("名前を入力してください", null);
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return ("名前に使えない文字があります（\\ / : * ? \" < > |）", null);
        if (name.EndsWith(".", StringComparison.Ordinal))
            return ("名前の最後に「.」は使えません", null);
        var target = Path.Combine(Path.GetDirectoryName(full) ?? "", isFolder ? name : name + Path.GetExtension(full));
        if (string.Equals(target, full, StringComparison.Ordinal))
            return ("", null);
        if (!string.Equals(target, full, StringComparison.OrdinalIgnoreCase) && (File.Exists(target) || Directory.Exists(target)))
            return ($"同じ名前の{(Directory.Exists(target) ? "フォルダー" : "ファイル")}があります", null);
        return (null, target);
    }

    /// <summary>PlanLooseRename で決めた名前に変える。失敗したら理由を返す。</summary>
    public static string? RenameLoose(string full, string target)
    {
        try
        {
            if (Directory.Exists(full))
                Directory.Move(full, target);
            else
                File.Move(full, target);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>ルートからの相対パスとして安全か（空・絶対パス・「..」はバックアップ先の外やルートそのものを指すので扱わない）。</summary>
    private static bool IsSafeRelative(string path) =>
        path.Length > 0 && !Path.IsPathRooted(path) && !path.Split('\\', '/').Any(part => part is ".." or "." or "");

    // ---- 作品のファイル操作（右クリックの「名前の変更」「削除」） ----

    /// <summary>
    /// ライブラリの中のフォルダーの名前の変更を確かめる（2026-11-13 ユーザー希望「フォルダの名前を変えれるようにしたい」）。
    /// 変えられないときは理由、変えられるときは新しいフルパス。relativePath はルートからの相対パス。
    /// </summary>
    public (string? Error, string? Target) PlanFolderRename(string rootId, string relativePath, string newName, IReadOnlyList<RootStatus> roots)
    {
        var (error, full) = CheckFolderRename(rootId, relativePath, roots);
        return full is null ? (error, null) : PlanLooseRename(full, newName);
    }

    /// <summary>
    /// フォルダーの名前を変えられるか（新しい名前によらない確かめ）。変えられるならフォルダーのフルパス、変えられないなら理由。
    /// 中の作品を DB から読むので、名前の欄に 1 文字打つたびには呼ばない（2026-11-17。前はそのたびにライブラリ全体を読んでいた）。
    /// </summary>
    public (string? Error, string? FullPath) CheckFolderRename(string rootId, string relativePath, IReadOnlyList<RootStatus> roots)
    {
        if (relativePath.Length == 0)
            return ("登録したフォルダーそのものの名前は、ここでは変えません", null);
        if (roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return ("ドライブが接続されていません", null);
        var policy = GetFolderPolicies().Resolve(rootId, relativePath);
        if (policy.Handling == FolderHandling.Keep)
            return ($"保管フォルダーの名前は変更しません（{(string.IsNullOrEmpty(policy.HandlingFrom) ? "ルート" : $"「{policy.HandlingFrom}」")}が保管に設定されています）", null);
        if (KeptWorkUnder(rootId, relativePath) is { } kept)
            return ($"中に保管フォルダーの作品があるので変更しません（「{kept.Title}」）", null);
        var full = Path.Combine(rootPath, relativePath);
        if (!Directory.Exists(full))
            return ("フォルダーが見つかりません", null);
        return (null, full);
    }

    /// <summary>
    /// PlanFolderRename で確かめた名前にフォルダーの名前を変え、中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を新しいパスに付け替える。
    /// 失敗したら理由を返す。
    /// </summary>
    public string? RenameFolder(string rootId, string relativePath, string newName, IReadOnlyList<RootStatus> roots) => ChangingFiles(() =>
    {
        var (error, target) = PlanFolderRename(rootId, relativePath, newName, roots);
        if (target is null)
            return string.IsNullOrEmpty(error) ? null : error;
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        var rootPath = roots.First(r => r.Root.Id == rootId).CurrentPath!;
        var full = Path.Combine(rootPath, relativePath);
        var toRelative = Path.GetRelativePath(rootPath, target);
        var works = WorksUnderFolder(rootId, relativePath).ToList();
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(full, target) };
        journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "planned", moves));
        if (RenameLoose(full, target) is { } moveError)
        {
            journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "failed", moves, moveError));
            return moveError;
        }
        journal.Append(new JournalEntry(id, UtcNow(), "folder-rename", "done", moves));
        try
        {
            RelocateFolderWorks(rootId, relativePath, toRelative, works, CreateNameParser());
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    });

    /// <summary>
    /// 移したフォルダー（ルートからの相対パス）の中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を、新しい場所に付け替える。
    /// 作品の題名と名前から読んだ値は、新しい場所の名前で読み直す。
    /// </summary>
    private void RelocateFolderWorks(string rootId, string fromRelative, string toRelative, IReadOnlyList<WorkSummary> works, NameParser parser)
    {
        RetryWhileBusy(() => store.RelocateFolderSettings(rootId, fromRelative, toRelative));
        foreach (var work in works)
        {
            var newSource = string.Equals(work.SourcePath, fromRelative, StringComparison.OrdinalIgnoreCase)
                ? toRelative : toRelative + work.SourcePath[fromRelative.Length..];
            var parsed = parser.Parse(newSource, work.Unit);
            var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
            RetryWhileBusy(() => store.RelocateWork(work.Id, [(fromRelative, toRelative)], title, parsed.Facts));
        }
    }

    /// <summary>
    /// ライブラリの外の処理（集めるで前の形に保存した DLsite の作品を新しい形へ移すなど）でフォルダーを移し、移したフォルダーの中の作品
    /// （ID・タグ・お気に入り・続きの位置などは保つ）とフォルダーの設定を新しい場所に付け替える（2026-11-29 ADR 0011。
    /// 走査で入れ直すと、前の作品は見つからないになり、新しい場所は別の作品になる）。
    /// move が移す処理で、movedOf がその結果から移したフォルダーのフルパスの組（移す前・移した先）を読む。MediaShelf 自身の変更として囲むので、
    /// ライブラリの見張りは拾わない。同じルートの中で移したものだけを付け替え（Relinked はルートからの相対パス）、ほかは Others に返す（走査で入れ直す）。
    /// </summary>
    public (T Result, IReadOnlyList<(string RootId, string From, string To)> Relinked, IReadOnlyList<(string From, string To)> Others)
        MoveFoldersAndRelink<T>(Func<T> move, Func<T, IEnumerable<(string From, string To)>> movedOf, IReadOnlyList<RootStatus> roots) =>
        ChangingFiles<(T, IReadOnlyList<(string, string, string)>, IReadOnlyList<(string, string)>)>(() =>
        {
            var result = move();
            var relinked = new List<(string RootId, string From, string To)>();
            var others = new List<(string From, string To)>();
            var parser = CreateNameParser();
            foreach (var (from, to) in movedOf(result))
            {
                if (InSameRoot(roots, from, to) is not { } place)
                {
                    others.Add((from, to));
                    continue;
                }
                try
                {
                    RelocateFolderWorks(place.RootId, place.From, place.To, WorksUnderFolder(place.RootId, place.From), parser);
                    relinked.Add(place);
                }
                catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
                {
                    others.Add((from, to)); // 付け替えられなければ、走査で入れ直す
                }
            }
            return (result, relinked, others);
        });

    /// <summary>2 つのフルパスがどちらも同じつながったルートの中なら、そのルート（入れ子のルートは深いほう）とルートからの相対パス。</summary>
    private static (string RootId, string From, string To)? InSameRoot(IReadOnlyList<RootStatus> roots, string from, string to)
    {
        string fromFull, toFull;
        try
        {
            (fromFull, toFull) = (Path.GetFullPath(from).TrimEnd('\\', '/'), Path.GetFullPath(to).TrimEnd('\\', '/'));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        foreach (var root in roots.Where(r => r.State == RootState.Online && r.CurrentPath is { Length: > 0 })
                     .Select(r => (r.Root.Id, Path: Path.GetFullPath(r.CurrentPath!).TrimEnd('\\', '/')))
                     .OrderByDescending(r => r.Path.Length))
        {
            if (!fromFull.StartsWith(root.Path + "\\", StringComparison.OrdinalIgnoreCase))
                continue;
            return toFull.StartsWith(root.Path + "\\", StringComparison.OrdinalIgnoreCase)
                ? (root.Id, fromFull[(root.Path.Length + 1)..], toFull[(root.Path.Length + 1)..])
                : null;
        }
        return null;
    }

    /// <summary>
    /// フォルダーの中身を、同じルートの別のフォルダーへまとめる（2026-11-13 アーティストの統合: 「作者^前の名前」の中身を「作者^新しい名前」へ）。
    /// 中のファイル・フォルダーを 1 つずつ移し、中の作品（ID・タグ・お気に入りなどは保つ）とフォルダーの設定を付け替える。
    /// 移す先に同じ名前があるものは移さずに残す（Skipped）。全部移せたら空になった元のフォルダーを消す。
    /// </summary>
    public (string? Error, int Moved, IReadOnlyList<string> Skipped) MergeFolderInto(string rootId, string fromRelative, string intoRelative,
        IReadOnlyList<RootStatus> roots) => ChangingFiles<(string?, int, IReadOnlyList<string>)>(() =>
    {
        if (fromRelative.Length == 0 || intoRelative.Length == 0 || string.Equals(fromRelative, intoRelative, StringComparison.OrdinalIgnoreCase))
            return ("まとめる先が正しくありません", 0, []);
        if (roots.FirstOrDefault(r => r.Root.Id == rootId) is not { State: RootState.Online, CurrentPath: { } rootPath })
            return ("ドライブが接続されていません", 0, []);
        if (journal is null)
            return ("ファイル操作の記録先が設定されていません", 0, []);
        foreach (var path in new[] { fromRelative, intoRelative })
        {
            if (GetFolderPolicies().Resolve(rootId, path).Handling == FolderHandling.Keep)
                return ($"保管フォルダー（{path}）は変更しません", 0, []);
        }
        if (KeptWorkUnder(rootId, fromRelative) is { } kept)
            return ($"中に保管フォルダーの作品があるので変更しません（「{kept.Title}」）", 0, []);
        var from = Path.Combine(rootPath, fromRelative);
        var into = Path.Combine(rootPath, intoRelative);
        if (!Directory.Exists(from))
            return ("フォルダーが見つかりません", 0, []);
        var works = WorksUnderFolder(rootId, fromRelative).ToList();
        var moved = new List<(string From, string To)>();
        var skipped = new List<string>();
        Directory.CreateDirectory(into);
        foreach (var entry in Directory.EnumerateFileSystemEntries(from).ToList())
        {
            var name = Path.GetFileName(entry);
            var target = Path.Combine(into, name);
            if (File.Exists(target) || Directory.Exists(target))
            {
                skipped.Add(name);
                continue;
            }
            var id = Guid.NewGuid().ToString("D");
            var moves = new List<PlannedMove> { new(entry, target) };
            journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "planned", moves));
            if (RenameLoose(entry, target) is { } error)
            {
                journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "failed", moves, error));
                skipped.Add($"{name}（{error}）");
                continue;
            }
            journal.Append(new JournalEntry(id, UtcNow(), "folder-merge", "done", moves));
            moved.Add((Path.Combine(fromRelative, name), Path.Combine(intoRelative, name)));
        }
        try
        {
            var parser = CreateNameParser();
            foreach (var (fromPath, toPath) in moved)
                RetryWhileBusy(() => store.RelocateFolderSettings(rootId, fromPath, toPath));
            foreach (var work in works)
            {
                if (moved.FirstOrDefault(m => string.Equals(work.SourcePath, m.From, StringComparison.OrdinalIgnoreCase)
                        || work.SourcePath.StartsWith(m.From + "\\", StringComparison.OrdinalIgnoreCase)) is not { From: not null } move)
                    continue;
                var newSource = move.To + work.SourcePath[move.From.Length..];
                var parsed = parser.Parse(newSource, work.Unit);
                var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(newSource)) : parsed.Title;
                RetryWhileBusy(() => store.RelocateWork(work.Id, [(move.From, move.To)], title, parsed.Facts));
            }
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return ($"移しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}", moved.Count, skipped);
        }
        if (skipped.Count == 0)
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(from).Any())
                    Directory.Delete(from);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return (null, moved.Count, skipped);
    });

    /// <summary>
    /// フォルダーの中（下の階層も。見つからない作品も）の作品。
    /// 2026-11-17: そのフォルダーの作品だけを読む（前はライブラリ全体を、見つからない作品とそのタグ（約 200 万件）まで読んでから選んでいた）。
    /// </summary>
    private IReadOnlyList<WorkSummary> WorksUnderFolder(string rootId, string relativePath) =>
        store.ListWorkIdsIn(rootId, [relativePath], includeMissing: true) is { Count: > 0 } ids ? ListWorks(ids) : [];

    /// <summary>
    /// フォルダーの中（下の階層も）にある、保管フォルダーの作品（なければ null）。
    /// 作品の場所とフォルダーの設定だけで決め、作品（タグなど）を読むのは見つけた 1 件だけ（前は作品ごとにフォルダーの設定を DB から読み直していた）。
    /// </summary>
    private WorkSummary? KeptWorkUnder(string rootId, string relativePath)
    {
        var policies = GetFolderPolicies();
        var cache = new Dictionary<(string, string), FolderPolicy>();
        foreach (var (id, path) in store.ListWorkPathsIn(rootId, [relativePath], includeMissing: true))
        {
            if (policies.Resolve(rootId, path, cache).Handling == FolderHandling.Keep)
                return ListWorks([id]).FirstOrDefault();
        }
        return null;
    }

    /// <summary>名前の変更を計画する（ファイルはまだ変えない）。プレビューと検証に使う。</summary>
    public RenamePlan PlanRename(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName) =>
        KeptReason(work) is { } kept ? RenamePlan.Invalid(kept)
        : RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanRename(rootPath, work.SourcePath, work.Unit, AssetPaths(work), newName)
            : RenamePlan.Invalid("ドライブが接続されていません");

    /// <summary>計画どおりに名前を変え、DB に反映する（作品 ID・手動の値は保つ）。失敗したら理由を返す。</summary>
    public string? Rename(WorkSummary work, RenamePlan plan) => ChangingFiles(() => RenameCore(work, plan));

    private string? RenameCore(WorkSummary work, RenamePlan plan)
    {
        if (journal is null)
            return "ファイル操作の記録先が設定されていません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteRename(plan, journal) is { } error)
            return error;
        var parsed = CreateNameParser().Parse(plan.ToSourcePath, work.Unit);
        var title = work.Unit == WorkUnit.Group ? FolderFormats.TitleOf(Path.GetFileName(plan.ToSourcePath)) : parsed.Title;
        try
        {
            var moves = plan.Moves.Select(m => (m.From, m.To)).ToList();
            RetryWhileBusy(() => store.RelocateWork(work.Id, WithGroupPath(work, moves, plan.ToSourcePath), title, parsed.Facts));
            RetryWhileBusy(() => store.AddNameHistory(work.Id, Path.GetFileName(work.SourcePath), Path.GetFileName(plan.ToSourcePath)));
        }
        catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
        {
            return $"名前は変更しましたが、DB の更新に失敗しました（再走査で反映されます）: {ex.Message}";
        }
        return null;
    }

    /// <summary>一括命名（§5.16）: 新しい名前（拡張子を除く）を計画して変える。名前の変更と同じ手順。失敗したら理由を返す。</summary>
    public string? ApplyName(WorkSummary work, IReadOnlyList<RootStatus> roots, string newName)
    {
        var plan = PlanRename(work, roots, newName);
        return plan.IsValid ? Rename(work, plan) : plan.Error;
    }

    /// <summary>名前の履歴（新しい順）。</summary>
    public IReadOnlyList<NameHistoryEntry> GetNameHistory(WorkSummary work) => store.GetNameHistory(work.Id);

    /// <summary>覚えている訳（v0.26.0。ローカル AI で訳した結果）。</summary>
    public IReadOnlyDictionary<string, string> GetTranslations() => store.GetTranslations();

    public void SetTranslation(string source, string translated, string engine) => store.SetTranslation(source, translated, engine);

    public int ClearTranslations() => store.ClearTranslations();

    /// <summary>ごみ箱へ移す計画。ごみ箱が使えないドライブでは理由を返す。</summary>
    public DeletePlan PlanDelete(WorkSummary work, IReadOnlyList<RootStatus> roots)
    {
        if (recycleBin is null)
            return DeletePlan.Invalid("ごみ箱が使えません");
        if (KeptReason(work) is { } kept)
            return DeletePlan.Invalid(kept);
        return RootPathOf(work, roots) is { } rootPath
            ? WorkFileOperations.PlanDelete(rootPath, work.SourcePath, work.Unit, AssetPaths(work), recycleBin)
            : DeletePlan.Invalid("ドライブが接続されていません");
    }

    /// <summary>ごみ箱へ移し、作品を一覧から除く。失敗したら理由を返す。</summary>
    public string? Delete(WorkSummary work, DeletePlan plan) => ChangingFiles(() => DeleteCore(work, plan));

    private string? DeleteCore(WorkSummary work, DeletePlan plan)
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.RemoveWork(work.Id));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// ごみ箱へ移し、作品を「見つからない」にして一覧から外す（2026-11-20 ユーザー指摘「削除の取り消しができない」）。
    /// 取り消せるよう、作品の記録（タグ・お気に入り・続きの位置など）は DB に残す。取り消さないと決まったら <see cref="ForgetRecycled"/> で消す。
    /// 失敗したら理由を返す。
    /// </summary>
    public string? Recycle(WorkSummary work, DeletePlan plan) => ChangingFiles(() =>
    {
        if (recycleBin is null || journal is null)
            return "ごみ箱が使えません";
        if (KeptReason(work) is { } kept)
            return kept;
        if (WorkFileOperations.ExecuteDelete(plan, recycleBin, journal) is { } error)
            return error;
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: true));
        }
        catch (SqliteException ex)
        {
            return $"ごみ箱へ移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}";
        }
        return null;
    });

    /// <summary>
    /// <see cref="Recycle"/> を取り消す: ごみ箱から元の場所へ戻し、作品を見えるようにする（タグ・お気に入りなどは消す前のまま）。
    /// deletedAfterUtc はごみ箱へ移す前の時刻。戻せなかったものがあれば理由を返す（少しでも戻せたら作品は見えるようにする）。
    /// </summary>
    public string? Unrecycle(WorkSummary work, DeletePlan plan, DateTime deletedAfterUtc) => ChangingFiles(() =>
    {
        if (recycleBin is null)
            return "ごみ箱が使えません";
        var paths = plan.Paths.Select(p => Path.Combine(plan.RootPath, p)).ToList();
        var error = recycleBin.Restore(paths, deletedAfterUtc);
        if (paths.Any(p => File.Exists(p) || Directory.Exists(p)))
        {
            try
            {
                RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: false));
            }
            catch (SqliteException ex)
            {
                return $"ごみ箱から戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
            }
        }
        return error;
    });

    /// <summary>ごみ箱へ移したまま取り消せなくなった作品（履歴からあふれた・アプリを閉じた）を DB から消す（まだ見つからないものだけ。前の版の削除と同じ結果）。</summary>
    public void ForgetRecycled(IReadOnlyCollection<string> workIds)
    {
        try
        {
            RetryWhileBusy(() => store.RemoveMissingWorks(workIds));
        }
        catch (SqliteException)
        {
            // 消せなくても「見つからない」のまま一覧には出ない（次に消すときにまた消す）
        }
    }

    /// <summary>ライブラリの外のファイル・フォルダー（フォルダー画面のファイルなど）をごみ箱から元の場所へ戻す（2026-11-20）。失敗したら理由を返す。</summary>
    public string? RestoreLoose(IReadOnlyList<string> fullPaths, DateTime deletedAfterUtc) =>
        recycleBin is null ? "ごみ箱が使えません" : OwnChanges.Run(() => recycleBin.Restore(fullPaths, deletedAfterUtc));

    /// <summary>
    /// エクスプローラーから落としたファイル・フォルダーを入れる（2026-11-22 ユーザー希望「エクスプローラーからファイルをドラッグアンドドロップして入れることができるようにしてほしい(MediaShelfに)」）。
    /// from（フルパス）を to（フルパス。まだないこと）へ写すか移す。整理で移すのと同じ部品（<see cref="MoveExecutor"/>）で、同じドライブへ移すときは名前の付け替え、
    /// 別のドライブへは先の隣に一時の名前で写して照合してから先の名前にする（移すときは、そのあと元を消す）。先のフォルダーがなければ作る。上書きはしない。
    /// ジャーナルに残すので、強制終了などで止まったものは整理の画面の「中断した操作」で片付けられる。
    /// inLibrary は from か to が登録したフォルダーの中にあるとき（走査の書き込みと重ねない）。結果の Error が null なら成功。
    /// </summary>
    public MoveResult ImportItem(string from, string to, bool move, bool inLibrary, IProgress<CopyProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        MoveResult Run()
        {
            if (journal is null)
                return new MoveResult("ファイル操作の記録先が設定されていません");
            var executor = new MoveExecutor(journal, MoveEnvironment) { AfterFileCopied = AfterFileCopied };
            PlannedMove[] moves = [new(from, to)];
            return move ? executor.ExecuteInPhases(moves, progress, cancellationToken) : executor.Copy(moves, progress, cancellationToken);
        }
        return inLibrary ? ChangingFiles(Run) : Run();
    }

    /// <summary>
    /// ファイル（フォルダー画面のファイル）を folder の中へ移す（2026-11-20 ユーザー指摘「フォルダなのにファイルを一覧のフォルダに移動できない」）。
    /// 名前は変えない。移す先に同じ名前のものがあれば移さない（上書きしない）。移した先のパスか、移せなかった理由を返す。
    /// </summary>
    public static (string? Error, string? Target) MoveLoose(string full, string folder)
    {
        var target = Path.Combine(folder, Path.GetFileName(full));
        if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(full), StringComparison.OrdinalIgnoreCase))
            return ("移す先が同じフォルダーです", null);
        if (!File.Exists(full) && !Directory.Exists(full))
            return ("見つかりません", null);
        if (!Directory.Exists(folder))
            return ("移す先のフォルダーが見つかりません", null);
        if (File.Exists(target) || Directory.Exists(target))
            return ("移す先に同じ名前のものがあります（上書きしません）", null);
        try
        {
            if (Directory.Exists(full))
                Directory.Move(full, target);
            else
                File.Move(full, target);
            return (null, target);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (ex.Message, null);
        }
    }

    /// <summary>
    /// 作品のファイルを登録したフォルダーの外へ移す（フォルダー画面でライブラリの外のフォルダーへドラッグした）。作品は「見つからない」にして一覧から外す
    /// （記録は残すので、戻せば同じ作品として戻る）。保管フォルダーの作品・ゲームは移さない。移した先のパスか理由を返す。
    /// </summary>
    public (string? Error, string? Target) MoveOutOfLibrary(WorkSummary work, string full, string folder) => ChangingFiles<(string? Error, string? Target)>(() =>
    {
        if (MoveBlockReason(work) is { } blocked)
            return (blocked, null);
        var moved = MoveLoose(full, folder);
        if (moved.Target is null)
            return moved;
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: true));
        }
        catch (SqliteException ex)
        {
            return ($"移しましたが、DB の更新に失敗しました（再走査で「見つからない」になります）: {ex.Message}", moved.Target);
        }
        return moved;
    });

    /// <summary><see cref="MoveOutOfLibrary"/> を取り消す: 元の場所へ戻し、作品を見えるようにする。失敗したら理由を返す。</summary>
    public string? MoveBackIntoLibrary(WorkSummary work, string movedTo, string original) => ChangingFiles(() =>
    {
        var (error, _) = MoveLoose(movedTo, Path.GetDirectoryName(original)!);
        if (error is not null)
            return error;
        try
        {
            RetryWhileBusy(() => store.SetWorksMissing([work.Id], missing: false));
        }
        catch (SqliteException ex)
        {
            return $"戻しましたが、DB の更新に失敗しました（再走査すると一覧に戻ります）: {ex.Message}";
        }
        return null;
    });

    // ---- ライブラリから解除（§5.13。ファイルは残す） ----

    /// <summary>作品をライブラリから外し、再走査でも取り込まない。ファイルは変えない（保管フォルダーの作品も外せる）。</summary>
    public void ExcludeWorks(IReadOnlyCollection<WorkSummary> works) => store.ExcludeWorks(works.Select(w => w.Id).ToList());

    public IReadOnlyList<ExcludedWork> GetExcludedWorks() => store.GetExcludedWorks();

    /// <summary>解除を取り消す。次の走査でまた取り込まれる。</summary>
    public void RestoreExcludedWork(ExcludedWork excluded) => store.RestoreExcludedWork(excluded.RootId, excluded.PathKey);

    // ---- 作者・サークルの入力 ----

    private IEnumerable<string> AssetPaths(WorkSummary work) => store.GetWorkAssets(work.Id).Select(a => a.RelativePath);

    /// <summary>ファンサイトの形式で束ねた投稿（名前の番号で束ねたファイル・投稿のフォルダー）か。</summary>
    public static bool IsPost(WorkSummary work) =>
        work.Unit != WorkUnit.File && work.Reason is WorkDetector.PostGroupReason or WorkDetector.PostFolderReason;

    /// <summary>投稿のビューアのページにするファイル（画像・動画・ZIP。名前の自然順）。</summary>
    private List<string> PostPageFiles(WorkSummary work) =>
        AssetPaths(work)
            .Where(p => FileClassifier.Classify(p) is FileCategory.Image or FileCategory.Video or FileCategory.Archive)
            .Order(NaturalStringComparer.Instance)
            .ToList();

    /// <summary>投稿に、ビューアで見るもの（画像・ZIP）があるか（動画の多い投稿も、画像があればビューアで開く）。</summary>
    public bool PostHasPictures(WorkSummary work) =>
        IsPost(work) && AssetPaths(work).Any(p => FileClassifier.Classify(p) is FileCategory.Image or FileCategory.Archive);

    /// <summary>
    /// 作品のファイルの名前（v1.15.0。ファンサイトの投稿の行）。ファイルの作品はその名前、束はファイル名、フォルダーはフォルダーの中のパス。
    /// </summary>
    public IReadOnlyList<string> GetWorkFileNames(WorkSummary work)
    {
        if (work.Unit == WorkUnit.File)
            return [Path.GetFileName(work.SourcePath)];
        var assets = store.GetWorkAssets(work.Id).OrderBy(a => a.Ordinal).ThenBy(a => a.RelativePath, StringComparer.OrdinalIgnoreCase);
        return work.Unit == WorkUnit.Folder
            ? assets.Select(a => Path.GetRelativePath(work.SourcePath, a.RelativePath)).ToList()
            : assets.Select(a => Path.GetFileName(a.RelativePath)).ToList();
    }

    /// <summary>
    /// DB の付け替え用の移動の一覧。ファイルの束（v0.44.0）は作品のパス（束の名前）がファイルとしては無いので、その付け替えを先頭に足す。
    /// </summary>
    private static IReadOnlyList<(string From, string To)> WithGroupPath(WorkSummary work, IReadOnlyList<(string From, string To)> moves, string newSource) =>
        work.Unit == WorkUnit.Group ? [(work.SourcePath, newSource), .. moves] : moves;

    /// <summary>
    /// 作品の中身のファイルの入れ物（ルートからの相対パス）。フォルダーの作品はそのフォルダー、ファイルの束は束のあるフォルダー。
    /// 中身の名前はここからの相対で見せる。
    /// </summary>
    private static string ContainerOf(WorkSummary work) =>
        work.Unit == WorkUnit.Group ? Path.GetDirectoryName(work.SourcePath) ?? "" : work.SourcePath;

    private static string? RootPathOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        roots.FirstOrDefault(r => r.Root.Id == work.RootId) is { State: RootState.Online, CurrentPath: { } path } ? path : null;

    private static bool IsSameOrUnder(string key, string parentKey) =>
        parentKey.Length == 0 || key == parentKey || key.StartsWith(parentKey + "\\", StringComparison.Ordinal);
}

/// <summary>
/// バックアップの進み具合（v1.3.0。2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）。
/// ファイルの数と大きさ。Current はいま扱っているもの（バックアップ元・バックアップ先からの相対パス。なければ null）。
/// </summary>
public sealed record BackupCopyProgress(int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes, string? Current)
{
    /// <summary>写したあと読み直して照合した大きさ（2026-11-20 段階①。完全バックアップのコピーだけ。DoneBytes は写した大きさ）。</summary>
    public long CheckedBytes { get; init; }

    /// <summary>写したものを照合で読み直すか（完全バックアップ）。そのときは、進み具合をコピーと照合の 2 回分で数える。中身の照合（読み比べるだけ）は false。</summary>
    public bool ChecksCopies { get; init; }

    /// <summary>いまの段階（null は写している・名前を変えている・ごみ箱フォルダーへ移しているなど。「照合しています」「書き込みを確定しています（…）」）。</summary>
    public string? Phase { get; init; }

    /// <summary>済んだ仕事の量（バイト。写すのと照合の読み直しの両方）。進み具合の割合と残り時間に使う。</summary>
    public long DoneWork => ChecksCopies ? DoneBytes + CheckedBytes : DoneBytes;

    /// <summary>全体の仕事の量（バイト）。</summary>
    public long TotalWork => ChecksCopies ? TotalBytes * 2 : TotalBytes;
}

/// <summary>写すたびに、済んだ数と大きさを足して報告する（UI スレッドの外で使う）。checksCopies は写したものを照合で読み直すか（完全バックアップ）。</summary>
internal sealed class CopyMeter(IProgress<BackupCopyProgress>? progress, int totalFiles, long totalBytes, bool checksCopies = false)
{
    private int _files;
    private long _bytes;
    private long _checked;

    private BackupCopyProgress Make(int files, long bytes, long checkedBytes, string? current, string? phase = null) =>
        new(files, totalFiles, bytes, totalBytes, current) { CheckedBytes = checkedBytes, ChecksCopies = checksCopies, Phase = phase };

    /// <summary>1 つ始めた（大きさの報告のないもの: ごみ箱フォルダーへ移すなど）。</summary>
    public void Start(string path) => progress?.Report(Make(_files, _bytes, _checked, path));

    /// <summary>1 つの読み比べの中の進み具合（ContentVerifier の大きさの報告を、全体の大きさに直す）。</summary>
    public IProgress<long>? Bytes(string path)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var checkedBefore = _checked;
        var files = _files;
        return new InlineProgress<long>(done => progress.Report(Make(files, before + done, checkedBefore, path)));
    }

    /// <summary>
    /// 1 つのコピーの中の進み具合（MoveExecutor の写す・確定させる・照合するの報告を、全体の大きさに直す）。bytes はこのコピーの大きさ
    /// （計画で数えた大きさ。システムのファイルなど計画で数えないものの分は、全体の大きさを超えないように切る）。
    /// </summary>
    public IProgress<CopyProgress>? Steps(string path, long bytes)
    {
        if (progress is null)
            return null;
        Start(path);
        var before = _bytes;
        var checkedBefore = _checked;
        var files = _files;
        return new InlineProgress<CopyProgress>(p => progress.Report(p.Phase switch
        {
            CopyPhase.Copy => Make(files, before + Math.Min(p.Done, bytes), checkedBefore, path),
            CopyPhase.Flush => Make(files, before + bytes, checkedBefore, path,
                $"書き込みを確定しています（{MoveExecutor.FormatBytes(p.Done)} / {MoveExecutor.FormatBytes(p.Total)}）"),
            _ => Make(files, before + bytes, checkedBefore + Math.Min(p.Done, bytes), path, "照合しています"),
        }));
    }

    /// <summary>
    /// 1 ファイルずつのコピー（MoveExecutor.CopyFiles。2026-11-20 段階②）の進み具合を、全体の数と大きさに直す。paths は渡した一覧の相対パス（いま扱っているものに出す）、
    /// files・bytes はこのコピーの数と大きさ（計画で数えたもの。超えないように切る）。終わったら Finish(files, bytes) を呼ぶ。
    /// </summary>
    public IProgress<FilesCopyProgress>? Files(IReadOnlyList<string> paths, int files, long bytes)
    {
        if (progress is null)
            return null;
        var filesBefore = _files;
        var before = _bytes;
        var checkedBefore = _checked;
        return new InlineProgress<FilesCopyProgress>(p => progress.Report(Make(
            filesBefore + Math.Min(p.Done, files),
            before + Math.Min(p.Copied, bytes),
            checkedBefore + Math.Min(p.Verified, bytes),
            p.Index >= 0 && p.Index < paths.Count ? paths[p.Index] : null,
            p.Phase switch
            {
                CopyPhase.Flush => $"書き込みを確定しています（{MoveExecutor.FormatBytes(p.Flushed)} / {MoveExecutor.FormatBytes(p.Batch)}）",
                CopyPhase.Verify => "照合しています",
                _ => null,
            })));
    }

    /// <summary>1 つ済んだ（失敗しても数える）。</summary>
    public void Finish(int files, long bytes)
    {
        _files += files;
        _bytes += bytes;
        if (checksCopies)
            _checked += bytes;
        progress?.Report(Make(_files, _bytes, _checked, null));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
