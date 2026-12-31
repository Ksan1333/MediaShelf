using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>保存したファイルの出どころ（保存の記録から分かること）。</summary>
/// <param name="Page">作品・投稿のページ。</param>
/// <param name="AuthorPages">投稿した人のページ。</param>
/// <param name="Authors">投稿した人のうち、作者別に登録してある人の名前。</param>
public sealed record SavedOrigin(string? Page, IReadOnlyList<string> AuthorPages, IReadOnlyList<string> Authors);

public sealed partial class Store
{
    /// <summary>
    /// 保存したファイルの出どころを、保存の記録から引く（記録がないファイルは入らない）。
    /// 覚えているのは作品の最初のファイルの場所だけなので、何枚かに分かれる作品のほかのファイルは、名前の形で見分ける。
    /// </summary>
    public IReadOnlyDictionary<string, SavedOrigin> OriginsOfFiles(IEnumerable<string> paths)
    {
        var found = new Dictionary<string, SavedOrigin>(StringComparer.OrdinalIgnoreCase);
        var folders = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToLookup(p => Path.GetDirectoryName(p) ?? "", StringComparer.OrdinalIgnoreCase);
        if (folders.Count == 0) return found;
        using var c = Open();
        var saved = new List<(string Source, string Id, string Path)>();
        using (var cmd = Cmd(c, "SELECT source, external_id, path FROM asset WHERE path IS NOT NULL"))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (r.GetString(2) is var path && folders.Contains(Path.GetDirectoryName(path) ?? "")) saved.Add((r.GetString(0), r.GetString(1), path));
        foreach (var (source, id, first) in saved)
        {
            var siblings = CreatorFolders.SiblingsOf(source, id, Path.GetFileName(first));
            SavedOrigin? origin = null;
            foreach (var path in folders[Path.GetDirectoryName(first) ?? ""])
                if (string.Equals(path, first, StringComparison.OrdinalIgnoreCase) || siblings?.IsMatch(Path.GetFileName(path)) == true)
                    found[path] = origin ??= OriginOf(c, source, id);
        }
        return found;
    }

    static SavedOrigin OriginOf(SqliteConnection c, string source, string id)
    {
        List<string> pages = [], authors = [];
        using (var cmd = Cmd(c, """
            SELECT i.account_id, cr.name FROM item_account i
            LEFT JOIN creator_account ca ON ca.source = i.source AND ca.account_id = i.account_id LEFT JOIN creator cr ON cr.id = ca.creator_id
            WHERE i.source=$s AND i.external_id=$id ORDER BY i.rowid
            """, ("$s", source), ("$id", id)))
        using (var r = cmd.ExecuteReader())
            while (r.Read())
            {
                if (CreatorAccounts.FromId(source, r.GetString(0)) is { } account && !pages.Contains(account.Url)) pages.Add(account.Url);
                if (!r.IsDBNull(1) && !authors.Contains(r.GetString(1))) authors.Add(r.GetString(1));
            }
        string? page = null;
        try { page = Sources.IsValidId(source, id) ? Sources.CanonicalUrl(source, id) : null; }
        catch (ArgumentException) { } // 今は扱わないサイト
        return new(page, pages, authors);
    }
}
