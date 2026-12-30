using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>コミケモードのお気に入りのサークル 1 つ。</summary>
/// <param name="Circle">登録・更新したときの一覧の中身（コミケラボのデータがなくても、一覧と作品を出せるように覚えておく）。</param>
/// <param name="CreatorId">作者別に登録した作者（まだなら null）。</param>
public sealed record ComikeFavorite(string Event, ComikeCircle Circle, ComikePriority Priority, string? Memo, long? CreatorId, DateTimeOffset AddedAt)
{
    /// <summary>買うもの（1 行に 1 つ。読み方は <see cref="ComikeBuys"/>）。</summary>
    public string? Buys { get; init; }

    /// <summary>「回った」を押した日時（まだなら null）。</summary>
    public DateTimeOffset? VisitedAt { get; init; }
}

public sealed partial class Store
{
    // ───────────── コミケモード（2026-12-15） ─────────────

    const string ComikeSchema = """
        CREATE TABLE IF NOT EXISTS comike_circle(
            event TEXT NOT NULL, circle_id INTEGER NOT NULL, priority INTEGER NOT NULL, memo TEXT,
            creator_id INTEGER REFERENCES creator(id) ON DELETE SET NULL,
            added_at TEXT NOT NULL, data TEXT NOT NULL, buys TEXT, visited_at TEXT,
            PRIMARY KEY(event, circle_id));
        CREATE TABLE IF NOT EXISTS comike_plan(event TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY(event, key));
        """;

    /// <summary>お気に入りのサークルがある開催の回（新しい順）。</summary>
    public List<string> GetComikeEvents()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT DISTINCT event FROM comike_circle");
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list.OrderByDescending(e => e.Length).ThenByDescending(e => e, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>回ごとの、買えなかったままの ◎ のサークルの数（ない回は入れない。買うつもりだったのは ◎ だけ。<see cref="ComikeTally"/>）。</summary>
    public Dictionary<string, int> CountComikeMissing()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT event, buys FROM comike_circle WHERE priority=$p AND (buys LIKE '%〒%' OR buys LIKE '%✕%')", ("$p", (int)ComikePriority.Must));
        using var r = cmd.ExecuteReader();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (r.Read())
            if (ComikeResult.Of(r.GetString(1)).IsMissing)
                counts[r.GetString(0)] = counts.GetValueOrDefault(r.GetString(0)) + 1;
        return counts;
    }

    /// <summary>その回のお気に入りのサークル（日 → ホール → 場所の順）。</summary>
    public List<ComikeFavorite> GetComikeFavorites(string eventId)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT data, priority, memo, creator_id, added_at, buys, visited_at FROM comike_circle WHERE event=$e", ("$e", eventId));
        return [.. ReadComikeFavorites(cmd, eventId).OrderBy(f => f.Circle, ComikeCircleOrder.Instance)];
    }

    /// <summary>お気に入りのサークル 1 つ（入れていなければ null）。</summary>
    public ComikeFavorite? GetComikeFavorite(string eventId, long circleId)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT data, priority, memo, creator_id, added_at, buys, visited_at FROM comike_circle WHERE event=$e AND circle_id=$i", ("$e", eventId), ("$i", circleId));
        return ReadComikeFavorites(cmd, eventId).FirstOrDefault();
    }

    static List<ComikeFavorite> ReadComikeFavorites(SqliteCommand cmd, string eventId)
    {
        using var r = cmd.ExecuteReader();
        var list = new List<ComikeFavorite>();
        while (r.Read())
            if (JsonSerializer.Deserialize<ComikeCircle>(r.GetString(0)) is { } circle)
                list.Add(new(eventId, circle, (ComikePriority)r.GetInt32(1), Str(r, 2), r.IsDBNull(3) ? null : r.GetInt64(3), Dto(r, 4) ?? DateTimeOffset.MinValue) { Buys = Str(r, 5), VisitedAt = Dto(r, 6) });
        return list;
    }

    /// <summary>
    /// お気に入りに入れる。もう入っているサークルは、行きたさと一覧の中身（作品・お品書きなど）を新しくし、メモ・買うもの・回った印と作者のつながりは残す。
    /// 入れた数（新しく入れたもの）を返す。
    /// </summary>
    public int SaveComikeFavorites(string eventId, IEnumerable<(ComikeCircle Circle, ComikePriority Priority)> circles)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var before = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM comike_circle WHERE event=$e", ("$e", eventId)));
        foreach (var (circle, priority) in circles)
            Exec(c, """
                INSERT INTO comike_circle(event, circle_id, priority, added_at, data) VALUES($e, $i, $p, $now, $d)
                ON CONFLICT(event, circle_id) DO UPDATE SET priority=excluded.priority, data=excluded.data
                """, ("$e", eventId), ("$i", circle.Id), ("$p", (int)priority), ("$now", Iso(Now)), ("$d", JsonSerializer.Serialize(circle)));
        var after = Convert.ToInt32(Scalar(c, "SELECT COUNT(*) FROM comike_circle WHERE event=$e", ("$e", eventId)));
        tx.Commit();
        return after - before;
    }

    /// <summary>お気に入りのサークルの中身だけを新しくする（コミケラボのデータを取り直したとき）。</summary>
    public void UpdateComikeCircles(string eventId, IEnumerable<ComikeCircle> circles)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var circle in circles)
            Exec(c, "UPDATE comike_circle SET data=$d WHERE event=$e AND circle_id=$i", ("$e", eventId), ("$i", circle.Id), ("$d", JsonSerializer.Serialize(circle)));
        tx.Commit();
    }

    /// <summary>お気に入りから外す（カットの画像・作者の登録は消さない）。</summary>
    public void DeleteComikeFavorite(string eventId, long circleId)
    {
        using var c = Open();
        Exec(c, "DELETE FROM comike_circle WHERE event=$e AND circle_id=$i", ("$e", eventId), ("$i", circleId));
    }

    public void SetComikeMemo(string eventId, long circleId, string? memo) => EditComikeText("memo", eventId, circleId, null, memo);

    public void SetComikeBuys(string eventId, long circleId, string? buys) => EditComikeText("buys", eventId, circleId, null, buys);

    /// <summary>メモを書く。<paramref name="seen"/>（書き始めたときに見ていた文）と今の文が違えば、行ごとに合わせる（<see cref="ComikeTextMerge"/>）。残した文を返す。</summary>
    public string EditComikeMemo(string eventId, long circleId, string? seen, string? memo) => EditComikeText("memo", eventId, circleId, seen ?? "", memo);

    /// <summary>「買えた・買えなかった」（<see cref="ComikeResult"/>）を書く。合わせ方は <see cref="EditComikeMemo"/> と同じ。</summary>
    public string EditComikeBuys(string eventId, long circleId, string? seen, string? buys) => EditComikeText("buys", eventId, circleId, seen ?? "", buys);

    /// <param name="seen">null なら、今の文を見ずに置き換える。</param>
    string EditComikeText(string column, string eventId, long circleId, string? seen, string? text)
    {
        using var c = Open();
        using var tx = c.BeginTransaction(); // 読んでから書くまでに、もう片方（本体とサーバー）が書かないように
        var next = seen is null ? text ?? "" : ComikeTextMerge.Of(Scalar(c, $"SELECT {column} FROM comike_circle WHERE event=$e AND circle_id=$i", ("$e", eventId), ("$i", circleId)) as string, seen, text);
        if (column == "buys")
            next = ComikeResult.Settle(next, text);
        Exec(c, $"UPDATE comike_circle SET {column}=$t WHERE event=$e AND circle_id=$i", ("$t", Blank(next)), ("$e", eventId), ("$i", circleId));
        tx.Commit();
        return next;
    }

    /// <summary>その回の準備（軍資金・持ち物など。名前は <see cref="ComikePlan"/>）。</summary>
    public Dictionary<string, string> GetComikePlan(string eventId)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT key, value FROM comike_plan WHERE event=$e", ("$e", eventId));
        using var r = cmd.ExecuteReader();
        var plan = new Dictionary<string, string>();
        while (r.Read()) plan[r.GetString(0)] = r.GetString(1);
        return plan;
    }

    /// <summary>準備を 1 つ書く（空なら消す。持ち物だけは、全部消したことを覚えておく。行がないと、はじめの一覧に戻るため）。</summary>
    public void SetComikePlan(string eventId, string key, string? value)
    {
        using var c = Open();
        if (string.IsNullOrWhiteSpace(value) && key != ComikePlan.Items)
            Exec(c, "DELETE FROM comike_plan WHERE event=$e AND key=$k", ("$e", eventId), ("$k", key));
        else
            Exec(c, "INSERT INTO comike_plan(event, key, value) VALUES($e, $k, $v) ON CONFLICT(event, key) DO UPDATE SET value=$v", ("$e", eventId), ("$k", key), ("$v", (value ?? "").Trim()));
    }

    /// <summary>「回った」を付ける・外す。もう付いていれば、付けた日時は変えない。</summary>
    /// <param name="at">回った日時（端末で付けた分があとから届いたとき。なければ今）。</param>
    public void SetComikeVisited(string eventId, long circleId, bool visited, DateTimeOffset? at = null)
    {
        using var c = Open();
        Exec(c, "UPDATE comike_circle SET visited_at=CASE WHEN $v THEN COALESCE(visited_at, $now) END WHERE event=$e AND circle_id=$i",
            ("$v", visited ? 1 : 0), ("$now", Iso(at ?? Now)), ("$e", eventId), ("$i", circleId));
    }

    /// <summary>お気に入りのサークルと、作者別の作者をつなぐ。</summary>
    public void SetComikeCreator(string eventId, long circleId, long? creatorId)
    {
        using var c = Open();
        Exec(c, "UPDATE comike_circle SET creator_id=$c WHERE event=$e AND circle_id=$i", ("$c", creatorId), ("$e", eventId), ("$i", circleId));
    }
}

/// <summary>サークルの並び：日 → ホール → ブロック → 番号 → a・b。</summary>
public sealed class ComikeCircleOrder : IComparer<ComikeCircle>
{
    public static ComikeCircleOrder Instance { get; } = new();

    static int HallIndex(string hall)
    {
        for (var i = 0; i < Comike.AllHalls.Count; i++)
            if (Comike.AllHalls[i].Key == hall) return i;
        return Comike.AllHalls.Count;
    }

    public int Compare(ComikeCircle? a, ComikeCircle? b)
    {
        if (a is null || b is null) return a is null ? b is null ? 0 : -1 : 1;
        if (a.Day != b.Day) return a.Day.CompareTo(b.Day);
        if (a.Hall != b.Hall) return HallIndex(a.Hall).CompareTo(HallIndex(b.Hall));
        var (p, q) = (ComikePlace.Parse(a.Place), ComikePlace.Parse(b.Place));
        if (p is null || q is null) return p is null != q is null ? p is null ? 1 : -1 : string.CompareOrdinal(a.Place, b.Place) is not 0 and var text ? text : a.Id.CompareTo(b.Id); // 場所の決まっていないサークルは、うしろへ
        var block = string.CompareOrdinal(p.Block, q.Block);
        if (block != 0) return block;
        if (p.Number != q.Number) return p.Number.CompareTo(q.Number);
        var side = string.CompareOrdinal(p.Side, q.Side);
        return side != 0 ? side : a.Id.CompareTo(b.Id);
    }
}
