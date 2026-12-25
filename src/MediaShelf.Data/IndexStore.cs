using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>動画の長さ・縦横・ビットレート・形式（Codec は「h264」など）。読めなかった動画は Seconds が 0。</summary>
public sealed record VideoProbe(string Key, long Size, string ModifiedAt, double Seconds, int Width, int Height, long BitRate, string Codec);

/// <summary>動画の Ms ミリ秒のコマのベクトル。使えないコマ（黒・白・取り出せない）は null。</summary>
public sealed record FrameVector(int Ms, float[]? Vector);

/// <summary>
/// 大きい派生データを置く index.db（library.db とは別のファイル）。作り直せるものだけを入れるので、版上げの複製もバックアップもせず、
/// 壊れていたら消して作り直す。
/// </summary>
public sealed partial class IndexStore
{
    public const string FileName = "index.db";

    private const string Tables = """
        CREATE TABLE IF NOT EXISTS video_probe (
            path_key TEXT PRIMARY KEY, size INTEGER NOT NULL, modified_at TEXT NOT NULL, seconds REAL NOT NULL,
            width INTEGER NOT NULL, height INTEGER NOT NULL, bit_rate INTEGER NOT NULL, codec TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS frame_vectors (
            path_key TEXT NOT NULL, ms INTEGER NOT NULL, model TEXT NOT NULL, vector BLOB,
            PRIMARY KEY (path_key, ms));
        """;

    private const int Corrupt = 11, NotADatabase = 26;

    private readonly string _connectionString;

    public IndexStore(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, DefaultTimeout = 30 }.ToString();
        try
        {
            Prepare();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is Corrupt or NotADatabase)
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
                File.Delete(file);
            Prepare();
        }
    }

    private void Prepare()
    {
        using var connection = Open();
        using var command = Command(connection, null, "PRAGMA journal_mode = WAL; " + Tables + DocumentTables + ClipTables + TranscriptTables + LengthTables + TraitTables + "DROP TABLE IF EXISTS photo_facts;"); // photo_facts: 4.4.0 の写真の流れ（削除した）
        command.ExecuteNonQuery();
        // 2026-12-24: 前の版が作った表に、言葉ごとの時刻の列を足す
        using var has = Command(connection, null, "SELECT count(*) FROM pragma_table_info('transcripts') WHERE name = 'words';");
        if (Convert.ToInt32(has.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0)
            return;
        using var add = Command(connection, null, "ALTER TABLE transcripts ADD COLUMN words TEXT;");
        add.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    public IReadOnlyDictionary<string, VideoProbe> GetVideoProbes()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, size, modified_at, seconds, width, height, bit_rate, codec FROM video_probe;");
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, VideoProbe>(StringComparer.Ordinal);
        while (reader.Read())
            found[reader.GetString(0)] = new(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetDouble(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetInt64(6), reader.GetString(7));
        return found;
    }

    /// <summary>調べた動画を覚える（前のコマは、変わる前のファイルのものなので消す）。</summary>
    public void SaveVideoProbe(VideoProbe probe)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        using (var delete = Command(connection, transaction, "DELETE FROM frame_vectors WHERE path_key = $key;", ("$key", probe.Key)))
            delete.ExecuteNonQuery();
        using (var insert = Command(connection, transaction, "INSERT OR REPLACE INTO video_probe VALUES ($key, $size, $at, $seconds, $width, $height, $rate, $codec);",
                   ("$key", probe.Key), ("$size", probe.Size), ("$at", probe.ModifiedAt), ("$seconds", probe.Seconds), ("$width", probe.Width),
                   ("$height", probe.Height), ("$rate", probe.BitRate), ("$codec", probe.Codec)))
            insert.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>覚えているコマの位置（ベクトルは読まない）。</summary>
    public IReadOnlySet<int> GetFrameTimes(string key, string model)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT ms FROM frame_vectors WHERE path_key = $key AND model = $model;", ("$key", key), ("$model", model));
        using var reader = command.ExecuteReader();
        var times = new HashSet<int>();
        while (reader.Read())
            times.Add(reader.GetInt32(0));
        return times;
    }

    public IReadOnlyDictionary<int, float[]?> GetFrames(string key, string model)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT ms, vector FROM frame_vectors WHERE path_key = $key AND model = $model;", ("$key", key), ("$model", model));
        using var reader = command.ExecuteReader();
        var frames = new Dictionary<int, float[]?>();
        while (reader.Read())
            frames[reader.GetInt32(0)] = reader.IsDBNull(1) ? null : Unpack((byte[])reader[1]);
        return frames;
    }

    public void SaveFrames(string key, string model, IReadOnlyCollection<FrameVector> frames)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var frame in frames)
        {
            using var command = Command(connection, transaction, "INSERT OR REPLACE INTO frame_vectors VALUES ($key, $ms, $model, $vector);",
                ("$key", key), ("$ms", frame.Ms), ("$model", model), ("$vector", frame.Vector is { } v ? Pack(v) : null));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>なくなった動画の分を消す。</summary>
    public void ForgetVideos(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var key in keys)
        {
            using var command = Command(connection, transaction, "DELETE FROM frame_vectors WHERE path_key = $key; DELETE FROM video_probe WHERE path_key = $key;", ("$key", key));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>1 つの数を 1 バイトに詰める（1 本で百枚を超えるので。先頭の 4 バイトは倍率）。一致度のずれは 1% に満たない。</summary>
    public static byte[] Pack(float[] vector)
    {
        var scale = Math.Max(vector.Max(Math.Abs), 1e-9f) / 127;
        var bytes = new byte[4 + vector.Length];
        BitConverter.TryWriteBytes(bytes, scale);
        for (var i = 0; i < vector.Length; i++)
            bytes[4 + i] = (byte)(sbyte)MathF.Round(vector[i] / scale);
        return bytes;
    }

    public static float[] Unpack(byte[] bytes)
    {
        var scale = BitConverter.ToSingle(bytes, 0);
        var vector = new float[bytes.Length - 4];
        for (var i = 0; i < vector.Length; i++)
            vector[i] = (sbyte)bytes[4 + i] * scale;
        // 丸めで長さが 1 からずれた分を戻す（同じコマどうしが 100% になるように）
        var length = MathF.Sqrt(vector.Sum(v => v * v));
        if (length > 0)
            for (var i = 0; i < vector.Length; i++)
                vector[i] /= length;
        return vector;
    }
}
