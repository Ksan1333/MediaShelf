using System.Globalization;

namespace MediaShelf.Collecting;

public enum ShootKind
{
    /// <summary>撮影会の主催者（手で登録する。出演者が 18 歳以上だと書いてあるものだけ）。</summary>
    Studio = 0,
    /// <summary>コスプレイベントの一覧（コスナビ）。</summary>
    Cosplay = 1,
}

/// <summary>日程を読むページ。</summary>
/// <param name="Statement">「出演者は 18 歳以上」の記載（主催者のページから写したもの）。</param>
/// <param name="Error">前に読めなかった理由（読めていれば null）。</param>
public sealed record ShootSource(long Id, ShootKind Kind, string Name, string Url, string? Statement, DateTimeOffset AddedAt, DateTimeOffset? TriedAt = null, string? Error = null);

/// <summary>覚えている日程。</summary>
/// <param name="FirstAt">初めて見つけた時刻（主催者を登録したときからあったものは、登録した時刻）。</param>
public sealed record Shoot(long SourceId, ShootEntry Entry, DateTimeOffset FirstAt);

public sealed partial class Store
{
    const string ShootSchema = """
        CREATE TABLE IF NOT EXISTS shoot_source(
            id INTEGER PRIMARY KEY, kind INTEGER NOT NULL, name TEXT NOT NULL, url TEXT NOT NULL UNIQUE, statement TEXT,
            added_at TEXT NOT NULL, tried_at TEXT, error TEXT);
        CREATE TABLE IF NOT EXISTS shoot(
            source_id INTEGER NOT NULL REFERENCES shoot_source(id) ON DELETE CASCADE,
            date TEXT NOT NULL, title TEXT NOT NULL, url TEXT NOT NULL, place TEXT NOT NULL, area TEXT NOT NULL, first_at TEXT NOT NULL, image TEXT,
            PRIMARY KEY(source_id, date, title, url));
        """;

    public List<ShootSource> GetShootSources()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT id, kind, name, url, statement, added_at, tried_at, error FROM shoot_source ORDER BY kind, name");
        using var r = cmd.ExecuteReader();
        var list = new List<ShootSource>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), (ShootKind)r.GetInt32(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4),
                Dto(r, 5) ?? DateTimeOffset.MinValue, Dto(r, 6), r.IsDBNull(7) ? null : r.GetString(7)));
        return list;
    }

    /// <summary>日程を読むページを足す（同じ URL がもうあれば、名前と記載だけを直す）。</summary>
    public long AddShootSource(ShootKind kind, string name, string url, string? statement)
    {
        using var c = Open();
        return Convert.ToInt64(Scalar(c, """
            INSERT INTO shoot_source(kind, name, url, statement, added_at) VALUES($k, $n, $u, $s, $now)
            ON CONFLICT(url) DO UPDATE SET name=$n, statement=$s RETURNING id
            """, ("$k", (int)kind), ("$n", name), ("$u", url), ("$s", statement), ("$now", Iso(Now))), CultureInfo.InvariantCulture);
    }

    public void DeleteShootSource(long id)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "DELETE FROM shoot WHERE source_id=$i", ("$i", id));
        Exec(c, "DELETE FROM shoot_source WHERE id=$i", ("$i", id));
        tx.Commit();
    }

    /// <summary>読んだ日程に入れ替える。前からあるものは、初めて見つけた時刻をそのままにする。1 つも読めなければ（形が変わった・休み）、前のものを残す。</summary>
    public void SaveShoots(long sourceId, IReadOnlyList<ShootEntry> entries)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (Scalar(c, "SELECT added_at FROM shoot_source WHERE id=$i", ("$i", sourceId)) is not string added) return; // 読んでいる間に外した
        if (entries.Count > 0)
        {
            var before = ReadShoots(c, sourceId).ToDictionary(s => (s.Entry.Date, s.Entry.Title, s.Entry.Url), s => Iso(s.FirstAt));
            var first = before.Count == 0 ? added : Iso(Now); // 登録したときからあったものは、新着にしない
            Exec(c, "DELETE FROM shoot WHERE source_id=$i", ("$i", sourceId));
            foreach (var e in entries)
                Exec(c, "INSERT OR IGNORE INTO shoot(source_id, date, title, url, place, area, first_at, image) VALUES($i, $d, $t, $u, $p, $a, $f, $m)",
                    ("$i", sourceId), ("$d", e.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("$t", e.Title), ("$u", e.Url), ("$p", e.Place), ("$a", e.Area), ("$m", e.Image),
                    ("$f", before.GetValueOrDefault((e.Date, e.Title, e.Url), first)));
        }
        Exec(c, "UPDATE shoot_source SET tried_at=$now, error=$e WHERE id=$i", ("$now", Iso(Now)), ("$e", entries.Count > 0 ? null : "ページから日程を読めませんでした。"), ("$i", sourceId));
        tx.Commit();
    }

    /// <summary>読めなかった（次の日にもう一度読む）。</summary>
    /// <param name="clear">前に読めた日程も消す。</param>
    public void SaveShootError(long sourceId, string error, bool clear = false)
    {
        using var c = Open();
        if (clear) Exec(c, "DELETE FROM shoot WHERE source_id=$i", ("$i", sourceId));
        Exec(c, "UPDATE shoot_source SET tried_at=$now, error=$e WHERE id=$i", ("$now", Iso(Now)), ("$e", error), ("$i", sourceId));
    }

    /// <summary>その日からあとの日程。</summary>
    public List<Shoot> GetShoots(DateOnly from)
    {
        using var c = Open();
        return [.. ReadShoots(c, null).Where(s => s.Entry.Date >= from).OrderBy(s => s.Entry.Date).ThenBy(s => s.Entry.Title, StringComparer.CurrentCulture)];
    }

    static List<Shoot> ReadShoots(Microsoft.Data.Sqlite.SqliteConnection c, long? sourceId)
    {
        using var cmd = Cmd(c, "SELECT source_id, date, title, url, place, area, first_at, image FROM shoot WHERE $i IS NULL OR source_id=$i", ("$i", sourceId));
        using var r = cmd.ExecuteReader();
        var list = new List<Shoot>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), new(DateOnly.ParseExact(r.GetString(1), "yyyy-MM-dd", CultureInfo.InvariantCulture), r.GetString(2), r.GetString(3), r.GetString(4), r.GetString(5), r.IsDBNull(7) ? "" : r.GetString(7)),
                Dto(r, 6) ?? DateTimeOffset.MinValue));
        return list;
    }
}
