namespace MediaShelf.Data;

/// <summary>曲の長さ（音声の画面の一覧に出す）。読み直せば作れるので、索引の DB に置く。</summary>
public sealed partial class IndexStore
{
    private const string LengthTables = "CREATE TABLE IF NOT EXISTS media_length (path_key TEXT PRIMARY KEY, size INTEGER NOT NULL, seconds REAL NOT NULL);";

    /// <summary>覚えている長さ（読めなかったものは 0）。大きさの変わったものは出さない。</summary>
    public IReadOnlyDictionary<string, double> GetLengths(IReadOnlyCollection<(string Key, long Size)> files)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT size, seconds FROM media_length WHERE path_key = $key;", ("$key", ""));
        var found = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, size) in files)
        {
            command.Parameters["$key"].Value = key;
            using var reader = command.ExecuteReader();
            if (reader.Read() && reader.GetInt64(0) == size)
                found[key] = reader.GetDouble(1);
        }
        return found;
    }

    public void SaveLengths(IReadOnlyCollection<(string Key, long Size, double Seconds)> files)
    {
        if (files.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var (key, size, seconds) in files)
        {
            using var command = Command(connection, transaction, "INSERT OR REPLACE INTO media_length VALUES ($key, $size, $seconds);", ("$key", key), ("$size", size), ("$seconds", seconds));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
