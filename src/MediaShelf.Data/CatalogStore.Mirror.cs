using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>完全バックアップの組・前回の記録・中身の照合。</summary>
public sealed partial class CatalogStore
{
    /// <summary>完全バックアップの組のうち、移したフォルダー（ボリュームからの相対パス）をバックアップ元にしているものを、新しい場所に付け替える。</summary>
    public void MoveMirrorSources(string volumeId, string from, string to)
    {
        foreach (var pair in GetMirrorPairs().Where(p => p.SourceVolumeId == volumeId && IsUnder(p.SourcePath, from)))
        {
            using var connection = database.Open();
            using var command = Command(connection, null, "UPDATE mirror_pairs SET source_path = $path WHERE id = $id;");
            command.Parameters.AddWithValue("$path", to + pair.SourcePath[from.Length..]);
            command.Parameters.AddWithValue("$id", pair.Id);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>完全バックアップを実行した記録を残す。</summary>
    public void RecordMirrorRun(string id, string state, DateTime atUtc, string? detail = null)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE mirror_pairs SET last_run_at = $at, last_run_state = $state, last_run_detail = $detail WHERE id = $id;");
        command.Parameters.AddWithValue("$at", Utc(atUtc));
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    // ---- 中身の照合（2026-11-10 ユーザー希望「壊れたファイルに気づかないは直してください」） ----

    /// <summary>最初から照合する: 前の結果を消し、途中の印を付ける。</summary>
    public void BeginMirrorVerify(string id)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            DELETE FROM mirror_verify_problems WHERE pair_id = $id;
            UPDATE mirror_pairs SET verify_cursor = '' WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>ここまで照合した（続きはこのパスの次から）。</summary>
    public void AdvanceMirrorVerify(string id, string path)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE mirror_pairs SET verify_cursor = $path WHERE id = $id;");
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>照合を終えた記録を残す。中止なら途中の印は残し、次は続きから行う。</summary>
    public void FinishMirrorVerify(string id, string state, DateTime atUtc, string? detail)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, state == BackupRun.Cancelled
            ? "UPDATE mirror_pairs SET last_verify_at = $at, last_verify_state = $state, last_verify_detail = $detail WHERE id = $id;"
            : "UPDATE mirror_pairs SET last_verify_at = $at, last_verify_state = $state, last_verify_detail = $detail, verify_cursor = NULL WHERE id = $id;");
        command.Parameters.AddWithValue("$at", Utc(atUtc));
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    /// <summary>照合の記録（キーは組の ID。照合したことのない組は入らない）。</summary>
    public IReadOnlyDictionary<string, MirrorVerification> GetMirrorVerifications()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT id, last_verify_at, last_verify_state, last_verify_detail, verify_cursor FROM mirror_pairs
            WHERE last_verify_at IS NOT NULL OR verify_cursor IS NOT NULL;
            """);
        using var reader = command.ExecuteReader();
        var records = new Dictionary<string, MirrorVerification>();
        while (reader.Read())
            records[reader.GetString(0)] = new MirrorVerification(reader.IsDBNull(1) ? null : ParseUtc(reader.GetString(1)), reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3), reader.IsDBNull(4) ? null : reader.GetString(4));
        return records;
    }

    public void AddMirrorVerifyProblem(string id, string path, string kind, string? detail, DateTime atUtc)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO mirror_verify_problems (pair_id, path, kind, detail, found_at) VALUES ($id, $path, $kind, $detail, $at)
            ON CONFLICT (pair_id, path) DO UPDATE SET kind = excluded.kind, detail = excluded.detail, found_at = excluded.found_at;
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$detail", (object?)detail ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", Utc(atUtc));
        command.ExecuteNonQuery();
    }

    public void RemoveMirrorVerifyProblem(string id, string path)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM mirror_verify_problems WHERE pair_id = $id AND path = $path;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$path", path);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<MirrorVerifyProblem> GetMirrorVerifyProblems()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT pair_id, path, kind, detail, found_at FROM mirror_verify_problems ORDER BY found_at, path;");
        using var reader = command.ExecuteReader();
        var problems = new List<MirrorVerifyProblem>();
        while (reader.Read())
            problems.Add(new MirrorVerifyProblem(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), ParseUtc(reader.GetString(4))));
        return problems;
    }

    /// <summary>完全バックアップの最後の実行（キーは組の ID。実行の記録がないものは入らない）。</summary>
    public IReadOnlyDictionary<string, BackupRun> GetMirrorRuns()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, last_run_at, last_run_state, last_run_detail FROM mirror_pairs WHERE last_run_at IS NOT NULL AND last_run_state IS NOT NULL;");
        using var reader = command.ExecuteReader();
        var runs = new Dictionary<string, BackupRun>();
        while (reader.Read())
            runs[reader.GetString(0)] = new BackupRun(ParseUtc(reader.GetString(1)), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3));
        return runs;
    }

    // ---- 完全バックアップの前回の記録（2026-11-20 完全バックアップの改善の段階④） ----

    /// <summary>前回の完全バックアップで同じだったバックアップ元のファイル。記録がなければ null。</summary>
    public MirrorFileHistory? GetMirrorFiles(string pairId)
    {
        using var connection = database.Open();
        using var serialCommand = Command(connection, null, "SELECT files_serial FROM mirror_pairs WHERE id = $id;");
        serialCommand.Parameters.AddWithValue("$id", pairId);
        if (serialCommand.ExecuteScalar() is not long serial)
            return null;
        using var command = Command(connection, null, "SELECT rel_path, size, mtime_ticks, file_id FROM mirror_files WHERE pair_id = $id;");
        command.Parameters.AddWithValue("$id", pairId);
        using var reader = command.ExecuteReader();
        var files = new List<MirrorFileRecord>();
        while (reader.Read())
            files.Add(new MirrorFileRecord(reader.GetString(0), reader.GetInt64(1), new DateTime(reader.GetInt64(2), DateTimeKind.Utc), reader.GetInt64(3)));
        return new MirrorFileHistory((uint)serial, files);
    }

    /// <summary>前回の記録を今回のものに入れ替える（null なら消す。ファイル ID を使えないドライブなど）。</summary>
    public void ReplaceMirrorFiles(string pairId, MirrorFileHistory? history)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, "DELETE FROM mirror_files WHERE pair_id = $id; UPDATE mirror_pairs SET files_serial = $serial WHERE id = $id;"))
        {
            clear.Parameters.AddWithValue("$id", pairId);
            clear.Parameters.AddWithValue("$serial", history is null ? DBNull.Value : (long)history.VolumeSerial);
            clear.ExecuteNonQuery();
        }
        if (history is not null)
        {
            using var insert = Command(connection, transaction,
                "INSERT OR REPLACE INTO mirror_files (pair_id, rel_path, size, mtime_ticks, file_id) VALUES ($id, $path, $size, $mtime, $fileId);");
            insert.Parameters.AddWithValue("$id", pairId);
            var path = insert.Parameters.Add("$path", SqliteType.Text);
            var size = insert.Parameters.Add("$size", SqliteType.Integer);
            var mtime = insert.Parameters.Add("$mtime", SqliteType.Integer);
            var fileId = insert.Parameters.Add("$fileId", SqliteType.Integer);
            insert.Prepare();
            foreach (var file in history.Files)
            {
                path.Value = file.Path;
                size.Value = file.Length;
                mtime.Value = file.WrittenUtc.ToUniversalTime().Ticks;
                fileId.Value = file.FileId;
                insert.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    // ---- 完全バックアップの組（v1.2.0） ----

    /// <summary>完全バックアップの組を足す。ID を返す。</summary>
    public string AddMirrorPair(VolumeInfo sourceVolume, string sourcePath, VolumeInfo targetVolume, string targetPath)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var source = UpsertVolume(connection, transaction, sourceVolume);
        var target = UpsertVolume(connection, transaction, targetVolume);
        var id = NewId();
        using var command = Command(connection, transaction, """
            INSERT INTO mirror_pairs (id, source_volume_id, source_path, target_volume_id, target_path, created_at)
            VALUES ($id, $source, $sourcePath, $target, $targetPath, $now);
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$sourcePath", sourcePath.Replace('/', '\\').Trim('\\'));
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$targetPath", targetPath.Replace('/', '\\').Trim('\\'));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        transaction.Commit();
        return id;
    }

    /// <summary>完全バックアップの組を外す（どちらのフォルダーにも触れない）。</summary>
    public void RemoveMirrorPair(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            DELETE FROM mirror_verify_problems WHERE pair_id = $id;
            DELETE FROM mirror_files WHERE pair_id = $id;
            DELETE FROM mirror_pairs WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<MirrorPair> GetMirrorPairs()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT m.id, s.volume_guid, m.source_path, s.last_mount, t.volume_guid, m.target_path, t.last_mount, m.excludes, m.place
            FROM mirror_pairs m JOIN volumes s ON s.id = m.source_volume_id JOIN volumes t ON t.id = m.target_volume_id
            ORDER BY m.created_at, m.rowid;
            """);
        using var reader = command.ExecuteReader();
        var pairs = new List<MirrorPair>();
        while (reader.Read())
            pairs.Add(new MirrorPair(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6))
            {
                Excludes = reader.GetString(7).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                Place = reader.GetString(8),
            });
        return pairs;
    }

    /// <summary>バックアップ先の置き場所（家なら空）。</summary>
    public void SetMirrorPlace(string pairId, string place)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE mirror_pairs SET place = $place WHERE id = $id;");
        command.Parameters.AddWithValue("$id", pairId);
        command.Parameters.AddWithValue("$place", place);
        command.ExecuteNonQuery();
    }

    /// <summary>完全バックアップの組の除外の型を入れ替える（2026-11-20 段階⑤。1 つに 1 行）。</summary>
    public void SetMirrorExcludes(string pairId, IReadOnlyList<string> patterns)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE mirror_pairs SET excludes = $excludes WHERE id = $id;");
        command.Parameters.AddWithValue("$id", pairId);
        command.Parameters.AddWithValue("$excludes", string.Join('\n', patterns));
        command.ExecuteNonQuery();
    }
}
