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

/// <summary>ファイルの場所から作品を探す、作品のファイルの名前と実際の場所を求める。</summary>
public sealed partial class LibraryService
{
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
    /// そのファイルの作品か、それを含むいちばん深いフォルダーの作品（なければ null）。
    /// 作品の一覧を持っていない所（スマホの音声の画面）から引けるように、場所の索引だけで探し、読むのは 1 件だけ。
    /// </summary>
    public WorkSummary? FindWorkHolding(string path, IReadOnlyList<RootStatus> roots)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        foreach (var root in roots)
        {
            if (RelativeToRoot(full, root) is not { Length: > 0 } relative)
                continue;
            var places = new List<string>();
            for (var at = relative; at is { Length: > 0 }; at = Path.GetDirectoryName(at))
                places.Add(at);
            if (store.FindWorkIds(root.Root.Id, places) is [var id, ..])
                return ListWorks([id]).FirstOrDefault();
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

    // ---- 作者・サークルの入力 ----

    private IEnumerable<string> AssetPaths(WorkSummary work) => store.GetWorkAssets(work.Id).Select(a => a.RelativePath);

    /// <summary>作品のファイルのうち、はじめのいくつかのフルパス（保存の記録から投稿者を引くのに使う）。ルートがつながっていなければ空。</summary>
    public IReadOnlyList<string> SomeFilesOf(WorkSummary work, IReadOnlyList<RootStatus> roots) =>
        RootPathOf(work, roots) is not { } root ? []
        : [Path.Combine(root, work.SourcePath), .. AssetPaths(work).Order(NaturalStringComparer.Instance).Take(3).Select(p => Path.Combine(root, p))];

    /// <summary>投稿（名前の番号で束ねたファイル・投稿のフォルダー・pixiv の何枚かの作品）か。</summary>
    public static bool IsPost(WorkSummary work) =>
        work.Unit != WorkUnit.File && work.Reason is WorkDetector.PostGroupReason or WorkDetector.PostFolderReason or WorkDetector.PixivPostReason;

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
