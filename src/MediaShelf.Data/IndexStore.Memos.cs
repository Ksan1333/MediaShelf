using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>ファイルのメモについて覚えておくこと（作品ごと）。</summary>
/// <param name="RootId">書いたとき・見たときのルート（別のルートへ移したら書き直す）。</param>
/// <param name="Stamp">書いた中身を縮めたもの（変わったら書き直す）。空なら、見たけれどメモがなかった。</param>
public sealed record MemoMark(string WorkId, string RootId, string Stamp);

public sealed partial class IndexStore
{
    private const string MemoTables = """
        CREATE TABLE IF NOT EXISTS file_memos (
            work_id TEXT PRIMARY KEY, root_id TEXT NOT NULL, stamp TEXT NOT NULL) WITHOUT ROWID;
        """;

    public IReadOnlyDictionary<string, MemoMark> GetMemoMarks()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT work_id, root_id, stamp FROM file_memos;");
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, MemoMark>(StringComparer.Ordinal);
        while (reader.Read())
            found[reader.GetString(0)] = new(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        return found;
    }

    public void SaveMemoMarks(IReadOnlyCollection<MemoMark> marks)
    {
        if (marks.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "INSERT OR REPLACE INTO file_memos VALUES ($work, $root, $stamp);");
        var (work, root, stamp) = (command.Parameters.Add("$work", SqliteType.Text), command.Parameters.Add("$root", SqliteType.Text), command.Parameters.Add("$stamp", SqliteType.Text));
        foreach (var mark in marks)
        {
            (work.Value, root.Value, stamp.Value) = (mark.WorkId, mark.RootId, mark.Stamp);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
