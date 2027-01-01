using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>アプリで行ったファイル操作（移動・名前の変更・削除・ライブラリから解除）の反映と、ファイルから作品を探すこと。</summary>
public sealed partial class CatalogStore
{
    /// <summary>
    /// フォルダー（ルートからの相対パス。"" はルート全体）の中（下も）で、ライブラリの作品に入っているファイル（ルートからの相対パス。2026-11-22）。
    /// フォルダー画面のフォルダーから AI でタグを付けるとき、作品のファイル（マンガのページ・投稿の画像など）を、ライブラリの外のファイルとして読まないために使う。
    /// </summary>
    public IReadOnlySet<string> GetWorkFilePathsUnder(string rootId, string folder)
    {
        var key = PathKey(folder);
        using var connection = database.Open();
        using var command = Command(connection, null, $"""
            SELECT a.relative_path FROM assets a
            WHERE a.root_id = $root {(key.Length == 0 ? "" : "AND a.path_key >= $from AND a.path_key < $to")}
                AND EXISTS (SELECT 1 FROM work_assets wa WHERE wa.asset_id = a.id);
            """);
        command.Parameters.AddWithValue("$root", rootId);
        if (key.Length > 0)
        {
            command.Parameters.AddWithValue("$from", key + "\\");
            command.Parameters.AddWithValue("$to", key + "]");
        }
        using var reader = command.ExecuteReader();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            paths.Add(reader.GetString(0));
        return paths;
    }

    // ---- アプリでのファイル操作の反映 ----

    /// <summary>
    /// フォルダーの名前の変更（2026-11-13）: そのフォルダーと中のフォルダーに付けた設定（扱い・年齢区分・形式など）を新しいパスに付け替える。
    /// 中の作品は RelocateWork で 1 件ずつ付け替える。from・to はルートからの相対パス。
    /// </summary>
    public void RelocateFolderSettings(string rootId, string from, string to)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var settings = new List<string>();
        using (var select = Command(connection, transaction, "SELECT relative_path FROM folder_settings WHERE root_id = $root;"))
        {
            select.Parameters.AddWithValue("$root", rootId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                settings.Add(reader.GetString(0));
        }
        using (var update = Command(connection, transaction,
            "UPDATE OR REPLACE folder_settings SET relative_path = $path, path_key = $key WHERE root_id = $root AND path_key = $old;"))
        {
            update.Parameters.AddWithValue("$root", rootId);
            var pPath = update.Parameters.Add("$path", SqliteType.Text);
            var pKey = update.Parameters.Add("$key", SqliteType.Text);
            var pOld = update.Parameters.Add("$old", SqliteType.Text);
            foreach (var path in settings)
            {
                string mapped;
                if (string.Equals(path, from, StringComparison.OrdinalIgnoreCase))
                    mapped = to;
                else if (path.StartsWith(from + "\\", StringComparison.OrdinalIgnoreCase))
                    mapped = to + path[from.Length..];
                else
                    continue;
                (pPath.Value, pKey.Value, pOld.Value) = (mapped, PathKey(mapped), PathKey(path));
                update.ExecuteNonQuery();
            }
        }
        // メディアの対象フォルダー・外すフォルダーと、ライブラリから解除した印も、同じフォルダーを指し続ける
        foreach (var (table, column, key) in new[] { ("media_folders", "relative_path", ""), ("excluded_works", "source_path", ", path_key = $key") })
        {
            var rows = new List<(long Row, string Path)>();
            using (var select = Command(connection, transaction, $"SELECT rowid, {column} FROM {table} WHERE root_id = $root;"))
            {
                select.Parameters.AddWithValue("$root", rootId);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                    rows.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            foreach (var (row, path) in rows.Where(r => r.Path.Length > 0 && IsUnder(r.Path, from)))
            {
                var mapped = to + path[from.Length..];
                using var move = Command(connection, transaction, $"UPDATE OR REPLACE {table} SET {column} = $path{key} WHERE rowid = $row;");
                move.Parameters.AddWithValue("$path", mapped);
                move.Parameters.AddWithValue("$row", row);
                if (key.Length > 0)
                    move.Parameters.AddWithValue("$key", PathKey(mapped));
                move.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    /// <summary>
    /// 名前の変更・移動を反映する（作品 ID・手動の値・タグは保つ）。moves の From は今のルート、To は targetRootId（null なら今のルート）からの相対パス
    /// （フォルダーなら配下も移る）。タイトルと自動検出値は新しい名前から作り直す。手動で直したタイトル・項目は変えない。
    /// 移動先のパスに「見つからない」の古い記録が残っていれば消す（先が空いていることは実行の前に確かめてある）。
    /// form を渡すと作品の単位と判定理由も変え、今までのファイルとのつながりを外す（まとめた zip をフォルダーにほどいたとき。新しいファイルは続く走査で付く）。
    /// </summary>
    public void RelocateWork(string workId, IReadOnlyList<(string From, string To)> moves, string title, IReadOnlyList<NameFact> facts,
        string? targetRootId = null, (WorkUnit Unit, string Reason)? form = null)
    {
        string Map(string path)
        {
            foreach (var (from, to) in moves)
            {
                if (string.Equals(path, from, StringComparison.OrdinalIgnoreCase))
                    return to;
                if (path.StartsWith(from + "\\", StringComparison.OrdinalIgnoreCase))
                    return to + path[from.Length..];
            }
            return path;
        }

        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        string sourcePath, rootId;
        string? thumbPath;
        using (var select = Command(connection, transaction, "SELECT source_path, thumb_path, root_id FROM works WHERE id = $id;"))
        {
            select.Parameters.AddWithValue("$id", workId);
            using var reader = select.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("作品が見つかりません: " + workId);
            sourcePath = reader.GetString(0);
            thumbPath = reader.IsDBNull(1) ? null : reader.GetString(1);
            rootId = reader.GetString(2);
        }

        var newSource = Map(sourcePath);
        var newRoot = targetRootId ?? rootId;
        using (var stale = Command(connection, transaction, "DELETE FROM works WHERE root_id = $root AND path_key = $key AND id <> $id;"))
        {
            stale.Parameters.AddWithValue("$root", newRoot);
            stale.Parameters.AddWithValue("$key", PathKey(newSource));
            stale.Parameters.AddWithValue("$id", workId);
            stale.ExecuteNonQuery();
        }
        using (var update = Command(connection, transaction, """
            UPDATE works SET root_id = $root, source_path = $path, path_key = $key, thumb_path = $thumb, updated_at = $now,
                title = CASE WHEN EXISTS (SELECT 1 FROM field_locks WHERE work_id = $id AND field = 'title') THEN title ELSE $title END
            WHERE id = $id;
            """))
        {
            update.Parameters.AddWithValue("$root", newRoot);
            update.Parameters.AddWithValue("$path", newSource);
            update.Parameters.AddWithValue("$key", PathKey(newSource));
            update.Parameters.AddWithValue("$thumb", thumbPath is null ? DBNull.Value : Map(thumbPath));
            update.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
            update.Parameters.AddWithValue("$title", title);
            update.Parameters.AddWithValue("$id", workId);
            update.ExecuteNonQuery();
        }

        if (form is { } changed)
        {
            using var convert = Command(connection, transaction, """
                UPDATE works SET unit = $unit, detect_reason = $reason, thumb_path = NULL WHERE id = $id;
                CREATE TEMP TABLE IF NOT EXISTS removed_assets (id TEXT PRIMARY KEY);
                DELETE FROM removed_assets;
                INSERT INTO removed_assets SELECT asset_id FROM work_assets WHERE work_id = $id;
                DELETE FROM work_assets WHERE work_id = $id;
                DELETE FROM assets WHERE id IN (SELECT id FROM removed_assets)
                  AND NOT EXISTS (SELECT 1 FROM work_assets WHERE asset_id = assets.id);
                DELETE FROM removed_assets;
                """);
            convert.Parameters.AddWithValue("$unit", EnumText.ToText(changed.Unit));
            convert.Parameters.AddWithValue("$reason", changed.Reason);
            convert.Parameters.AddWithValue("$id", workId);
            convert.ExecuteNonQuery();
        }

        var assets = new List<(string Id, string Path)>();
        using (var select = Command(connection, transaction, """
            SELECT a.id, a.relative_path FROM assets a JOIN work_assets wa ON wa.asset_id = a.id WHERE wa.work_id = $id;
            """))
        {
            select.Parameters.AddWithValue("$id", workId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                assets.Add((reader.GetString(0), reader.GetString(1)));
        }
        using (var update = Command(connection, transaction, """
            DELETE FROM work_assets WHERE asset_id IN (SELECT id FROM assets WHERE root_id = $root AND path_key = $key AND id <> $id);
            DELETE FROM assets WHERE root_id = $root AND path_key = $key AND id <> $id;
            UPDATE assets SET root_id = $root, relative_path = $path, path_key = $key WHERE id = $id;
            """))
        using (var unlink = Command(connection, transaction, "DELETE FROM work_assets WHERE work_id = $work AND asset_id = $id;"))
        {
            update.Parameters.AddWithValue("$root", newRoot);
            var pPath = update.Parameters.Add("$path", SqliteType.Text);
            var pKey = update.Parameters.Add("$key", SqliteType.Text);
            var pId = update.Parameters.Add("$id", SqliteType.Text);
            unlink.Parameters.AddWithValue("$work", workId);
            var pUnlinkId = unlink.Parameters.Add("$id", SqliteType.Text);
            foreach (var (id, path) in assets)
            {
                var mapped = Map(path);
                if (mapped == path)
                {
                    // 別のルートへ移した作品の、移さなかったファイル（名前の違う付属ファイル）は作品から外す（再走査で付け直す）
                    if (newRoot != rootId)
                    {
                        pUnlinkId.Value = id;
                        unlink.ExecuteNonQuery();
                    }
                    continue;
                }
                pPath.Value = mapped;
                pKey.Value = PathKey(mapped);
                pId.Value = id;
                update.ExecuteNonQuery();
            }
        }

        // フォルダー作品の中に付けたフォルダー設定も、新しい名前に付け替える
        var settings = new List<string>();
        using (var select = Command(connection, transaction, "SELECT relative_path FROM folder_settings WHERE root_id = $root;"))
        {
            select.Parameters.AddWithValue("$root", rootId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                settings.Add(reader.GetString(0));
        }
        using (var update = Command(connection, transaction,
            "UPDATE OR REPLACE folder_settings SET root_id = $newRoot, relative_path = $path, path_key = $key WHERE root_id = $root AND path_key = $old;"))
        {
            update.Parameters.AddWithValue("$root", rootId);
            update.Parameters.AddWithValue("$newRoot", newRoot);
            var pPath = update.Parameters.Add("$path", SqliteType.Text);
            var pKey = update.Parameters.Add("$key", SqliteType.Text);
            var pOld = update.Parameters.Add("$old", SqliteType.Text);
            foreach (var path in settings)
            {
                var mapped = Map(path);
                if (mapped == path)
                    continue;
                (pPath.Value, pKey.Value, pOld.Value) = (mapped, PathKey(mapped), PathKey(path));
                update.ExecuteNonQuery();
            }
        }

        using (var clear = Command(connection, transaction, $"""
            DELETE FROM work_facts
            WHERE work_id = $id AND pattern NOT IN ('manual', '{PagePattern}')
              AND NOT EXISTS (SELECT 1 FROM field_locks l WHERE l.work_id = $id AND l.field = 'fact:' || work_facts.field);
            """))
        {
            clear.Parameters.AddWithValue("$id", workId);
            clear.ExecuteNonQuery();
        }
        using (var add = Command(connection, transaction, """
            INSERT OR IGNORE INTO work_facts (work_id, field, value, pattern)
            SELECT $id, $field, $value, $pattern
            WHERE NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = $id AND field = 'fact:' || $field);
            """))
        {
            add.Parameters.AddWithValue("$id", workId);
            var pField = add.Parameters.Add("$field", SqliteType.Text);
            var pValue = add.Parameters.Add("$value", SqliteType.Text);
            var pPattern = add.Parameters.Add("$pattern", SqliteType.Text);
            foreach (var fact in facts)
            {
                pField.Value = fact.Field;
                pValue.Value = fact.Value;
                pPattern.Value = fact.Pattern;
                add.ExecuteNonQuery();
            }
        }
        using (var modified = Command(connection, transaction, """
            UPDATE works SET modified_at =
                (SELECT MAX(a.modified_at) FROM work_assets wa JOIN assets a ON a.id = wa.asset_id WHERE wa.work_id = works.id)
                WHERE id = $id;
            """))
        {
            modified.Parameters.AddWithValue("$id", workId);
            modified.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>ルートからの相対パスにある作品の ID（ないパスは飛ばす。2026-12-01 巻をまとめたあと、元の書庫の作品を除くのに使う）。</summary>
    public IReadOnlyList<string> FindWorkIds(string rootId, IEnumerable<string> relativePaths)
    {
        using var connection = database.Open();
        var ids = new List<string>();
        foreach (var path in relativePaths)
        {
            using var command = Command(connection, null, "SELECT id FROM works WHERE root_id = $root AND path_key = $key;");
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$key", PathKey(path));
            if (command.ExecuteScalar() is string id)
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>ファイルの作品（そのファイルが 1 つの作品か、同じ投稿の何枚かをまとめた作品）。フォルダーで 1 つの作品の、中のファイルなら null。</summary>
    public string? FindWorkOfFile(string rootId, string relativePath)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT id FROM works WHERE root_id = $root AND path_key = $key
            UNION ALL
            SELECT w.id FROM assets a JOIN work_assets wa ON wa.asset_id = a.id JOIN works w ON w.id = wa.work_id
            WHERE a.root_id = $root AND a.path_key = $key AND w.unit = 'group'
            LIMIT 1;
            """);
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$key", PathKey(relativePath));
        return command.ExecuteScalar() as string;
    }

    /// <summary>作品を DB から除く（アプリでごみ箱へ移したとき）。ほかの作品が使っていないファイルの記録も消す。</summary>
    public void RemoveWork(string workId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        RemoveWorkCore(connection, transaction, workId);
        transaction.Commit();
    }

    private static void RemoveWorkCore(SqliteConnection connection, SqliteTransaction transaction, string workId)
    {
        using (var command = Command(connection, transaction, """
            CREATE TEMP TABLE IF NOT EXISTS removed_assets (id TEXT PRIMARY KEY);
            DELETE FROM removed_assets;
            INSERT INTO removed_assets SELECT asset_id FROM work_assets WHERE work_id = $id;
            DELETE FROM works WHERE id = $id;
            DELETE FROM assets WHERE id IN (SELECT id FROM removed_assets)
              AND NOT EXISTS (SELECT 1 FROM work_assets WHERE asset_id = assets.id);
            DELETE FROM removed_assets;
            """))
        {
            command.Parameters.AddWithValue("$id", workId);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 作品を「見つからない」にする・見えるように戻す（2026-11-20: ごみ箱へ移した作品を取り消せるよう、タグ・お気に入りなどの記録は残す）。
    /// 見つからない作品は一覧（ListWorks）に出ない。走査でファイルが見つかったときと同じく、戻せば同じ作品として戻る。
    /// </summary>
    public void SetWorksMissing(IReadOnlyCollection<string> workIds, bool missing)
    {
        if (workIds.Count == 0)
            return;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, "UPDATE works SET availability = $value WHERE id = $id AND availability <> $value;"))
        {
            command.Parameters.AddWithValue("$value", missing ? "missing" : "online");
            var pId = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in workIds)
            {
                pId.Value = id;
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    /// <summary>
    /// まだ「見つからない」の作品だけを DB から消す（ごみ箱へ移したまま取り消せなくなった作品。RemoveWork と同じ）。消した数を返す。
    /// アプリを閉じるときにも呼ぶので、1 つのトランザクションでまとめて消す。
    /// </summary>
    public int RemoveMissingWorks(IReadOnlyCollection<string> workIds)
    {
        if (workIds.Count == 0)
            return 0;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var missing = new List<string>();
        using (var select = Command(connection, transaction, "SELECT availability FROM works WHERE id = $id;"))
        {
            var pId = select.Parameters.Add("$id", SqliteType.Text);
            foreach (var id in workIds)
            {
                pId.Value = id;
                if (select.ExecuteScalar() as string == "missing")
                    missing.Add(id);
            }
        }
        foreach (var id in missing)
            RemoveWorkCore(connection, transaction, id);
        transaction.Commit();
        return missing.Count;
    }

    /// <summary>
    /// 「ライブラリから解除」（§5.13）: 作品を DB から除き、再走査でも取り込まないよう記録する。ファイルは変えない。
    /// タグ・お気に入りなど作品に付けた値は消える（戻したときは新しい作品として取り込まれる）。
    /// </summary>
    public void ExcludeWorks(IReadOnlyCollection<string> workIds)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            INSERT OR REPLACE INTO excluded_works (root_id, path_key, source_path, title, excluded_at)
            SELECT root_id, path_key, source_path, title, $now FROM works WHERE id = $id;
            CREATE TEMP TABLE IF NOT EXISTS removed_assets (id TEXT PRIMARY KEY);
            DELETE FROM removed_assets;
            INSERT INTO removed_assets SELECT asset_id FROM work_assets WHERE work_id = $id;
            DELETE FROM works WHERE id = $id;
            DELETE FROM assets WHERE id IN (SELECT id FROM removed_assets)
              AND NOT EXISTS (SELECT 1 FROM work_assets WHERE asset_id = assets.id);
            DELETE FROM removed_assets;
            """);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>ライブラリから解除した作品（新しい順）。</summary>
    public IReadOnlyList<ExcludedWork> GetExcludedWorks()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT root_id, path_key, source_path, title, excluded_at FROM excluded_works ORDER BY excluded_at DESC;");
        using var reader = command.ExecuteReader();
        var list = new List<ExcludedWork>();
        while (reader.Read())
            list.Add(new ExcludedWork(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), ParseUtc(reader.GetString(4))));
        return list;
    }

    /// <summary>解除を取り消す（次の走査で、また作品として取り込まれる）。</summary>
    public void RestoreExcludedWork(string rootId, string pathKey)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM excluded_works WHERE root_id = $root AND path_key = $key;");
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$key", pathKey);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<(string RelativePath, AssetRole Role, int Ordinal)> GetWorkAssets(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT a.relative_path, wa.role, wa.ordinal
            FROM work_assets wa JOIN assets a ON a.id = wa.asset_id
            WHERE wa.work_id = $id ORDER BY wa.ordinal;
            """);
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        var assets = new List<(string, AssetRole, int)>();
        while (reader.Read())
            assets.Add((reader.GetString(0), EnumText.Parse<AssetRole>(reader.GetString(1)), reader.GetInt32(2)));
        return assets;
    }

    /// <summary>登録の中のファイルの行の ID（あるものだけ）。まとめて 1 つのつなぎで引く（2026-11-22。数千件を直すとき、1 件ずつ開かない）。</summary>
    public IReadOnlyList<string> FindAssetIds(IReadOnlyCollection<(string RootId, string RelativePath)> places)
    {
        if (places.Count == 0)
            return [];
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id FROM assets WHERE root_id = $root AND path_key = $key;");
        var (pRoot, pKey) = (command.Parameters.Add("$root", SqliteType.Text), command.Parameters.Add("$key", SqliteType.Text));
        var ids = new List<string>();
        foreach (var (rootId, relativePath) in places)
        {
            (pRoot.Value, pKey.Value) = (rootId, PathKey(relativePath));
            if (command.ExecuteScalar() is string id)
                ids.Add(id);
        }
        return ids;
    }

    /// <summary>
    /// 登録の中のファイル（ルート＋相対パス）が入っている作品と、その作品のファイルの数・手で付けた情報を、まとめて 1 回で読む
    /// （2026-11-20 重複画面の段階①。ファイルごとに問い合わせない）。作品に入っていないファイルは Links に出ない。
    /// 手で付けたタグは、自動タグ（auto_tags。名前のキーか、統合した別名のキーで覚えている）と、AI が足したタグ（ai_tags の added = 1）を除いたもの。
    /// </summary>
    public (IReadOnlyList<FileWorkLink> Links, IReadOnlyDictionary<string, LinkedWork> Works) ReadFileWorks(
        IReadOnlyCollection<(string RootId, string RelativePath)> files)
    {
        var links = new List<FileWorkLink>();
        var works = new Dictionary<string, LinkedWork>(StringComparer.Ordinal);
        if (files.Count == 0)
            return (links, works);
        const string Files = """
            WITH f(root_id, path_key, relative_path) AS (
                SELECT json_extract(value, '$[0]'), json_extract(value, '$[1]'), json_extract(value, '$[2]') FROM json_each($files)),
            linked(work_id) AS (
                SELECT DISTINCT wa.work_id FROM f
                JOIN assets a ON a.root_id = f.root_id AND a.path_key = f.path_key
                JOIN work_assets wa ON wa.asset_id = a.id)

            """;
        var json = System.Text.Json.JsonSerializer.Serialize(files.Select(f => new[] { f.RootId, PathKey(f.RelativePath), f.RelativePath }));
        using var connection = database.Open();
        using (var read = Command(connection, null, Files + """
            SELECT f.root_id, f.relative_path, wa.work_id FROM f
            JOIN assets a ON a.root_id = f.root_id AND a.path_key = f.path_key
            JOIN work_assets wa ON wa.asset_id = a.id;
            """))
        {
            read.Parameters.AddWithValue("$files", json);
            using var reader = read.ExecuteReader();
            while (reader.Read())
                links.Add(new FileWorkLink(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        }
        using (var read = Command(connection, null, Files + """
            SELECT w.id, w.title, (SELECT COUNT(*) FROM work_assets x WHERE x.work_id = w.id),
                EXISTS (SELECT 1 FROM work_tags wt JOIN tags t ON t.id = wt.tag_id WHERE wt.work_id = w.id
                    AND NOT EXISTS (SELECT 1 FROM auto_tags au WHERE au.work_id = w.id
                        AND (au.tag_key = t.name_key OR au.tag_key IN (SELECT alias_key FROM tag_aliases WHERE tag_id = t.id)))
                    AND NOT EXISTS (SELECT 1 FROM ai_tags ai WHERE ai.work_id = w.id AND ai.tag_key = t.name_key AND ai.added = 1)),
                EXISTS (SELECT 1 FROM field_locks WHERE work_id = w.id),
                EXISTS (SELECT 1 FROM work_progress WHERE work_id = w.id),
                EXISTS (SELECT 1 FROM bookmarks WHERE work_id = w.id),
                EXISTS (SELECT 1 FROM play_time WHERE work_id = w.id),
                EXISTS (SELECT 1 FROM play_settings WHERE work_id = w.id),
                EXISTS (SELECT 1 FROM game_settings WHERE work_id = w.id),
                w.favorite
            FROM linked JOIN works w ON w.id = linked.work_id;
            """))
        {
            read.Parameters.AddWithValue("$files", json);
            // 列の順（4 列目から）: 手で付けたタグ・手で直した項目・続きから・しおり・遊んだ時間・再生の別版・起動の設定・お気に入り
            ManualWorkInfo[] kinds = [ManualWorkInfo.Tags, ManualWorkInfo.EditedFields, ManualWorkInfo.Progress, ManualWorkInfo.Bookmarks,
                ManualWorkInfo.PlayTime, ManualWorkInfo.PlaySettings, ManualWorkInfo.GameSettings, ManualWorkInfo.Favorite];
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                var manual = ManualWorkInfo.None;
                for (var i = 0; i < kinds.Length; i++)
                {
                    if (reader.GetInt64(3 + i) != 0)
                        manual |= kinds[i];
                }
                works[reader.GetString(0)] = new LinkedWork(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), manual);
            }
        }
        return (links, works);
    }

    /// <summary>
    /// ごみ箱へ移したファイルを DB から除く（v1.12.0。重複ファイル）。そのファイルだけでできていた作品は作品ごと除き、
    /// ほかのファイルが残る作品はファイルの行だけを外す（作品の ID・タグはそのまま）。除いた作品の ID を返す。
    /// </summary>
    public IReadOnlyList<string> RemoveAssets(IReadOnlyCollection<string> assetIds)
    {
        var removedWorks = new List<string>();
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        foreach (var assetId in assetIds)
        {
            var works = new List<string>();
            using (var find = Command(connection, transaction, "SELECT work_id FROM work_assets WHERE asset_id = $id;"))
            {
                find.Parameters.AddWithValue("$id", assetId);
                using var reader = find.ExecuteReader();
                while (reader.Read())
                    works.Add(reader.GetString(0));
            }
            using (var unlink = Command(connection, transaction, "DELETE FROM work_assets WHERE asset_id = $id;"))
            {
                unlink.Parameters.AddWithValue("$id", assetId);
                unlink.ExecuteNonQuery();
            }
            foreach (var workId in works)
            {
                using var empty = Command(connection, transaction, """
                    DELETE FROM works WHERE id = $work AND NOT EXISTS (SELECT 1 FROM work_assets WHERE work_id = $work);
                    """);
                empty.Parameters.AddWithValue("$work", workId);
                if (empty.ExecuteNonQuery() > 0)
                    removedWorks.Add(workId);
            }
            using (var remove = Command(connection, transaction, "DELETE FROM assets WHERE id = $id;"))
            {
                remove.Parameters.AddWithValue("$id", assetId);
                remove.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        return removedWorks;
    }
}
