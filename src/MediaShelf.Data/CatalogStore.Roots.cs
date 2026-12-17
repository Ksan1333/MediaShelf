using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>ボリュームと、登録したフォルダー（ルート）の表。</summary>
public sealed partial class CatalogStore
{
    // ---- ボリューム・ルート ----

    /// <summary>ボリュームを GUID で登録・更新し、内部 ID を返す。</summary>
    public string UpsertVolume(VolumeInfo volume)
    {
        using var connection = database.Open();
        return UpsertVolume(connection, null, volume);
    }

    public RootRecord AddRoot(VolumeInfo volume, string relativeRoot, string displayName, bool addToBuiltinMedia = true)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var volumeId = UpsertVolume(connection, transaction, volume);
        var id = NewId();
        using var command = Command(connection, transaction, """
            INSERT INTO library_roots (id, volume_id, relative_root, root_key, display_name, created_at)
            VALUES ($id, $volume, $relative, $key, $name, $now);
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$volume", volumeId);
        command.Parameters.AddWithValue("$relative", relativeRoot);
        command.Parameters.AddWithValue("$key", PathKey(relativeRoot));
        command.Parameters.AddWithValue("$name", displayName);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        // v0.54.0: 段階 1 では、足したルートを基本メディアの対象フォルダーにも入れる（今と同じ見え方。対象フォルダーの編集は v0.55.0）。
        // v0.62.0: メディアの対象フォルダーとして足したときは入れない（そのメディアだけに出す）
        if (addToBuiltinMedia)
        using (var media = Command(connection, transaction, """
            INSERT OR IGNORE INTO media_folders (media_id, root_id, relative_path)
            SELECT id, $root, '' FROM media_definitions WHERE builtin_key IS NOT NULL AND builtin_key <> 'fan';
            """))
        {
            media.Parameters.AddWithValue("$root", id);
            media.ExecuteNonQuery();
        }
        transaction.Commit();
        return new RootRecord(id, volume.VolumeId, relativeRoot, displayName, volume.MountPath, null);
    }

    public IReadOnlyList<RootRecord> GetRoots()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT r.id, v.volume_guid, r.relative_root, r.display_name, v.last_mount, r.last_scan_at
            FROM library_roots r JOIN volumes v ON v.id = r.volume_id
            WHERE r.enabled = 1
            ORDER BY r.created_at;
            """);
        using var reader = command.ExecuteReader();
        var roots = new List<RootRecord>();
        while (reader.Read())
        {
            roots.Add(new RootRecord(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : ParseUtc(reader.GetString(5))));
        }
        return roots;
    }

    /// <summary>
    /// ルートの登録を外す（v0.59.0）。そのルートの作品と、作品に付けた記録（タグの付け方・お気に入り・続きから・遊んだ時間・しおり・名前の履歴）、
    /// フォルダーの設定・移動先プリセット・ライブラリから解除した印・バックアップの組と待ち・メディアの対象フォルダー・走査の記録を DB から消す。
    /// ファイルには触れない。タグそのもの（ほかの作品にも付く）と形式・翻訳は残す。
    /// </summary>
    public void RemoveRoot(string rootId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, """
            DELETE FROM name_history WHERE work_id IN (SELECT id FROM works WHERE root_id = $root);
            DELETE FROM work_assets WHERE work_id IN (SELECT id FROM works WHERE root_id = $root)
                OR asset_id IN (SELECT id FROM assets WHERE root_id = $root);
            DELETE FROM works WHERE root_id = $root;
            DELETE FROM assets WHERE root_id = $root;
            DELETE FROM scan_runs WHERE root_id = $root;
            DELETE FROM folder_settings WHERE root_id = $root;
            DELETE FROM excluded_works WHERE root_id = $root;
            DELETE FROM media_folders WHERE root_id = $root;
            DELETE FROM library_roots WHERE id = $root;
            """))
        {
            command.Parameters.AddWithValue("$root", rootId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// ルートの中で、走査する範囲（inScope がルートからの相対パスで答える）の外にある作品とファイルの記録を消す（2026-11-12。走査の範囲をメディアの対象フォルダーに絞った。
    /// 2026-11-14 から除外するフォルダーの中も外）。タグ・お気に入り・続きからも消える。ファイルには触れない。消した作品の数を返す。
    /// </summary>
    public int RemoveWorksOutside(string rootId, Func<string, bool> inScope)
    {
        bool Outside(string path) => !inScope(path);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        List<string> Ids(string sql)
        {
            var ids = new List<string>();
            using var read = Command(connection, transaction, sql);
            read.Parameters.AddWithValue("$root", rootId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
                if (Outside(reader.GetString(1)))
                    ids.Add(reader.GetString(0));
            return ids;
        }
        var works = Ids("SELECT id, source_path FROM works WHERE root_id = $root;");
        var assets = Ids("SELECT id, relative_path FROM assets WHERE root_id = $root;");
        void Delete(string sql, List<string> ids)
        {
            using var command = Command(connection, transaction, sql);
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var value in ids)
            {
                id.Value = value;
                command.ExecuteNonQuery();
            }
        }
        Delete("DELETE FROM name_history WHERE work_id = $id;", works);
        Delete("DELETE FROM work_assets WHERE work_id = $id;", works);
        Delete("DELETE FROM works WHERE id = $id;", works);
        Delete("DELETE FROM work_assets WHERE asset_id = $id;", assets);
        Delete("DELETE FROM assets WHERE id = $id;", assets);
        transaction.Commit();
        return works.Count;
    }

    /// <summary>
    /// 中の登録（child）を、上のフォルダーの登録（parent。足したばかりで作品がない）にまとめ直す（v0.62.0。2026-11-04 ユーザー決定:
    /// 重なるフォルダーは 1 つの登録にし、作品・タグ・お気に入りを共有する）。作品・ファイルの ID はそのまま、パスの頭に prefix
    /// （parent から見た child の場所）を付ける。フォルダーの設定・移動先・ライブラリから解除した印・メディアの対象フォルダー・走査の記録も移す。
    /// ファイルには触れない。
    /// </summary>
    public void MergeRootInto(string childId, string parentId, string prefix)
    {
        prefix = prefix.Replace('/', '\\').Trim('\\');
        string Join(string path) => path.Length == 0 ? prefix : prefix.Length == 0 ? path : prefix + "\\" + path;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        // (表, パスの列, path_key を持つか)
        (string Table, string Column, bool HasKey)[] tables =
        [
            ("works", "source_path", true), ("assets", "relative_path", true), ("folder_settings", "relative_path", true),
            ("excluded_works", "source_path", true), ("media_folders", "relative_path", false),
        ];
        foreach (var (table, column, hasKey) in tables)
        {
            var rows = new List<(long RowId, string Path)>();
            using (var read = Command(connection, transaction, $"SELECT rowid, {column} FROM {table} WHERE root_id = $root;"))
            {
                read.Parameters.AddWithValue("$root", childId);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                    rows.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            using var update = Command(connection, transaction, hasKey
                ? $"UPDATE {table} SET root_id = $parent, {column} = $path, path_key = $key WHERE rowid = $row;"
                : $"UPDATE OR IGNORE {table} SET root_id = $parent, {column} = $path WHERE rowid = $row;");
            foreach (var (rowId, path) in rows)
            {
                var joined = Join(path);
                update.Parameters.Clear();
                update.Parameters.AddWithValue("$parent", parentId);
                update.Parameters.AddWithValue("$path", joined);
                update.Parameters.AddWithValue("$row", rowId);
                if (hasKey)
                    update.Parameters.AddWithValue("$key", PathKey(joined));
                update.ExecuteNonQuery();
            }
        }
        using (var command = Command(connection, transaction, """
            UPDATE scan_runs SET root_id = $parent WHERE root_id = $child;
            DELETE FROM media_folders WHERE root_id = $child;
            DELETE FROM library_roots WHERE id = $child;
            """))
        {
            command.Parameters.AddWithValue("$parent", parentId);
            command.Parameters.AddWithValue("$child", childId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// フォルダーの記録を、別の場所（別の登録でもよい）へ付け替える（2026-12-17 ユーザー決定「今あるファイルも 1 か所に集める」）。作品・ファイル・フォルダーの設定・
    /// ライブラリから解除した印・メディアの対象フォルダーを、from（fromRoot からの相対パス。"" は登録の全体）の下から to の下へ移す。作品の ID はそのまま
    /// （タグ・お気に入り・続きからなどは保つ）。付け替える先に同じ場所の記録があるものは動かさず、その数を返す。ファイルには触れない。
    /// </summary>
    public (int Works, int Conflicts) MoveTree(string fromRootId, string from, string toRootId, string to)
    {
        (from, to) = (from.Replace('/', '\\').Trim('\\'), to.Replace('/', '\\').Trim('\\'));
        var (works, conflicts) = (0, 0);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        (string Table, string Column, bool HasKey)[] tables =
        [
            ("works", "source_path", true), ("assets", "relative_path", true), ("folder_settings", "relative_path", true),
            ("excluded_works", "source_path", true), ("media_folders", "relative_path", false),
        ];
        foreach (var (table, column, hasKey) in tables)
        {
            var rows = new List<(long RowId, string Path)>();
            using (var read = Command(connection, transaction, $"SELECT rowid, {column} FROM {table} WHERE root_id = $root;"))
            {
                read.Parameters.AddWithValue("$root", fromRootId);
                using var reader = read.ExecuteReader();
                while (reader.Read())
                {
                    if (IsUnder(reader.GetString(1), from))
                        rows.Add((reader.GetInt64(0), reader.GetString(1)));
                }
            }
            using var update = Command(connection, transaction,
                $"UPDATE OR IGNORE {table} SET root_id = $to, {column} = $path{(hasKey ? ", path_key = $key" : "")} WHERE rowid = $row;");
            foreach (var (rowId, path) in rows)
            {
                var rest = path[from.Length..].TrimStart('\\');
                var moved = rest.Length == 0 ? to : to.Length == 0 ? rest : to + "\\" + rest;
                update.Parameters.Clear();
                update.Parameters.AddWithValue("$to", toRootId);
                update.Parameters.AddWithValue("$path", moved);
                update.Parameters.AddWithValue("$row", rowId);
                if (hasKey)
                    update.Parameters.AddWithValue("$key", PathKey(moved));
                var done = update.ExecuteNonQuery();
                if (table == "works")
                    (works, conflicts) = (works + done, conflicts + 1 - done);
            }
        }
        transaction.Commit();
        return (works, conflicts);
    }

    public void UpdateVolumeMount(VolumeInfo volume)
    {
        using var connection = database.Open();
        UpsertVolume(connection, null, volume);
    }

    // ---- 補助 ----

    private static string UpsertVolume(SqliteConnection connection, SqliteTransaction? transaction, VolumeInfo volume)
    {
        using var command = Command(connection, transaction, """
            INSERT INTO volumes (id, volume_guid, serial, label, last_mount, last_seen_at)
            VALUES ($id, $guid, $serial, $label, $mount, $now)
            ON CONFLICT (volume_guid) DO UPDATE SET
                serial = excluded.serial, label = excluded.label, last_mount = excluded.last_mount, last_seen_at = excluded.last_seen_at
            RETURNING id;
            """);
        command.Parameters.AddWithValue("$id", NewId());
        command.Parameters.AddWithValue("$guid", volume.VolumeId);
        command.Parameters.AddWithValue("$serial", (long)volume.SerialNumber);
        command.Parameters.AddWithValue("$label", volume.Label);
        command.Parameters.AddWithValue("$mount", volume.MountPath);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        return (string)command.ExecuteScalar()!;
    }
}
