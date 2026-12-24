using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediaShelf.Core.Catalog;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>コレクションと、見た記録（docs/design/features/collections.md・stats.md）。</summary>
public sealed partial class CatalogStore
{
    private const string DayFormat = "yyyy-MM-dd";

    /// <summary>コレクションの一覧（並び順）。条件で作ったものの数は、ここでは数えない（0）。</summary>
    public IReadOnlyList<CollectionSummary> ListCollections()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT c.id, c.name, c.description, c.cover, c.date_from, c.date_to, c.rule_json, c.lock_hash IS NOT NULL,
                   (SELECT COUNT(*) FROM collection_items i WHERE i.collection_id = c.id), c.used_at
            FROM collections c ORDER BY c.position, c.created_at;
            """);
        using var reader = command.ExecuteReader();
        var list = new List<CollectionSummary>();
        while (reader.Read())
        {
            list.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), TextOrNull(reader, 3), Day(reader, 4), Day(reader, 5),
                TextOrNull(reader, 6) is { } rule ? JsonSerializer.Deserialize<CollectionRule>(rule) : null,
                reader.GetBoolean(7), reader.GetInt32(8), ParseUtc(reader.GetString(9))));
        }
        return list;
    }

    public string CreateCollection(string name, CollectionRule? rule = null)
    {
        var id = NewId();
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO collections (id, name, rule_json, position, created_at, used_at)
            VALUES ($id, $name, $rule, (SELECT COALESCE(MAX(position), 0) + 1 FROM collections), $now, $now);
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name.Trim());
        command.Parameters.AddWithValue("$rule", rule is null ? DBNull.Value : JsonSerializer.Serialize(rule));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        return id;
    }

    /// <summary>名前・説明・表紙・期間・条件を書き換える。</summary>
    public void UpdateCollection(string id, string name, string description, string? cover, DateOnly? from, DateOnly? to, CollectionRule? rule)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            UPDATE collections SET name = $name, description = $description, cover = $cover, date_from = $from, date_to = $to, rule_json = $rule WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name.Trim());
        command.Parameters.AddWithValue("$description", description);
        command.Parameters.AddWithValue("$cover", (object?)cover ?? DBNull.Value);
        command.Parameters.AddWithValue("$from", (object?)from?.ToString(DayFormat, CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$to", (object?)to?.ToString(DayFormat, CultureInfo.InvariantCulture) ?? DBNull.Value);
        command.Parameters.AddWithValue("$rule", rule is null ? DBNull.Value : JsonSerializer.Serialize(rule));
        command.ExecuteNonQuery();
    }

    /// <summary>条件のタグの名前を変える（タグの名前の変更・統合。前の名前のままだと、条件に合う作品がなくなり、鍵も外れる）。</summary>
    private static void RenameTagInRules(SqliteConnection connection, SqliteTransaction transaction, string from, string to)
    {
        var key = TagNames.Key(from);
        ChangeRules(connection, transaction, rule => rule.Tags.Any(t => TagNames.Key(t) == key)
            ? rule with { Tags = [.. rule.Tags.Select(t => TagNames.Key(t) == key ? to : t).DistinctBy(TagNames.Key)] } : rule);
    }

    /// <summary>条件の作者に、変わった名前を足す（前の名前のフォルダーが残っていることもあるので、前の名前も残す）。</summary>
    public void AddAuthorToRules(string from, string to)
    {
        var (key, added) = (AuthorFolders.Key(from), AuthorFolders.Key(to));
        ChangeRules(rule => rule.Authors.Any(a => AuthorFolders.Key(a) == key) && !rule.Authors.Any(a => AuthorFolders.Key(a) == added)
            ? rule with { Authors = [.. rule.Authors, to] } : rule);
    }

    /// <summary>条件のメディアを替える（ほかのメディアにまとめた）。</summary>
    public void ReplaceMediaInRules(string fromId, string toId) =>
        ChangeRules(rule => rule.MediaIds.Contains(fromId) ? rule with { MediaIds = [.. rule.MediaIds.Select(id => id == fromId ? toId : id).Distinct()] } : rule);

    private void ChangeRules(Func<CollectionRule, CollectionRule> change)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        ChangeRules(connection, transaction, change);
        transaction.Commit();
    }

    private static void ChangeRules(SqliteConnection connection, SqliteTransaction transaction, Func<CollectionRule, CollectionRule> change)
    {
        var rules = new List<(string Id, CollectionRule Rule)>();
        using (var select = Command(connection, transaction, "SELECT id, rule_json FROM collections WHERE rule_json IS NOT NULL;"))
        using (var reader = select.ExecuteReader())
            while (reader.Read())
                if (JsonSerializer.Deserialize<CollectionRule>(reader.GetString(1)) is { } rule)
                    rules.Add((reader.GetString(0), rule));
        foreach (var (id, rule) in rules)
        {
            var changed = change(rule);
            if (ReferenceEquals(changed, rule))
                continue;
            using var update = Command(connection, transaction, "UPDATE collections SET rule_json = $rule WHERE id = $id;");
            update.Parameters.AddWithValue("$rule", JsonSerializer.Serialize(changed));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }
    }

    private static string TagNameOf(SqliteConnection connection, SqliteTransaction transaction, string tagId)
    {
        using var command = Command(connection, transaction, "SELECT name FROM tags WHERE id = $id;");
        command.Parameters.AddWithValue("$id", tagId);
        return command.ExecuteScalar() as string ?? "";
    }

    /// <summary>コレクションを消す（中の作品・ファイルはそのまま）。</summary>
    public void DeleteCollection(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM collections WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>PIN を伸ばす回数（PBKDF2・SHA-256）。</summary>
    private const int LockRounds = 600_000;

    /// <summary>鍵をかける。PIN そのものは置かず、伸ばしたものだけを置く。</summary>
    public void LockCollection(string id, string pin)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        SetLock(id, salt, Stretch(pin, salt, LockRounds), LockRounds);
    }

    public void RemoveCollectionLock(string id) => SetLock(id, null, null, null);

    private void SetLock(string id, byte[]? salt, byte[]? hash, int? rounds)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE collections SET lock_salt = $salt, lock_hash = $hash, lock_rounds = $rounds WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$salt", (object?)salt ?? DBNull.Value);
        command.Parameters.AddWithValue("$hash", (object?)hash ?? DBNull.Value);
        command.Parameters.AddWithValue("$rounds", (object?)rounds ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>PIN が合うか（鍵をかけていなければ true）。</summary>
    public bool CheckCollectionPin(string id, string pin)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT lock_salt, lock_hash, lock_rounds FROM collections WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return false;
        if (reader.IsDBNull(1))
            return true;
        return !reader.IsDBNull(0) && !reader.IsDBNull(2)
            && CryptographicOperations.FixedTimeEquals((byte[])reader[1], Stretch(pin, (byte[])reader[0], reader.GetInt32(2)));
    }

    private static byte[] Stretch(string pin, byte[] salt, int rounds) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pin.Normalize(NormalizationForm.FormKC)), salt, rounds, HashAlgorithmName.SHA256, 32);

    /// <summary>コレクションの中身（並び順）。null なら全部のコレクションのもの。</summary>
    public IReadOnlyList<CollectionItem> ListCollectionItems(string? collectionId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT id, collection_id, work_id, volume_guid, path, position, note, added_at FROM collection_items
            WHERE $id IS NULL OR collection_id = $id ORDER BY collection_id, position, added_at;
            """);
        command.Parameters.AddWithValue("$id", (object?)collectionId ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var items = new List<CollectionItem>();
        while (reader.Read())
        {
            items.Add(new(reader.GetString(0), reader.GetString(1), TextOrNull(reader, 2), TextOrNull(reader, 3), TextOrNull(reader, 4),
                reader.GetInt32(5), reader.GetString(6), ParseUtc(reader.GetString(7))));
        }
        return items;
    }

    /// <summary>作品を最後に入れる。もう入っているものはそのまま。入れた数を返す。</summary>
    public int AddToCollection(string collectionId, IReadOnlyCollection<string> workIds) =>
        AddItems(collectionId, [.. workIds.Select(id => ((string?)id, (string?)null, (string?)null))]);

    /// <summary>ライブラリの外のファイルを入れる（ボリューム GUID とマウント先からのパス）。</summary>
    public int AddFilesToCollection(string collectionId, IReadOnlyCollection<(string VolumeGuid, string Path)> files) =>
        AddItems(collectionId, [.. files.Select(f => ((string?)null, (string?)f.VolumeGuid, (string?)f.Path))]);

    private int AddItems(string collectionId, IReadOnlyList<(string? WorkId, string? Volume, string? Path)> items)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var insert = Command(connection, transaction, """
            INSERT OR IGNORE INTO collection_items (id, collection_id, work_id, volume_guid, path_key, path, position, added_at)
            SELECT $id, $collection, $work, $volume, $key, $path,
                   (SELECT COALESCE(MAX(position), 0) + 1 FROM collection_items WHERE collection_id = $collection), $now
            WHERE $work IS NULL OR EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pId, pWork, pVolume, pKey, pPath) = (insert.Parameters.Add("$id", SqliteType.Text), insert.Parameters.Add("$work", SqliteType.Text),
            insert.Parameters.Add("$volume", SqliteType.Text), insert.Parameters.Add("$key", SqliteType.Text), insert.Parameters.Add("$path", SqliteType.Text));
        var now = Utc(DateTime.UtcNow);
        insert.Parameters.AddWithValue("$collection", collectionId);
        insert.Parameters.AddWithValue("$now", now);
        var added = 0;
        foreach (var (work, volume, path) in items)
        {
            pId.Value = NewId();
            pWork.Value = (object?)work ?? DBNull.Value;
            pVolume.Value = (object?)volume ?? DBNull.Value;
            pKey.Value = path is null ? DBNull.Value : PathKey(path);
            pPath.Value = (object?)path ?? DBNull.Value;
            added += insert.ExecuteNonQuery();
        }
        using var used = Command(connection, transaction, "UPDATE collections SET used_at = $now WHERE id = $id;");
        used.Parameters.AddWithValue("$now", now);
        used.Parameters.AddWithValue("$id", collectionId);
        used.ExecuteNonQuery();
        transaction.Commit();
        return added;
    }

    /// <summary>消したコレクションを、中身・鍵ごと戻せるように読んでおく。</summary>
    public CollectionBackup? ReadCollection(string id)
    {
        using var connection = database.Open();
        var rows = new List<IReadOnlyList<object>>();
        foreach (var table in new[] { "collections WHERE id", "collection_items WHERE collection_id" })
        {
            using var command = Command(connection, null, $"SELECT * FROM {table} = $id;");
            command.Parameters.AddWithValue("$id", id);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var row = new object[reader.FieldCount];
                reader.GetValues(row);
                rows.Add(row);
            }
        }
        return rows.Count == 0 ? null : new(rows[0], rows[1..]);
    }

    /// <summary>消した・外したものを元に戻す。今あるものは触らず、なくなった作品は飛ばす。</summary>
    public void RestoreCollection(CollectionBackup backup)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        void Insert(string table, IReadOnlyList<object> row, string where = "")
        {
            using var command = Command(connection, transaction, $"INSERT OR IGNORE INTO {table} SELECT {string.Join(", ", row.Select((_, i) => $"$p{i}"))}{where};");
            for (var i = 0; i < row.Count; i++)
                command.Parameters.AddWithValue($"$p{i}", row[i]);
            command.ExecuteNonQuery();
        }
        Insert("collections", backup.Collection);
        foreach (var item in backup.Items)
            Insert("collection_items", item, " WHERE $p2 IS NULL OR EXISTS (SELECT 1 FROM works WHERE id = $p2)");
        transaction.Commit();
    }

    public void RemoveFromCollection(IReadOnlyCollection<string> itemIds) => ForEachItem(itemIds, "DELETE FROM collection_items WHERE id = $id;");

    /// <summary>手で並べた順（先頭から）。</summary>
    public void ReorderCollection(IReadOnlyCollection<string> itemIds) => ForEachItem(itemIds, "UPDATE collection_items SET position = $index WHERE id = $id;");

    public void SetCollectionNote(string itemId, string note) => ForEachItem([itemId], "UPDATE collection_items SET note = $note WHERE id = $id;", note);

    private void ForEachItem(IReadOnlyCollection<string> itemIds, string sql, string? note = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, sql);
        var (pId, pIndex) = (command.Parameters.Add("$id", SqliteType.Text), command.Parameters.Add("$index", SqliteType.Integer));
        command.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        var index = 0;
        foreach (var id in itemIds)
        {
            (pId.Value, pIndex.Value) = (id, ++index);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>コレクションの並び順（先頭から）。</summary>
    public void ReorderCollections(IReadOnlyCollection<string> ids) => ForEachItem(ids, "UPDATE collections SET position = $index WHERE id = $id;");

    /// <summary>見た記録を 1 つ書く。作品が消えていれば何もしない。</summary>
    public void AddViewEvent(ViewEvent view)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO view_events (work_id, started_at, seconds, kind, pages, finished, phone)
            SELECT $work, $started, $seconds, $kind, $pages, $finished, $phone WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        command.Parameters.AddWithValue("$work", view.WorkId);
        command.Parameters.AddWithValue("$started", Utc(view.StartedUtc));
        command.Parameters.AddWithValue("$seconds", Math.Max(0, view.Seconds));
        command.Parameters.AddWithValue("$kind", view.Kind.ToString());
        command.Parameters.AddWithValue("$pages", view.Pages);
        command.Parameters.AddWithValue("$finished", view.Finished);
        command.Parameters.AddWithValue("$phone", view.Phone);
        command.ExecuteNonQuery();
    }

    public int CountViewEvents()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT COUNT(*) FROM view_events;");
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>「記録を消す」。</summary>
    public void ClearViewEvents()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM view_events;");
        command.ExecuteNonQuery();
    }

    private static string? TextOrNull(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static DateOnly? Day(SqliteDataReader reader, int column) =>
        TextOrNull(reader, column) is { } text ? DateOnly.ParseExact(text, DayFormat, CultureInfo.InvariantCulture) : null;
}
