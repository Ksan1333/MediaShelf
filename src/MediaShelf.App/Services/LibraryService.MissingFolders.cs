using System.IO;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Services;

/// <summary>
/// なくなった登録のフォルダー 1 つ（ドライブはつながっている）。Path は前の場所。Favorites・Tagged は、その中のお気に入りとタグの付いた作品の数。
/// Candidate は、中の作品と同じファイルが並んでいる今の場所（見つからなければ null）。
/// </summary>
public sealed record MissingFolder(string RootId, string Name, string Path, int Works, int Favorites, int Tagged, string? Candidate);

/// <summary>どうするかを決めたもの。NewPlace は今ある場所（記録だけを付け替える）。null なら記録を消して登録を外す。</summary>
public sealed record MissingFolderChoice(MissingFolder Folder, string? NewPlace);

// ---- なくなったフォルダー（2026-12-17 ユーザー希望「ルートなし系どうにかならない？」）----
// アプリの外で名前を変えた・動かした・消したフォルダーは走査されないので、中の作品が「ルートなし」のまま一覧に残り続けていた。
// 一覧には出さず（記録は残すので、フォルダーが戻れば元どおり）、お手入れで今の場所を選び直すか、記録を消す。
public sealed partial class LibraryService
{
    /// <summary>1 つの場所で名前を見るフォルダーの数の上限。</summary>
    private const int CandidateLimit = 2000;

    /// <summary>なくなったフォルダーの作品を除く（なければ works をそのまま返す）。</summary>
    public static IReadOnlyList<WorkSummary> WithoutMissingFolders(IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var missing = roots.Where(r => r.State == RootState.Missing).Select(r => r.Root.Id).ToHashSet(StringComparer.Ordinal);
        return missing.Count == 0 ? works : [.. works.Where(w => !missing.Contains(w.RootId))];
    }

    /// <summary>なくなったフォルダーの一覧を作る（何も変えない。ディスクを見るので裏で呼ぶ）。</summary>
    public IReadOnlyList<MissingFolder> FindMissingFolders()
    {
        var roots = GetRoots();
        var result = new List<MissingFolder>();
        foreach (var root in roots.Where(r => r is { State: RootState.Missing, CurrentPath: not null }))
        {
            var works = ListWorksIn(root.Root.Id, [""]);
            result.Add(new MissingFolder(root.Root.Id, root.Root.DisplayName, root.CurrentPath!, works.Count, works.Count(w => w.IsFavorite), works.Count(w => w.Tags.Count > 0),
                FindMovedFolder(root.CurrentPath!, works, roots)));
        }
        return [.. result.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// 名前を変えた・移したフォルダーの今の場所を、中の作品のファイルがあるかで探す。見るのは、前の場所のすぐ隣（途中のフォルダーの名前が変わったときも）と、
    /// 登録したフォルダーの隣・中・1 つ下の、同じ名前のフォルダーだけ。半分以上がそろう、いちばん合う場所を返す。
    /// </summary>
    private static string? FindMovedFolder(string path, IReadOnlyList<WorkSummary> works, IReadOnlyList<RootStatus> roots)
    {
        var paths = works.Select(w => w.SourcePath).Where(p => p.Length > 0).ToList();
        if (paths.Count == 0)
            return null;
        var step = Math.Max(1, paths.Count / 20);
        var sample = paths.Where((_, i) => i % step == 0).Take(20).ToList();
        int Hits(string folder, int count) => sample.Take(count).Count(p => Path.Combine(folder, p) is var full && (File.Exists(full) || Directory.Exists(full)));

        var (best, bestHits) = ((string?)null, 0);
        foreach (var folder in Candidates(path, roots).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!Directory.Exists(folder) || Hits(folder, 5) == 0)
                continue;
            if (Hits(folder, sample.Count) is var hits && hits > bestHits && hits * 2 >= sample.Count)
                (best, bestHits) = (folder, hits);
        }
        return best;
    }

    private static IEnumerable<string> Candidates(string path, IReadOnlyList<RootStatus> roots)
    {
        path = Path.TrimEndingDirectorySeparator(path);
        var leaf = Path.GetFileName(path);
        // 残っているいちばん近い親。その下のフォルダーのどれかが、名前を変えたもの
        var parent = Path.GetDirectoryName(path);
        while (parent is not null && !Directory.Exists(parent))
            parent = Path.GetDirectoryName(parent);
        if (parent is not null)
        {
            var rest = Path.GetRelativePath(parent, path).Split('\\')[1..];
            foreach (var sibling in FoldersIn(parent))
                yield return Path.Combine([sibling, .. rest]);
            yield return Path.Combine(parent, leaf);
        }
        foreach (var root in roots.Where(r => r is { State: RootState.Online, CurrentPath: not null }).Select(r => Path.TrimEndingDirectorySeparator(r.CurrentPath!)))
        {
            if (Path.GetDirectoryName(root) is { } above)
                yield return Path.Combine(above, leaf);
            yield return Path.Combine(root, leaf);
            foreach (var folder in FoldersIn(root))
                yield return Path.Combine(folder, leaf);
        }
    }

    private static IReadOnlyList<string> FoldersIn(string folder)
    {
        try
        {
            return [.. Directory.EnumerateDirectories(folder, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System }).Take(CandidateLimit)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
