using System.Globalization;

namespace MediaShelf.Data;

/// <summary>カメラで撮ったものかを調べた画像・動画。撮ったものでなければ IsCamera が false（変わるまで調べ直さない）。</summary>
/// <param name="Taken">撮影日時（撮った所の時計のまま）。</param>
public sealed record PhotoFact(string Key, long Size, string ModifiedAt, bool IsCamera, DateTime? Taken, double? Latitude, double? Longitude);

/// <summary>写真の流れと地図のための、撮影日時と場所。</summary>
public sealed partial class IndexStore
{
    private const string PhotoTables = """
        CREATE TABLE IF NOT EXISTS photo_facts (
            path_key TEXT PRIMARY KEY, size INTEGER NOT NULL, modified_at TEXT NOT NULL, camera INTEGER NOT NULL, taken TEXT, lat REAL, lon REAL);
        """;

    /// <summary>調べたファイルの大きさと更新日時。</summary>
    public IReadOnlyDictionary<string, (long Size, string ModifiedAt)> GetPhotoStamps()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, size, modified_at FROM photo_facts;");
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        while (reader.Read())
            found[reader.GetString(0)] = (reader.GetInt64(1), reader.GetString(2));
        return found;
    }

    /// <summary>カメラで撮ったもの（パスの鍵 → 撮影日時と場所）。</summary>
    public IReadOnlyDictionary<string, PhotoFact> GetPhotos()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, size, modified_at, taken, lat, lon FROM photo_facts WHERE camera = 1;");
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, PhotoFact>(StringComparer.Ordinal);
        while (reader.Read())
            found[reader.GetString(0)] = new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), true,
                reader.IsDBNull(3) ? null : DateTime.ParseExact(reader.GetString(3), "s", CultureInfo.InvariantCulture),
                reader.IsDBNull(4) ? null : reader.GetDouble(4), reader.IsDBNull(5) ? null : reader.GetDouble(5));
        return found;
    }

    public void SavePhotos(IReadOnlyCollection<PhotoFact> photos)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var p in photos)
        {
            using var command = Command(connection, transaction, "INSERT OR REPLACE INTO photo_facts VALUES ($key, $size, $at, $camera, $taken, $lat, $lon);",
                ("$key", p.Key), ("$size", p.Size), ("$at", p.ModifiedAt), ("$camera", p.IsCamera ? 1 : 0), ("$taken", p.Taken?.ToString("s", CultureInfo.InvariantCulture)),
                ("$lat", p.Latitude), ("$lon", p.Longitude));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void ForgetPhotos(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var key in keys)
        {
            using var command = Command(connection, transaction, "DELETE FROM photo_facts WHERE path_key = $key;", ("$key", key));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
