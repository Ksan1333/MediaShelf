using MediaShelf.Core.Catalog;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>書類を読んだ結果。</summary>
public enum TextState
{
    Done,

    /// <summary>壊れている・保護されているなどで読めなかった（ファイルが変わるまで読み直さない）。</summary>
    Unreadable,
}

/// <summary>中身を読んだ書類。ModifiedAt と Size が今のファイルと違えば読み直す。</summary>
public sealed record IndexedText(string Key, string Path, long Size, string ModifiedAt, TextState State);

/// <summary>中身の文字が合ったファイル。Place は最初に合ったページ（動画はミリ秒）、Count は合った所の数。</summary>
public sealed record TextHit(string Key, string Path, long Id, int Place, int Count);

/// <summary>中身の文字の索引（書類と、動画で話している言葉）。</summary>
public sealed partial class IndexStore
{
    // doc_text の rowid が doc_page の id。trigram は 3 文字以上の言葉で効く
    private const string DocumentTables = """
        CREATE TABLE IF NOT EXISTS text_index_state (
            path_key TEXT PRIMARY KEY, path TEXT NOT NULL, size INTEGER NOT NULL, modified_at TEXT NOT NULL, state TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS doc_page (
            id INTEGER PRIMARY KEY, path_key TEXT NOT NULL REFERENCES text_index_state(path_key), place INTEGER NOT NULL);
        CREATE INDEX IF NOT EXISTS ix_doc_page_path ON doc_page (path_key);
        CREATE VIRTUAL TABLE IF NOT EXISTS doc_text USING fts5(text, tokenize = 'trigram');
        """;

    private const string ForgetText = """
        DELETE FROM doc_text WHERE rowid IN (SELECT id FROM doc_page WHERE path_key = $key);
        DELETE FROM doc_page WHERE path_key = $key;
        DELETE FROM text_index_state WHERE path_key = $key;
        """;

    public IReadOnlyDictionary<string, IndexedText> GetIndexedTexts()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, path, size, modified_at, state FROM text_index_state;");
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, IndexedText>(StringComparer.Ordinal);
        while (reader.Read())
            found[reader.GetString(0)] = new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), Enum.Parse<TextState>(reader.GetString(4)));
        return found;
    }

    /// <summary>1 つのファイルの文字を入れ替える。</summary>
    public void SaveText(IndexedText file, IEnumerable<(int Place, string Text)> pages)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var forget = Command(connection, transaction, ForgetText, ("$key", file.Key)))
            forget.ExecuteNonQuery();
        using (var insert = Command(connection, transaction, "INSERT INTO text_index_state VALUES ($key, $path, $size, $at, $state);",
                   ("$key", file.Key), ("$path", file.Path), ("$size", file.Size), ("$at", file.ModifiedAt), ("$state", file.State.ToString())))
            insert.ExecuteNonQuery();
        using var page = Command(connection, transaction, """
            INSERT INTO doc_page (path_key, place) VALUES ($key, $place);
            INSERT INTO doc_text (rowid, text) VALUES (last_insert_rowid(), $text);
            """, ("$key", file.Key), ("$place", 0), ("$text", ""));
        foreach (var (place, text) in pages)
        {
            var clean = ContentSearch.Clean(text);
            if (clean.Length == 0)
                continue;
            (page.Parameters["$place"].Value, page.Parameters["$text"].Value) = (place, clean);
            page.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>なくなった・対象から外したファイルの分を消す。</summary>
    public void ForgetTexts(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var key in keys)
        {
            using var command = Command(connection, transaction, ForgetText, ("$key", key));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>言葉が全部入っているページのあるファイル（合った所の多い順）。言葉は <see cref="ContentSearch.Terms"/> で分けたもの。</summary>
    public IReadOnlyList<TextHit> SearchText(IReadOnlyList<string> terms)
    {
        if (terms.Count == 0)
            return [];
        using var connection = Open();
        // 1・2 文字の言葉は索引に載らないので、文字を順に見る
        var words = terms.Where(t => t.EnumerateRunes().Count() >= 3).ToList();
        var shorts = terms.Except(words).ToList();
        var conditions = shorts.Select((_, i) => $"doc_text.text LIKE $s{i} ESCAPE '\\'").ToList();
        if (words.Count > 0)
            conditions.Insert(0, "doc_text MATCH $words");
        using var command = Command(connection, null, $"""
            SELECT s.path_key, s.path, p.id, MIN(p.place), COUNT(*) AS hits
            FROM doc_text JOIN doc_page p ON p.id = doc_text.rowid JOIN text_index_state s ON s.path_key = p.path_key
            WHERE {string.Join(" AND ", conditions)} GROUP BY s.path_key ORDER BY hits DESC, s.path_key;
            """, [.. shorts.Select((t, i) => ($"$s{i}", (object?)$"%{t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%"))]);
        if (words.Count > 0)
            command.Parameters.AddWithValue("$words", string.Join(" AND ", words.Select(w => $"\"{w.Replace("\"", "\"\"")}\"")));
        using var reader = command.ExecuteReader();
        var hits = new List<TextHit>();
        while (reader.Read())
            hits.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt32(3), reader.GetInt32(4)));
        return hits;
    }

    public int CountTexts()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT COUNT(*) FROM text_index_state WHERE state = $done;", ("$done", nameof(TextState.Done)));
        return Convert.ToInt32(command.ExecuteScalar());
    }

    /// <summary>そのページの文字（抜き出しに使う。見せる分だけ読む）。</summary>
    public string? GetText(long id)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT text FROM doc_text WHERE rowid = $id;", ("$id", id));
        return command.ExecuteScalar() as string;
    }
}
