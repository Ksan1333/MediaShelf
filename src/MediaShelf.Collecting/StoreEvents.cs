using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

/// <summary>作者が出る（出た）催しの 1 つ。</summary>
/// <param name="IsWrong">「この人ではない」と外したもの（一覧を取り直しても、結び付け直さない）。</param>
public sealed record EventLink(string Event, long CreatorId, ComikeCircle Circle, EventMatchKind How, DateTimeOffset LinkedAt, bool IsWrong = false);

public sealed partial class Store
{
    const string EventSchema = """
        CREATE TABLE IF NOT EXISTS event_circle(
            event TEXT NOT NULL, circle_id INTEGER NOT NULL,
            creator_id INTEGER NOT NULL REFERENCES creator(id) ON DELETE CASCADE,
            how INTEGER NOT NULL, wrong INTEGER NOT NULL DEFAULT 0, linked_at TEXT NOT NULL, data TEXT NOT NULL,
            PRIMARY KEY(event, circle_id, creator_id));
        CREATE INDEX IF NOT EXISTS event_circle_creator ON event_circle(creator_id);
        """;

    /// <summary>
    /// その回に出る作者を覚え直す。一覧から消えたサークル（取りやめ）は外し、「この人ではない」としたものはそのまま残す。
    /// 新しく見つけた作者には回のタグを付ける（2 日とも出る人には、両方の日。あとで外したタグを、付け直すことはない）。新しく見つけたものを返す。
    /// </summary>
    public List<EventLink> SaveEventLinks(string eventId, IReadOnlyList<EventMatch> matches, Func<ComikeCircle, IEnumerable<string>> tagsOf)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var before = ReadEventLinks(c, "WHERE event=$e", ("$e", eventId)).ToDictionary(l => (l.Circle.Id, l.CreatorId));
        var alive = new HashSet<long>();
        using (var cmd = Cmd(c, "SELECT id FROM creator"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) alive.Add(r.GetInt64(0));
        var tagged = before.Values.GroupBy(l => l.CreatorId).ToDictionary(g => g.Key, g => g.SelectMany(l => tagsOf(l.Circle)).ToHashSet(StringComparer.OrdinalIgnoreCase));
        var fresh = new List<EventLink>();
        var keep = new HashSet<(long, long)>();
        foreach (var match in matches.Where(m => alive.Contains(m.CreatorId)))
        {
            if (!keep.Add((match.Circle.Id, match.CreatorId))) continue;
            var data = JsonSerializer.Serialize(match.Circle);
            if (before.TryGetValue((match.Circle.Id, match.CreatorId), out var old))
            {
                if (old.How != match.How || JsonSerializer.Serialize(old.Circle) != data)
                    Exec(c, "UPDATE event_circle SET how=$h, data=$d WHERE event=$e AND circle_id=$i AND creator_id=$c",
                        ("$h", (int)match.How), ("$d", data), ("$e", eventId), ("$i", match.Circle.Id), ("$c", match.CreatorId));
                continue;
            }
            Exec(c, "INSERT INTO event_circle(event, circle_id, creator_id, how, linked_at, data) VALUES($e, $i, $c, $h, $now, $d)",
                ("$e", eventId), ("$i", match.Circle.Id), ("$c", match.CreatorId), ("$h", (int)match.How), ("$now", Iso(Now)), ("$d", data));
            var had = tagged.TryGetValue(match.CreatorId, out var tags) ? tags : tagged[match.CreatorId] = new(StringComparer.OrdinalIgnoreCase);
            AddTags(c, match.CreatorId, tagsOf(match.Circle).Where(had.Add).ToList());
            fresh.Add(new(eventId, match.CreatorId, match.Circle, match.How, Now));
        }
        foreach (var gone in before.Values.Where(l => !l.IsWrong && !keep.Contains((l.Circle.Id, l.CreatorId))))
            Exec(c, "DELETE FROM event_circle WHERE event=$e AND circle_id=$i AND creator_id=$c", ("$e", eventId), ("$i", gone.Circle.Id), ("$c", gone.CreatorId));
        tx.Commit();
        return fresh;
    }

    /// <summary>作者が出る催し（「この人ではない」としたものは含めない）。</summary>
    public List<EventLink> GetEventLinks()
    {
        using var c = Open();
        return ReadEventLinks(c, "WHERE wrong=0");
    }

    /// <summary>その回で「この人ではない」としたもの（サークルの番号と、作者の ID）。</summary>
    public HashSet<(long CircleId, long CreatorId)> GetWrongEventLinks(string eventId)
    {
        using var c = Open();
        return [.. ReadEventLinks(c, "WHERE event=$e AND wrong=1", ("$e", eventId)).Select(l => (l.Circle.Id, l.CreatorId))];
    }

    /// <summary>「この人ではない」（結び付けを外し、付けた回のタグも外す）。</summary>
    public void RejectEventLink(EventLink link, IEnumerable<string> tags)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "UPDATE event_circle SET wrong=1 WHERE event=$e AND circle_id=$i AND creator_id=$c", ("$e", link.Event), ("$i", link.Circle.Id), ("$c", link.CreatorId));
        if (Scalar(c, "SELECT 1 FROM event_circle WHERE event=$e AND creator_id=$c AND wrong=0", ("$e", link.Event), ("$c", link.CreatorId)) is null)
            foreach (var tag in tags)
                Exec(c, "DELETE FROM creator_tag WHERE creator_id=$c AND tag=$t COLLATE NOCASE", ("$c", link.CreatorId), ("$t", tag));
        tx.Commit();
    }

    /// <summary>その回の結び付けをすべて消す（手で足した催しを消したとき。作者に付けたタグは残す）。</summary>
    public void DeleteEvent(string eventId)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Exec(c, "DELETE FROM event_circle WHERE event=$e", ("$e", eventId));
        Exec(c, "DELETE FROM comike_circle WHERE event=$e", ("$e", eventId));
        tx.Commit();
    }

    static List<EventLink> ReadEventLinks(SqliteConnection c, string where, params (string, object?)[] args)
    {
        using var cmd = Cmd(c, $"SELECT event, creator_id, data, how, linked_at, wrong FROM event_circle {where}", args);
        using var r = cmd.ExecuteReader();
        var list = new List<EventLink>();
        while (r.Read())
            if (JsonSerializer.Deserialize<ComikeCircle>(r.GetString(2)) is { } circle)
                list.Add(new(r.GetString(0), r.GetInt64(1), circle, (EventMatchKind)r.GetInt32(3), Dto(r, 4) ?? DateTimeOffset.MinValue, r.GetInt32(5) != 0));
        return list;
    }
}
