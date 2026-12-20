using System.Globalization;
using System.Text.Json;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>おすすめ（docs/design/features/recommend.md）: 開いた記録を読む・「これを出さない」・その日の並び。</summary>
public sealed partial class CatalogStore
{
    /// <summary>開いたことのある作品。続きからの位置と、見た記録（画像はこちらだけ）の新しいほうの日時。</summary>
    public IReadOnlyDictionary<string, OpenedWork> GetOpened()
    {
        using var connection = database.Open();
        var opened = new Dictionary<string, OpenedWork>(StringComparer.Ordinal);
        using (var command = Command(connection, null, "SELECT work_id, page, position_ms, updated_at FROM work_progress;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
                opened[reader.GetString(0)] = new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), ParseUtc(reader.GetString(3)));
        }
        // MAX(id) の行の値が取れる（SQLite の決まり）
        using (var command = Command(connection, null, "SELECT work_id, started_at, finished, MAX(id) FROM view_events GROUP BY work_id;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var (id, at, finished) = (reader.GetString(0), ParseUtc(reader.GetString(1)), reader.GetBoolean(2));
                opened[id] = opened.TryGetValue(id, out var known) ? known with { OpenedUtc = known.OpenedUtc > at ? known.OpenedUtc : at, Finished = finished } : new(id, null, null, at, finished);
            }
        }
        return opened;
    }

    /// <summary>鍵付きのコレクションに手で入れた作品と、条件で作った鍵付きのコレクションの条件。opened（鍵を開けているもの）は除く。</summary>
    public (IReadOnlySet<string> Works, IReadOnlyList<CollectionRule> Rules) GetLocked(IReadOnlySet<string>? opened = null)
    {
        using var connection = database.Open();
        var works = new HashSet<string>(StringComparer.Ordinal);
        var rules = new List<CollectionRule>();
        using var command = Command(connection, null, """
            SELECT c.id, i.work_id, NULL FROM collection_items i JOIN collections c ON c.id = i.collection_id WHERE c.lock_hash IS NOT NULL AND i.work_id IS NOT NULL
            UNION ALL SELECT id, NULL, rule_json FROM collections WHERE lock_hash IS NOT NULL AND rule_json IS NOT NULL;
            """);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (opened?.Contains(reader.GetString(0)) == true)
                continue;
            if (TextOrNull(reader, 1) is { } work)
                works.Add(work);
            else if (JsonSerializer.Deserialize<CollectionRule>(reader.GetString(2)) is { } rule)
                rules.Add(rule);
        }
        return (works, rules);
    }

    /// <summary>コレクションに入れた、ライブラリの外のファイル（ボリューム GUID とマウント先からのパス）。lockedOnly なら鍵付きのもので、opened は除く。</summary>
    public IReadOnlyList<(string VolumeGuid, string Path)> GetCollectedPaths(bool lockedOnly, IReadOnlySet<string>? opened = null)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, $"""
            SELECT i.collection_id, i.volume_guid, i.path FROM collection_items i JOIN collections c ON c.id = i.collection_id
            WHERE i.path IS NOT NULL{(lockedOnly ? " AND c.lock_hash IS NOT NULL" : "")};
            """);
        using var reader = command.ExecuteReader();
        var paths = new List<(string, string)>();
        while (reader.Read())
            if (!lockedOnly || opened?.Contains(reader.GetString(0)) != true)
                paths.Add((TextOrNull(reader, 1) ?? "", reader.GetString(2)));
        return paths;
    }

    /// <summary>画像と、いろいろなものの入った投稿の作品に入っている画像のファイル。</summary>
    public IEnumerable<(string RootId, string RelativePath, long Size, string ModifiedAt)> GetPictureFiles()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT DISTINCT a.root_id, a.relative_path, a.size_bytes, a.modified_at
            FROM assets a JOIN work_assets wa ON wa.asset_id = a.id JOIN works w ON w.id = wa.work_id
            WHERE wa.role = $role AND w.kind IN ($image, $mixed) AND a.availability = 'online' ORDER BY a.root_id, a.path_key;
            """);
        command.Parameters.AddWithValue("$role", EnumText.ToText(AssetRole.Image));
        command.Parameters.AddWithValue("$image", EnumText.ToText(MediaKind.Image));
        command.Parameters.AddWithValue("$mixed", EnumText.ToText(MediaKind.Mixed));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3));
    }

    /// <summary>1 つのファイルの作品のファイル（種類ごと。つながっているものだけ）。</summary>
    public IEnumerable<(string RootId, string RelativePath, long Size, string ModifiedAt)> GetSingleFiles(MediaKind first, MediaKind second)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT DISTINCT a.root_id, a.relative_path, a.size_bytes, a.modified_at
            FROM works w JOIN work_assets wa ON wa.work_id = w.id JOIN assets a ON a.id = wa.asset_id
            WHERE w.unit = $unit AND w.kind IN ($first, $second) AND a.availability = 'online' ORDER BY a.root_id, a.path_key;
            """);
        command.Parameters.AddWithValue("$unit", EnumText.ToText(WorkUnit.File));
        command.Parameters.AddWithValue("$first", EnumText.ToText(first));
        command.Parameters.AddWithValue("$second", EnumText.ToText(second));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3));
    }

    /// <summary>1 つのファイルの作品（見つかるもの）の ID と場所だけ。作品の中身は読まない。</summary>
    public IEnumerable<(string Id, string RootId, string SourcePath)> GetFileWorks(MediaKind first, MediaKind second)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id, root_id, source_path FROM works WHERE unit = $unit AND kind IN ($first, $second) AND availability = 'online';");
        command.Parameters.AddWithValue("$unit", EnumText.ToText(WorkUnit.File));
        command.Parameters.AddWithValue("$first", EnumText.ToText(first));
        command.Parameters.AddWithValue("$second", EnumText.ToText(second));
        using var reader = command.ExecuteReader();
        while (reader.Read())
            yield return (reader.GetString(0), reader.GetString(1), reader.GetString(2));
    }

    public IReadOnlySet<string> GetHiddenRecommendations()
    {
        using var connection = database.Open();
        return ReadIds(connection, "SELECT work_id FROM recommend_hidden;");
    }

    /// <summary>「これを出さない」・それを戻す。</summary>
    public void HideRecommendations(IReadOnlyCollection<string> workIds, bool hide)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, hide
            ? "INSERT OR IGNORE INTO recommend_hidden (work_id, hidden_at) SELECT $id, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id);"
            : "DELETE FROM recommend_hidden WHERE work_id = $id;");
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>その日に決めた並び（段の名前 → 作品）。まだ決めていなければ null。</summary>
    public IReadOnlyDictionary<string, List<string>>? GetRecommendDay(DateOnly day)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT shelf, work_id FROM recommend_day WHERE day = $day ORDER BY shelf, position;");
        command.Parameters.AddWithValue("$day", day.ToString(DayFormat, CultureInfo.InvariantCulture));
        using var reader = command.ExecuteReader();
        Dictionary<string, List<string>>? shelves = null;
        while (reader.Read())
        {
            shelves ??= new(StringComparer.Ordinal);
            if (!shelves.TryGetValue(reader.GetString(0), out var ids))
                shelves[reader.GetString(0)] = ids = [];
            ids.Add(reader.GetString(1));
        }
        return shelves;
    }

    /// <summary>その日の並びを覚える（前の日の分は消す）。</summary>
    public void SaveRecommendDay(DateOnly day, IReadOnlyDictionary<string, List<string>> shelves)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, "DELETE FROM recommend_day;"))
            clear.ExecuteNonQuery();
        using var insert = Command(connection, transaction, "INSERT INTO recommend_day (day, shelf, position, work_id) SELECT $day, $shelf, $position, $id WHERE EXISTS (SELECT 1 FROM works WHERE id = $id);");
        insert.Parameters.AddWithValue("$day", day.ToString(DayFormat, CultureInfo.InvariantCulture));
        var (pShelf, pPosition, pId) = (insert.Parameters.Add("$shelf", SqliteType.Text), insert.Parameters.Add("$position", SqliteType.Integer), insert.Parameters.Add("$id", SqliteType.Text));
        foreach (var (shelf, ids) in shelves)
        {
            for (var i = 0; i < ids.Count; i++)
            {
                (pShelf.Value, pPosition.Value, pId.Value) = (shelf, i, ids[i]);
                insert.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    private static HashSet<string> ReadIds(SqliteConnection connection, string sql)
    {
        using var command = Command(connection, null, sql);
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }
}
