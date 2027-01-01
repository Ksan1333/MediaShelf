using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

// 作品のページに載っていた作者・タグ・投稿した日（PageInfo）。保存したファイルがライブラリに入るときに、作品に付ける。
public sealed partial class Store
{
    const string PageInfoSchema = """
        CREATE TABLE IF NOT EXISTS item_tag(
            source TEXT NOT NULL, external_id TEXT NOT NULL, position INTEGER NOT NULL, kind TEXT NOT NULL, name TEXT NOT NULL,
            PRIMARY KEY(source, external_id, position)) WITHOUT ROWID;
        """;

    /// <summary>調べたが、何もなかった印（kind）。</summary>
    const string Nothing = "none";

    /// <summary>作品のページの作者・タグ・投稿した日を覚える（前に覚えたものと入れ替える）。</summary>
    public void RecordPageInfo(string source, string id, PageInfo info)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "DELETE FROM item_tag WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
        var position = 0;
        foreach (var (kind, name) in info.Authors.Select(a => ("author", a)).Concat(info.Tags.Select(t => ("tag", t)))
            .Concat(info.IsEmpty ? [(Nothing, "")] : [])
            .Concat(info.Posted is { } day ? [("posted", day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))] : []))
            Exec(c, "INSERT INTO item_tag(source, external_id, position, kind, name) VALUES($s, $id, $p, $k, $n)",
                ("$s", source), ("$id", id), ("$p", position++), ("$k", kind), ("$n", name));
        tx.Commit();
    }

    /// <summary>作者かタグを覚えている作品のうち、保存した場所が wants に合うもの。</summary>
    public IReadOnlyList<(string Path, PageInfo Info)> GetSavedPageInfo(Func<string, bool> wants)
    {
        using var c = Open();
        var found = new List<(string Source, string Id, string Path)>();
        using (var cmd = Cmd(c, """
            SELECT a.source, a.external_id, a.path FROM (SELECT DISTINCT source, external_id FROM item_tag) t
            JOIN asset a ON a.source=t.source AND a.external_id=t.external_id WHERE a.path IS NOT NULL
            """))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                if (wants(r.GetString(2)))
                    found.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }
        return [.. found.Select(f => (f.Path, ReadPageInfo(c, f.Source, f.Id)))];
    }

    /// <summary>保存したが、作者・タグ・投稿した日をまだ調べていない作品（新しく保存したものから）。</summary>
    public IReadOnlyList<(string Id, string Path)> GetSavedWithoutPageInfo(string source)
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT a.external_id, a.path FROM asset a WHERE a.source=$s AND a.path IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM item_tag t WHERE t.source=a.source AND t.external_id=a.external_id)
            ORDER BY a.completed_at DESC
            """, ("$s", source));
        using var r = cmd.ExecuteReader();
        var found = new List<(string, string)>();
        while (r.Read())
            found.Add((r.GetString(0), r.GetString(1)));
        return found;
    }

    static PageInfo ReadPageInfo(SqliteConnection c, string source, string id)
    {
        List<string> authors = [], tags = [];
        DateOnly? posted = null;
        using var cmd = Cmd(c, "SELECT kind, name FROM item_tag WHERE source=$s AND external_id=$id ORDER BY position", ("$s", source), ("$id", id));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var (kind, name) = (r.GetString(0), r.GetString(1));
            if (kind == Nothing) continue;
            if (kind == "posted") posted = PageInfo.ParseDay(name);
            else (kind == "author" ? authors : tags).Add(name);
        }
        return new(authors, tags) { Posted = posted };
    }
}
