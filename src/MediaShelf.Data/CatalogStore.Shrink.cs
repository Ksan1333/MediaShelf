using MediaShelf.Core.Catalog;

namespace MediaShelf.Data;

/// <summary>容量を減らす変換の記録（docs/design/features/shrink.md）。</summary>
public sealed partial class CatalogStore
{
    public IReadOnlyList<ShrinkJob> GetShrinkJobs()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, work_id, volume_guid, source_path, kept_path, made_path, kind, size_before, size_after, made_at, state, detail FROM shrink_jobs ORDER BY made_at DESC, id;");
        using var reader = command.ExecuteReader();
        var jobs = new List<ShrinkJob>();
        while (reader.Read())
            jobs.Add(new ShrinkJob(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), reader.GetInt64(7), reader.GetInt64(8), ParseUtc(reader.GetString(9)),
                Enum.Parse<ShrinkState>(reader.GetString(10), ignoreCase: true), reader.IsDBNull(11) ? null : reader.GetString(11)));
        return jobs;
    }

    public void SaveShrinkJob(ShrinkJob job)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT OR REPLACE INTO shrink_jobs (id, work_id, volume_guid, source_path, kept_path, made_path, kind, size_before, size_after, made_at, state, detail)
            VALUES ($id, (SELECT id FROM works WHERE id = $work), $volume, $source, $kept, $made, $kind, $before, $after, $at, $state, $detail);
            """);
        foreach (var (name, value) in new (string, object?)[]
        {
            ("$id", job.Id), ("$work", job.WorkId), ("$volume", job.VolumeId), ("$source", job.SourcePath), ("$kept", job.KeptPath), ("$made", job.MadePath), ("$kind", job.Kind),
            ("$before", job.SizeBefore), ("$after", job.SizeAfter), ("$at", Utc(job.MadeAtUtc)), ("$state", job.State.ToString().ToLowerInvariant()), ("$detail", job.Detail),
        })
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public void DeleteShrinkJob(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM shrink_jobs WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>鍵を付けたコレクションに入っている作品。</summary>
    public IReadOnlySet<string> GetLockedWorkIds()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT DISTINCT i.work_id FROM collection_items i JOIN collections c ON c.id = i.collection_id WHERE c.lock_hash IS NOT NULL AND i.work_id IS NOT NULL;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>作品の中のファイルの中身を入れ替えた: 大きさと更新日時を合わせる（次の走査を待たない）。</summary>
    public void UpdateAssetContent(string rootId, string relativePath, long size, DateTime modifiedUtc)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE works SET size_bytes = MAX(0, size_bytes + $size - (SELECT size_bytes FROM assets WHERE root_id = $root AND path_key = $key)), updated_at = $now,
                main_ext = CASE WHEN unit = 'file' THEN $ext ELSE main_ext END
            WHERE id IN (SELECT wa.work_id FROM work_assets wa JOIN assets a ON a.id = wa.asset_id WHERE a.root_id = $root AND a.path_key = $key);
            UPDATE assets SET size_bytes = $size, modified_at = $modified WHERE root_id = $root AND path_key = $key;
            """);
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$key", PathKey(relativePath));
        command.Parameters.AddWithValue("$size", size);
        command.Parameters.AddWithValue("$modified", Utc(modifiedUtc));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.Parameters.AddWithValue("$ext", (object?)MediaExtensions.OfPath(relativePath) ?? DBNull.Value); // 点なし（走査と同じ形。違うとメディアの一覧から消える）
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
