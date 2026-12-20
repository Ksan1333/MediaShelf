using System.Globalization;
using System.Text.Json;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>見た・読んだ記録の集計（docs/design/features/stats.md）。表は作らず、そのつど数える。</summary>
public sealed partial class CatalogStore
{
    // json_each は、鍵付きのコレクションの作品の ID
    private const string StatsRange = "v.started_at >= $from AND v.started_at < $to AND v.work_id NOT IN (SELECT value FROM json_each($skip))";

    /// <summary>from から to の前の日まで（その土地の日付）の集計。skip の作品は入れない。</summary>
    public ViewStats GetViewStats(DateOnly from, DateOnly to, IReadOnlySet<string> skip)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction(deferred: true); // 数えている間に記録が増えても、数どうしが合うように
        var days = new Dictionary<DateOnly, long>();
        var hours = new long[24];
        var works = new List<(string, long)>();
        using (var command = StatsCommand(connection, transaction, $"SELECT strftime('%Y-%m-%d %H', v.started_at, 'localtime') AS hour, SUM(v.seconds) FROM view_events v WHERE {StatsRange} GROUP BY hour;", from, to, skip))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var (text, seconds) = (reader.GetString(0), reader.GetInt64(1));
                var day = DateOnly.ParseExact(text.AsSpan(0, 10), DayFormat, CultureInfo.InvariantCulture);
                days[day] = days.GetValueOrDefault(day) + seconds;
                hours[int.Parse(text.AsSpan(11), CultureInfo.InvariantCulture)] += seconds;
            }
        using (var command = StatsCommand(connection, transaction, $"SELECT v.work_id, SUM(v.seconds) AS total FROM view_events v WHERE {StatsRange} GROUP BY v.work_id ORDER BY total DESC, v.work_id;", from, to, skip))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                works.Add((reader.GetString(0), reader.GetInt64(1)));
        return new(ReadTotals(connection, transaction, from, to, skip), days, hours, works);
    }

    /// <summary>合計だけ（前の期間と比べる）。</summary>
    public ViewTotals GetViewTotals(DateOnly from, DateOnly to, IReadOnlySet<string> skip)
    {
        using var connection = database.Open();
        return ReadTotals(connection, null, from, to, skip);
    }

    /// <summary>その日に開いた作品（開いた順）。</summary>
    public IReadOnlyList<string> GetWorksViewedOn(DateOnly day, IReadOnlySet<string> skip)
    {
        using var connection = database.Open();
        using var command = StatsCommand(connection, null, $"SELECT v.work_id FROM view_events v WHERE {StatsRange} GROUP BY v.work_id ORDER BY MIN(v.started_at);", day, day.AddDays(1), skip);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>いちばん古い記録の日（「すべて」の始まり）。記録がなければ null。</summary>
    public DateOnly? GetFirstViewDay()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT MIN(started_at) FROM view_events;");
        return command.ExecuteScalar() is string text ? DateOnly.FromDateTime(ParseUtc(text).ToLocalTime()) : null;
    }

    private static ViewTotals ReadTotals(SqliteConnection connection, SqliteTransaction? transaction, DateOnly from, DateOnly to, IReadOnlySet<string> skip)
    {
        using var command = StatsCommand(connection, transaction, $"""
            SELECT COALESCE(SUM(v.seconds) FILTER (WHERE v.kind <> 'Play'), 0),
                   COUNT(*) FILTER (WHERE v.kind = 'Read' AND v.finished),
                   COUNT(DISTINCT v.work_id) FILTER (WHERE v.kind = 'Watch' AND w.kind = $video),
                   COALESCE(SUM(v.seconds) FILTER (WHERE v.kind = 'Play'), 0)
            FROM view_events v JOIN works w ON w.id = v.work_id WHERE {StatsRange};
            """, from, to, skip);
        command.Parameters.AddWithValue("$video", EnumText.ToText(MediaKind.Video));
        using var reader = command.ExecuteReader();
        reader.Read();
        return new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3));
    }

    private static SqliteCommand StatsCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql, DateOnly from, DateOnly to, IReadOnlySet<string> skip)
    {
        var command = Command(connection, transaction, sql);
        command.Parameters.AddWithValue("$from", StartOf(from));
        command.Parameters.AddWithValue("$to", StartOf(to));
        command.Parameters.AddWithValue("$skip", JsonSerializer.Serialize(skip));
        return command;
    }

    private static string StartOf(DateOnly day) => Utc(DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Local));
}
