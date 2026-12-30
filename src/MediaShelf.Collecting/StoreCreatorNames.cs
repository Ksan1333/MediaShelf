using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

// 作者のサークル名と別名義（2026-12-23 ユーザー希望「作者名とサークル名と別名義があれば登録できるようにしよう」）と、店を探した記録。
public sealed partial class Store
{
    const string CreatorNameSchema = """
        CREATE TABLE IF NOT EXISTS creator_shop_search(
            creator_id INTEGER NOT NULL REFERENCES creator(id) ON DELETE CASCADE, shop TEXT NOT NULL,
            names TEXT NOT NULL, searched_at TEXT NOT NULL,
            PRIMARY KEY(creator_id, shop));
        """;

    /// <summary>「架空の工房、架空堂」→ 名前の一覧（「、」・カンマ・改行で区切る。空白は名前の一部）。</summary>
    public static List<string> SplitNames(string? text) => NormalizeNames((text ?? "").Split(['、', ',', '，', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));

    /// <summary>空のもの・同じもの（全角と半角、空白・記号の違いは見ない）を除く。</summary>
    static List<string> NormalizeNames(IEnumerable<string> names, params IEnumerable<string> known)
    {
        var have = known.Select(CreatorSiteSearch.Key).ToHashSet(StringComparer.Ordinal);
        return [.. names.Select(n => n.Trim()).Where(n => n.Length > 0 && have.Add(CreatorSiteSearch.Key(n) is { Length: > 0 } key ? key : n))];
    }

    static object? Names(IReadOnlyList<string> names) => names.Count == 0 ? null : string.Join('\n', names);

    /// <summary>作者に別名義を足す（名前・今あるサークル名・別名義と同じなら足さない）。</summary>
    public void AddCreatorAliases(long id, IEnumerable<string> aliases)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        string name;
        List<string> circles, have;
        using (var cmd = Cmd(c, "SELECT name, circles, aliases FROM creator WHERE id=$id", ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return;
            (name, circles, have) = (r.GetString(0), SplitNames(Str(r, 1)), SplitNames(Str(r, 2)));
        }
        Exec(c, "UPDATE creator SET aliases=$n WHERE id=$id", ("$n", Names(NormalizeNames([.. have, .. aliases], [name, .. circles]))), ("$id", id));
        tx.Commit();
    }

    /// <summary>作者にサークル名を足す（名前・今あるサークル名・別名義と同じなら足さない）。</summary>
    public void AddCreatorCircles(long id, IEnumerable<string> circles)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        AddCircles(c, id, circles);
        tx.Commit();
    }

    static void AddCircles(SqliteConnection c, long id, IEnumerable<string> circles)
    {
        string name;
        List<string> have, aliases;
        using (var cmd = Cmd(c, "SELECT name, circles, aliases FROM creator WHERE id=$id", ("$id", id)))
        using (var r = cmd.ExecuteReader())
        {
            if (!r.Read()) return;
            (name, have, aliases) = (r.GetString(0), SplitNames(Str(r, 1)), SplitNames(Str(r, 2)));
        }
        var added = NormalizeNames(circles, [name, .. have, .. aliases]);
        if (added.Count > 0)
            Exec(c, "UPDATE creator SET circles=$c WHERE id=$id", ("$c", Names([.. have, .. added])), ("$id", id));
    }

    /// <summary>コミケのお気に入りから登録した作者に、そのサークル名を入れる（列を足したときに 1 回だけ）。</summary>
    static void FillCirclesFromComike(SqliteConnection c)
    {
        var rows = new List<(long Creator, string Data)>();
        using (var cmd = Cmd(c, "SELECT creator_id, data FROM comike_circle WHERE creator_id IS NOT NULL ORDER BY added_at"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
        foreach (var (creator, data) in rows)
        {
            try
            {
                if (JsonSerializer.Deserialize<ComikeCircle>(data) is { Name: { Length: > 0 } name })
                    AddCircles(c, creator, [name]);
            }
            catch (JsonException)
            {
                // 読めない記録は飛ばす
            }
        }
    }

    /// <summary>
    /// 作者の「種類」の欄はなくした（2026-12-23 ユーザー決定「種類はなくそう」。ほぼ「クリエイター」しか使っていなかった）。
    /// 入れてあった種類はタグに写して空にする。「クリエイター」は分ける役に立たないので写さない。前の版の記録を取り込んだときのために、開くたびに見る。
    /// </summary>
    static void MoveKindsToTags(SqliteConnection c)
    {
        var rows = new List<(long Id, string Kind)>();
        using (var cmd = Cmd(c, "SELECT id, kind FROM creator WHERE kind IS NOT NULL"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1)));
        if (rows.Count == 0) return;
        using var tx = c.BeginTransaction();
        foreach (var (id, kind) in rows)
        {
            if (kind.Trim() != "クリエイター")
                AddTags(c, id, SplitTags(kind));
            Exec(c, "UPDATE creator SET kind=NULL WHERE id=$id", ("$id", id));
        }
        tx.Commit();
    }

    /// <summary>前に自動で店を探した作者と店（そのとき探した名前）。<paramref name="since"/> より前に探したものは、もう一度探すので入れない。</summary>
    public Dictionary<(long Creator, string Shop), string> GetShopSearches(DateTimeOffset since)
    {
        using var c = Open();
        var list = new Dictionary<(long, string), string>();
        using var cmd = Cmd(c, "SELECT creator_id, shop, names FROM creator_shop_search WHERE searched_at >= $s", ("$s", Iso(since)));
        using var r = cmd.ExecuteReader();
        while (r.Read()) list[(r.GetInt64(0), r.GetString(1))] = r.GetString(2);
        return list;
    }

    public void SetShopSearch(long creator, string shop, string names)
    {
        using var c = Open();
        if (Scalar(c, "SELECT id FROM creator WHERE id=$id", ("$id", creator)) is null) return; // 探している間に削除された
        Exec(c, """
            INSERT INTO creator_shop_search(creator_id, shop, names, searched_at) VALUES($c, $s, $n, $now)
            ON CONFLICT(creator_id, shop) DO UPDATE SET names=excluded.names, searched_at=excluded.searched_at
            """, ("$c", creator), ("$s", shop), ("$n", names), ("$now", Iso(Now)));
    }
}
