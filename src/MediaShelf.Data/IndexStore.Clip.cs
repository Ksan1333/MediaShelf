namespace MediaShelf.Data;

/// <summary>意味で探すためのベクトルを作った画像。Vector が null なら、読めなかった画像（変わるまで作り直さない）。</summary>
public sealed record ClipVector(string Key, long Size, string ModifiedAt, float[]? Vector);

/// <summary>意味で探すための画像のベクトル（重複を探す <c>image_vectors</c>・<c>frame_vectors</c> とは別のモデル）。</summary>
public sealed partial class IndexStore
{
    private const string ClipTables = """
        CREATE TABLE IF NOT EXISTS clip_vectors (
            path_key TEXT PRIMARY KEY, size INTEGER NOT NULL, modified_at TEXT NOT NULL, model TEXT NOT NULL, vector BLOB);
        """;

    /// <summary>覚えている画像の大きさと更新日時（ベクトルは読まない）。</summary>
    public IReadOnlyDictionary<string, (long Size, string ModifiedAt)> GetClipStamps(string model)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, size, modified_at FROM clip_vectors WHERE model = $model;", ("$model", model));
        using var reader = command.ExecuteReader();
        var found = new Dictionary<string, (long, string)>(StringComparer.Ordinal);
        while (reader.Read())
            found[reader.GetString(0)] = (reader.GetInt64(1), reader.GetString(2));
        return found;
    }

    public int CountClipVectors()
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT COUNT(*) FROM clip_vectors WHERE vector IS NOT NULL;");
        return Convert.ToInt32(command.ExecuteScalar());
    }

    public void SaveClipVectors(string model, IReadOnlyCollection<ClipVector> vectors)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var v in vectors)
        {
            using var command = Command(connection, transaction, "INSERT OR REPLACE INTO clip_vectors VALUES ($key, $size, $at, $model, $vector);",
                ("$key", v.Key), ("$size", v.Size), ("$at", v.ModifiedAt), ("$model", model), ("$vector", v.Vector is { } vector ? Pack(vector) : null));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void ForgetClipVectors(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0)
            return;
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        foreach (var key in keys)
        {
            using var command = Command(connection, transaction, "DELETE FROM clip_vectors WHERE path_key = $key;", ("$key", key));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>query に近い順の画像。全部を順に比べる（覚えておかないので、使わない間はメモリを取らない）。</summary>
    /// <param name="accept">出してよい画像か（鍵付きのコレクション・一覧にないものを除く）。</param>
    public IReadOnlyList<(string Key, float Score)> SearchClip(string model, float[] query, int most, Func<string, bool> accept)
    {
        using var connection = Open();
        using var command = Command(connection, null, "SELECT path_key, vector FROM clip_vectors WHERE model = $model AND vector IS NOT NULL;", ("$model", model));
        using var reader = command.ExecuteReader();
        var best = new PriorityQueue<string, float>(); // いちばん低いものが先頭
        while (reader.Read())
        {
            var score = Dot(query, (byte[])reader[1]);
            if (best.Count == most && best.TryPeek(out _, out var lowest) && score <= lowest)
                continue;
            var key = reader.GetString(0);
            if (!accept(key))
                continue;
            if (best.Count == most)
                best.Dequeue();
            best.Enqueue(key, score);
        }
        var found = new List<(string, float)>(best.Count);
        while (best.TryDequeue(out var key, out var score))
            found.Add((key, score));
        found.Reverse();
        return found;
    }

    /// <summary><see cref="Pack"/> したベクトルとの一致度。</summary>
    private static float Dot(float[] query, byte[] packed)
    {
        if (packed.Length != query.Length + 4)
            return float.NegativeInfinity;
        var sum = 0f;
        for (var i = 0; i < query.Length; i++)
            sum += query[i] * (sbyte)packed[i + 4];
        return sum * BitConverter.ToSingle(packed, 0);
    }
}
