using MediaShelf.Core.Catalog;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>壊れたファイルの見張り（docs/design/features/integrity.md）。重複探しと同じ content_hashes の行を使う。</summary>
public sealed partial class CatalogStore
{
    private const string WatchColumns = "path, size_bytes, modified_at, full_hash, state, checked_at, ok_at, detail, copy_path";

    private static WatchedFile ReadWatched(SqliteDataReader reader) => new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetString(4) switch { "ok" => WatchState.Ok, "broken" => WatchState.Broken, _ => WatchState.Unreadable }, ParseUtc(reader.GetString(5)),
        reader.IsDBNull(6) ? null : ParseUtc(reader.GetString(6)), reader.IsDBNull(7) ? null : reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8));

    /// <summary>見張りで読んだことのあるファイル（キーはパスを大文字にしたもの）。</summary>
    public IReadOnlyDictionary<string, WatchedFile> GetWatchedFiles() =>
        QueryWatched("state IS NOT NULL", null).ToDictionary(f => f.Key, StringComparer.Ordinal);

    /// <summary>壊れた疑い・読めないファイル（場所の順）。</summary>
    public IReadOnlyList<WatchedFile> GetWatchProblems() => QueryWatched("state IN ('broken', 'unreadable') ORDER BY path_key", null);

    public WatchedFile? GetWatchedFile(string path) => QueryWatched("state IS NOT NULL AND path_key = $key", path.ToUpperInvariant()).FirstOrDefault();

    /// <summary>全体の指紋を取ってあるファイルの記録（見張りか、重複を探したときのもの）。</summary>
    public StoredContentHash? GetFullHash(string path)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT size_bytes, modified_at, full_hash FROM content_hashes WHERE path_key = $key AND full_hash IS NOT NULL;");
        command.Parameters.AddWithValue("$key", path.ToUpperInvariant());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new StoredContentHash(path.ToUpperInvariant(), reader.GetInt64(0), reader.GetString(1), null, reader.GetString(2)) : null;
    }

    private List<WatchedFile> QueryWatched(string where, string? key)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, $"SELECT {WatchColumns} FROM content_hashes WHERE path IS NOT NULL AND checked_at IS NOT NULL AND {where};");
        if (key is not null)
            command.Parameters.AddWithValue("$key", key);
        using var reader = command.ExecuteReader();
        var files = new List<WatchedFile>();
        while (reader.Read())
            files.Add(ReadWatched(reader));
        return files;
    }

    /// <summary>見張りで読んだファイルの数と、壊れた疑い・読めないものの数。</summary>
    public (int Checked, int Broken, int Unreadable) CountWatched()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT COUNT(*), COALESCE(SUM(state = 'broken'), 0), COALESCE(SUM(state = 'unreadable'), 0) FROM content_hashes WHERE state IS NOT NULL;");
        using var reader = command.ExecuteReader();
        reader.Read();
        return (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    public void SaveWatchedFiles(IReadOnlyCollection<WatchedFile> files)
    {
        if (files.Count == 0)
            return;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        // 先頭と末尾の要約は重複探しのもの。大きさか更新日時が変わっていたら、もう使えない
        using var command = Command(connection, transaction, """
            INSERT INTO content_hashes (path_key, size_bytes, modified_at, full_hash, path, state, checked_at, ok_at, detail, copy_path)
            VALUES ($key, $size, $modified, $full, $path, $state, $checked, $ok, $detail, $copy)
            ON CONFLICT (path_key) DO UPDATE SET
                quick_hash = CASE WHEN size_bytes = excluded.size_bytes AND modified_at = excluded.modified_at THEN quick_hash END,
                size_bytes = excluded.size_bytes, modified_at = excluded.modified_at, full_hash = excluded.full_hash, path = excluded.path,
                state = excluded.state, checked_at = excluded.checked_at, ok_at = excluded.ok_at, detail = excluded.detail, copy_path = excluded.copy_path;
            """);
        var names = new[] { "$key", "$size", "$modified", "$full", "$path", "$state", "$checked", "$ok", "$detail", "$copy" };
        var parameters = names.Select(n => command.Parameters.Add(new SqliteParameter(n, null))).ToList();
        foreach (var file in files)
        {
            object?[] values =
            [
                file.Key, file.Size, file.ModifiedAt, file.Full, file.Path, file.State switch { WatchState.Ok => "ok", WatchState.Broken => "broken", _ => "unreadable" },
                Utc(file.CheckedAtUtc), file.OkAtUtc is { } ok ? Utc(ok) : null, file.Detail, file.CopyPath,
            ];
            for (var i = 0; i < values.Length; i++)
                parameters[i].Value = values[i] ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// アプリの中で移した・名前を変えたファイル（フォルダーなら中のものも）の記録を、新しい場所へ付け替える。画像のベクトルも同じ。
    /// 移した先に前の記録があれば、置き換える。
    /// </summary>
    public void RelocateContentHashes(IReadOnlyCollection<(string From, string To)> moves)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (from, to) in moves)
        {
            var (fromKey, toKey) = (from.ToUpperInvariant(), to.ToUpperInvariant());
            foreach (var table in new[] { "content_hashes", "image_vectors" })
            {
                // '\' の次の文字は ']' なので、フォルダーの中は from\ 以上 from] 未満
                var path = table == "content_hashes" ? ", path = $to || substr(path, $length + 1)" : ""; // path が NULL なら NULL のまま
                using var command = Command(connection, transaction, $"""
                    UPDATE OR REPLACE {table} SET path_key = $toKey || substr(path_key, $length + 1){path}
                    WHERE path_key = $fromKey OR (path_key >= $fromKey || '\' AND path_key < $fromKey || ']');
                    """);
                command.Parameters.AddWithValue("$fromKey", fromKey);
                command.Parameters.AddWithValue("$toKey", toKey);
                command.Parameters.AddWithValue("$length", fromKey.Length);
                if (path.Length > 0)
                    command.Parameters.AddWithValue("$to", to);
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }
}
