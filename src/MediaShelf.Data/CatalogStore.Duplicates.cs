using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>重複と似た画像を探すための、ファイルの中身の要約と画像のベクトル。</summary>
public sealed partial class CatalogStore
{
    // ---- 重複ファイル（v1.12.0） ----

    /// <summary>読んだ結果をすべて（キーはパスを大文字にしたもの。v31）。</summary>
    public IReadOnlyDictionary<string, StoredContentHash> GetContentHashes()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT path_key, size_bytes, modified_at, quick_hash, full_hash FROM content_hashes;");
        using var reader = command.ExecuteReader();
        var result = new Dictionary<string, StoredContentHash>();
        while (reader.Read())
        {
            result[reader.GetString(0)] = new StoredContentHash(reader.GetString(0), reader.GetInt64(1), reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
        }
        return result;
    }

    /// <summary>
    /// 読んだ結果を覚える。大きさと更新日時が同じ間は、全体の指紋は最初のものを残す（あとで壊れた中身の指紋で上書きすると、見張りが気づけなくなる）。
    /// </summary>
    public void SaveContentHashes(IReadOnlyCollection<StoredContentHash> hashes)
    {
        if (hashes.Count == 0)
            return;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            INSERT INTO content_hashes (path_key, size_bytes, modified_at, quick_hash, full_hash) VALUES ($id, $size, $modified, $quick, $full)
            ON CONFLICT (path_key) DO UPDATE SET size_bytes = excluded.size_bytes, modified_at = excluded.modified_at,
                quick_hash = excluded.quick_hash,
                full_hash = CASE WHEN size_bytes = excluded.size_bytes AND modified_at = excluded.modified_at THEN COALESCE(full_hash, excluded.full_hash) ELSE excluded.full_hash END,
                state = CASE WHEN size_bytes = excluded.size_bytes AND modified_at = excluded.modified_at THEN state END;
            """);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        var pSize = command.Parameters.Add("$size", SqliteType.Integer);
        var pModified = command.Parameters.Add("$modified", SqliteType.Text);
        var pQuick = command.Parameters.Add("$quick", SqliteType.Text);
        var pFull = command.Parameters.Add("$full", SqliteType.Text);
        foreach (var hash in hashes)
        {
            pId.Value = hash.Key;
            pSize.Value = hash.Size;
            pModified.Value = hash.ModifiedAt;
            pQuick.Value = (object?)hash.Quick ?? DBNull.Value;
            pFull.Value = (object?)hash.Full ?? DBNull.Value;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// 覚えた画像のベクトルのうち、keys のもの（2026-11-24。Schema v39。キーはパスを大文字にしたもの）。全部を読んで要るものだけ残す
    /// （探すフォルダーの分だけをメモリに置く）。
    /// </summary>
    public IReadOnlyDictionary<string, StoredImageVector> GetImageVectors(IReadOnlySet<string> keys)
    {
        var result = new Dictionary<string, StoredImageVector>();
        if (keys.Count == 0)
            return result;
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT path_key, size_bytes, modified_at, model, width, height, vector FROM image_vectors;");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (!keys.Contains(key))
                continue;
            result[key] = new StoredImageVector(key, reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetInt32(4), reader.GetInt32(5),
                UnpackVector((byte[])reader.GetValue(6)));
        }
        return result;
    }

    /// <summary>覚えた画像の大きさ（キーはパスを大文字にしたもの）。</summary>
    public IReadOnlyDictionary<string, (long Size, int Width, int Height)> GetImageSizes()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT path_key, size_bytes, width, height FROM image_vectors;");
        using var reader = command.ExecuteReader();
        var sizes = new Dictionary<string, (long, int, int)>(StringComparer.Ordinal);
        while (reader.Read())
            sizes[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt32(2), reader.GetInt32(3));
        return sizes;
    }

    public void SaveImageVectors(IReadOnlyCollection<StoredImageVector> vectors)
    {
        if (vectors.Count == 0)
            return;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            INSERT INTO image_vectors (path_key, size_bytes, modified_at, model, width, height, vector) VALUES ($id, $size, $modified, $model, $width, $height, $vector)
            ON CONFLICT (path_key) DO UPDATE SET size_bytes = excluded.size_bytes, modified_at = excluded.modified_at, model = excluded.model,
                width = excluded.width, height = excluded.height, vector = excluded.vector;
            """);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        var pSize = command.Parameters.Add("$size", SqliteType.Integer);
        var pModified = command.Parameters.Add("$modified", SqliteType.Text);
        var pModel = command.Parameters.Add("$model", SqliteType.Text);
        var pWidth = command.Parameters.Add("$width", SqliteType.Integer);
        var pHeight = command.Parameters.Add("$height", SqliteType.Integer);
        var pVector = command.Parameters.Add("$vector", SqliteType.Blob);
        foreach (var vector in vectors)
        {
            pId.Value = vector.Key;
            pSize.Value = vector.Size;
            pModified.Value = vector.ModifiedAt;
            pModel.Value = vector.Model;
            pWidth.Value = vector.Width;
            pHeight.Value = vector.Height;
            pVector.Value = PackVector(vector.Vector);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>ベクトルを半精度（2 バイト）で詰める（1024 個で 2 KB。一致度の違いは 0.001 より小さい）。</summary>
    public static byte[] PackVector(float[] vector)
    {
        var bytes = new byte[vector.Length * 2];
        for (var i = 0; i < vector.Length; i++)
            BitConverter.TryWriteBytes(bytes.AsSpan(i * 2, 2), (Half)vector[i]);
        return bytes;
    }

    public static float[] UnpackVector(byte[] bytes)
    {
        var vector = new float[bytes.Length / 2];
        for (var i = 0; i < vector.Length; i++)
            vector[i] = (float)BitConverter.ToHalf(bytes, i * 2);
        return vector;
    }

    /// <summary>ごみ箱へ移したファイルの読んだ結果を忘れる（キーはパスを大文字にしたもの。2026-11-24 から画像のベクトルも）。</summary>
    public void ForgetContentHashes(IReadOnlyCollection<string> keys)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var vectors = Command(connection, transaction, "DELETE FROM image_vectors WHERE path_key = $key;"))
        {
            var pVectorKey = vectors.Parameters.Add("$key", SqliteType.Text);
            foreach (var key in keys)
            {
                pVectorKey.Value = key;
                vectors.ExecuteNonQuery();
            }
        }
        using var command = Command(connection, transaction, "DELETE FROM content_hashes WHERE path_key = $key;");
        var pKey = command.Parameters.Add("$key", SqliteType.Text);
        foreach (var key in keys)
        {
            pKey.Value = key;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }
}
