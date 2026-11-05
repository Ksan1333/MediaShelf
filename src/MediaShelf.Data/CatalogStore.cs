using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>カタログの読み書き。呼び出しごとに接続を開くので、どのスレッドからでも使える（UI スレッドからは呼ばない）。</summary>
public sealed class CatalogStore(CatalogDatabase database)
{
    public const string TitleField = "title";
    public const string KindField = "kind";
    public const string AgeRatingField = "age_rating";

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
            SELECT id, $root, '' FROM media_definitions WHERE builtin_key IS NOT NULL;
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
            DELETE FROM move_presets WHERE root_id = $root;
            DELETE FROM excluded_works WHERE root_id = $root;
            DELETE FROM backup_pairs WHERE root_id = $root;
            DELETE FROM backup_queue WHERE from_root = $root OR to_root = $root;
            DELETE FROM pending_backup_deletions WHERE root_id = $root;
            DELETE FROM media_folders WHERE root_id = $root;
            DELETE FROM library_roots WHERE id = $root;
            """))
        {
            command.Parameters.AddWithValue("$root", rootId);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>バックアップ先の組があるか（v0.62.0。組のある登録はまとめ直さない）。</summary>
    public bool HasBackupPair(string rootId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT COUNT(*) FROM backup_pairs WHERE root_id = $root;");
        command.Parameters.AddWithValue("$root", rootId);
        return Convert.ToInt32(command.ExecuteScalar()) > 0;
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
            ("excluded_works", "source_path", true), ("move_presets", "relative_path", false), ("media_folders", "relative_path", false),
            ("pending_backup_deletions", "relative_path", false),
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
        // v0.63.0: 写し先（写す元のフォルダーごと）と、待っている反映も移す
        var pairs = new List<(long RowId, string Source)>();
        using (var read = Command(connection, transaction, "SELECT rowid, source_path FROM backup_pairs WHERE root_id = $root;"))
        {
            read.Parameters.AddWithValue("$root", childId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
                pairs.Add((reader.GetInt64(0), reader.GetString(1)));
        }
        using (var update = Command(connection, transaction,
            "UPDATE backup_pairs SET root_id = $parent, source_path = $path, source_key = $key WHERE rowid = $row;"))
        {
            foreach (var (rowId, source) in pairs)
            {
                var joined = Join(source);
                update.Parameters.Clear();
                update.Parameters.AddWithValue("$parent", parentId);
                update.Parameters.AddWithValue("$path", joined);
                update.Parameters.AddWithValue("$key", PathKey(joined));
                update.Parameters.AddWithValue("$row", rowId);
                update.ExecuteNonQuery();
            }
        }
        var queued = new List<(string Id, string FromRoot, string FromPath, string ToRoot, string ToPath)>();
        using (var read = Command(connection, transaction,
            "SELECT id, from_root, from_path, to_root, to_path FROM backup_queue WHERE from_root = $root OR to_root = $root;"))
        {
            read.Parameters.AddWithValue("$root", childId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
                queued.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4)));
        }
        using (var update = Command(connection, transaction,
            "UPDATE backup_queue SET from_root = $fromRoot, from_path = $fromPath, to_root = $toRoot, to_path = $toPath WHERE id = $id;"))
        {
            foreach (var task in queued)
            {
                update.Parameters.Clear();
                update.Parameters.AddWithValue("$id", task.Id);
                update.Parameters.AddWithValue("$fromRoot", task.FromRoot == childId ? parentId : task.FromRoot);
                update.Parameters.AddWithValue("$fromPath", task.FromRoot == childId ? Join(task.FromPath) : task.FromPath);
                update.Parameters.AddWithValue("$toRoot", task.ToRoot == childId ? parentId : task.ToRoot);
                update.Parameters.AddWithValue("$toPath", task.ToRoot == childId ? Join(task.ToPath) : task.ToPath);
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

    // ---- 走査結果の反映 ----

    /// <summary>
    /// 走査結果をルートに反映する。既存の作品は (ルート, パス) で照合して ID を保つ。
    /// 手動で編集した項目は上書きしない。見つからなかった作品は削除せず Missing にする。
    /// unreadablePrefixes 以下は読めなかったので Missing にしない。
    /// </summary>
    /// <param name="presentPaths">
    /// 今回の走査で見つけたファイル・フォルダー（ルートからの相対パス。v0.56.0）。作品にならなくなったが、まだあるもの
    /// （メディアの拡張子から外した rar など）は「見つからない」にせず外す（タグ・お気に入りなど手で付けたものがあれば、これまでどおり残す）。
    /// </param>
    public ScanSummary ApplyScan(string rootId, IReadOnlyList<WorkCandidate> candidates, IReadOnlyList<ScanIssue> issues,
        DateTime startedUtc, IReadOnlyCollection<string>? unreadablePrefixes = null, IReadOnlyCollection<string>? presentPaths = null)
    {
        var now = Utc(DateTime.UtcNow);
        var scanId = NewId();
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();

        using (var run = Command(connection, transaction,
            "INSERT INTO scan_runs (id, root_id, started_at, state) VALUES ($id, $root, $start, 'running');"))
        {
            run.Parameters.AddWithValue("$id", scanId);
            run.Parameters.AddWithValue("$root", rootId);
            run.Parameters.AddWithValue("$start", Utc(startedUtc));
            run.ExecuteNonQuery();
        }

        var existingCount = Convert.ToInt32(ScalarWith(connection, transaction,
            "SELECT COUNT(*) FROM works WHERE root_id = $root;", ("$root", rootId)));

        using var upsertWork = Command(connection, transaction, """
            INSERT INTO works (id, root_id, source_path, path_key, unit, kind, title, needs_review, detect_reason,
                               availability, size_bytes, created_at, updated_at, last_scan_id, thumb_path, thumb_mode, main_ext)
            VALUES ($id, $root, $path, $key, $unit, $kind, $title, $review, $reason, 'online', $size, $now, $now, $scan,
                    $thumb, $thumbMode, $ext)
            ON CONFLICT (root_id, path_key) DO UPDATE SET
                source_path   = excluded.source_path,
                unit          = excluded.unit,
                kind          = CASE WHEN EXISTS (SELECT 1 FROM field_locks WHERE work_id = works.id AND field = 'kind')
                                     THEN works.kind ELSE excluded.kind END,
                title         = CASE WHEN EXISTS (SELECT 1 FROM field_locks WHERE work_id = works.id AND field = 'title')
                                     THEN works.title ELSE excluded.title END,
                needs_review  = excluded.needs_review,
                detect_reason = excluded.detect_reason,
                availability  = 'online',
                size_bytes    = excluded.size_bytes,
                updated_at    = CASE WHEN works.availability <> 'online' OR works.size_bytes <> excluded.size_bytes
                                          OR works.unit <> excluded.unit
                                          OR works.thumb_path IS NOT excluded.thumb_path
                                     THEN excluded.updated_at ELSE works.updated_at END,
                last_scan_id  = excluded.last_scan_id,
                thumb_path    = excluded.thumb_path,
                thumb_mode    = excluded.thumb_mode,
                main_ext      = excluded.main_ext
            RETURNING id;
            """);
        var pWorkId = upsertWork.Parameters.Add("$id", SqliteType.Text);
        upsertWork.Parameters.AddWithValue("$root", rootId);
        var pWorkPath = upsertWork.Parameters.Add("$path", SqliteType.Text);
        var pWorkKey = upsertWork.Parameters.Add("$key", SqliteType.Text);
        var pUnit = upsertWork.Parameters.Add("$unit", SqliteType.Text);
        var pKind = upsertWork.Parameters.Add("$kind", SqliteType.Text);
        var pTitle = upsertWork.Parameters.Add("$title", SqliteType.Text);
        var pReview = upsertWork.Parameters.Add("$review", SqliteType.Integer);
        var pReason = upsertWork.Parameters.Add("$reason", SqliteType.Text);
        var pWorkSize = upsertWork.Parameters.Add("$size", SqliteType.Integer);
        upsertWork.Parameters.AddWithValue("$now", now);
        upsertWork.Parameters.AddWithValue("$scan", scanId);
        var pThumb = upsertWork.Parameters.Add("$thumb", SqliteType.Text);
        var pThumbMode = upsertWork.Parameters.Add("$thumbMode", SqliteType.Text);
        var pExt = upsertWork.Parameters.Add("$ext", SqliteType.Text);

        using var upsertAsset = Command(connection, transaction, """
            INSERT INTO assets (id, root_id, relative_path, path_key, size_bytes, modified_at, availability, last_scan_id)
            VALUES ($id, $root, $path, $key, $size, $modified, 'online', $scan)
            ON CONFLICT (root_id, path_key) DO UPDATE SET
                relative_path = excluded.relative_path,
                size_bytes    = excluded.size_bytes,
                modified_at   = excluded.modified_at,
                availability  = 'online',
                last_scan_id  = excluded.last_scan_id
            RETURNING id;
            """);
        var pAssetId = upsertAsset.Parameters.Add("$id", SqliteType.Text);
        upsertAsset.Parameters.AddWithValue("$root", rootId);
        var pAssetPath = upsertAsset.Parameters.Add("$path", SqliteType.Text);
        var pAssetKey = upsertAsset.Parameters.Add("$key", SqliteType.Text);
        var pAssetSize = upsertAsset.Parameters.Add("$size", SqliteType.Integer);
        var pModified = upsertAsset.Parameters.Add("$modified", SqliteType.Text);
        upsertAsset.Parameters.AddWithValue("$scan", scanId);

        using var clearLinks = Command(connection, transaction, "DELETE FROM work_assets WHERE work_id = $work;");
        var pClearWork = clearLinks.Parameters.Add("$work", SqliteType.Text);

        using var link = Command(connection, transaction, """
            INSERT OR IGNORE INTO work_assets (work_id, asset_id, role, ordinal) VALUES ($work, $asset, $role, $ordinal);
            """);
        var pLinkWork = link.Parameters.Add("$work", SqliteType.Text);
        var pLinkAsset = link.Parameters.Add("$asset", SqliteType.Text);
        var pRole = link.Parameters.Add("$role", SqliteType.Text);
        var pOrdinal = link.Parameters.Add("$ordinal", SqliteType.Integer);

        // 自動検出値は毎回作り直す。手動の値と、手動で編集した項目（field_locks の fact:項目）は残す
        using var clearFacts = Command(connection, transaction, """
            DELETE FROM work_facts
            WHERE work_id = $work AND pattern <> 'manual'
              AND NOT EXISTS (SELECT 1 FROM field_locks l WHERE l.work_id = $work AND l.field = 'fact:' || work_facts.field);
            """);
        var pClearFactsWork = clearFacts.Parameters.Add("$work", SqliteType.Text);

        using var addFact = Command(connection, transaction, """
            INSERT OR IGNORE INTO work_facts (work_id, field, value, pattern)
            SELECT $work, $field, $value, $pattern
            WHERE NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = $work AND field = 'fact:' || $field);
            """);
        var pFactWork = addFact.Parameters.Add("$work", SqliteType.Text);
        var pFactField = addFact.Parameters.Add("$field", SqliteType.Text);
        var pFactValue = addFact.Parameters.Add("$value", SqliteType.Text);
        var pFactPattern = addFact.Parameters.Add("$pattern", SqliteType.Text);

        // 「ライブラリから解除」した作品は取り込まない（ファイルはあっても一覧に出さない）
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        using (var select = Command(connection, transaction, "SELECT path_key FROM excluded_works WHERE root_id = $root;"))
        {
            select.Parameters.AddWithValue("$root", rootId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                excluded.Add(reader.GetString(0));
        }

        var included = candidates.Where(c => !excluded.Contains(PathKey(c.SourcePath))).ToList();
        foreach (var candidate in included)
        {
            pWorkId.Value = NewId();
            pWorkPath.Value = candidate.SourcePath;
            pWorkKey.Value = PathKey(candidate.SourcePath);
            pUnit.Value = EnumText.ToText(candidate.Unit);
            pKind.Value = EnumText.ToText(candidate.Kind);
            pTitle.Value = candidate.Title;
            pReview.Value = candidate.NeedsReview ? 1 : 0;
            pReason.Value = candidate.Reason;
            pWorkSize.Value = candidate.SizeBytes;
            pThumb.Value = (object?)candidate.ThumbnailPath ?? DBNull.Value;
            pThumbMode.Value = EnumText.ToText(candidate.ThumbnailMode);
            pExt.Value = (object?)WorkExtension.Main(candidate.Kind, candidate.Unit, candidate.SourcePath, candidate.Assets) ?? DBNull.Value;
            var workId = (string)upsertWork.ExecuteScalar()!;

            pClearWork.Value = workId;
            clearLinks.ExecuteNonQuery();

            foreach (var asset in candidate.Assets)
            {
                pAssetId.Value = NewId();
                pAssetPath.Value = asset.RelativePath;
                pAssetKey.Value = PathKey(asset.RelativePath);
                pAssetSize.Value = asset.SizeBytes;
                pModified.Value = Utc(asset.ModifiedUtc);
                var assetId = (string)upsertAsset.ExecuteScalar()!;

                pLinkWork.Value = workId;
                pLinkAsset.Value = assetId;
                pRole.Value = EnumText.ToText(asset.Role);
                pOrdinal.Value = asset.Ordinal;
                link.ExecuteNonQuery();
            }

            pClearFactsWork.Value = workId;
            clearFacts.ExecuteNonQuery();
            pFactWork.Value = workId;
            foreach (var fact in candidate.Facts)
            {
                pFactField.Value = fact.Field;
                pFactValue.Value = fact.Value;
                pFactPattern.Value = fact.Pattern;
                addFact.ExecuteNonQuery();
            }
        }

        RemoveAbsorbedWorks(connection, transaction, rootId, scanId);
        if (presentPaths is { Count: > 0 })
            RemoveUnseenPresentWorks(connection, transaction, rootId, scanId, presentPaths);
        var missing = MarkUnseenMissing(connection, transaction, "works", rootId, scanId, now, unreadablePrefixes);
        MarkUnseenMissing(connection, transaction, "assets", rootId, scanId, now, unreadablePrefixes);

        using (var issue = Command(connection, transaction,
            "INSERT INTO scan_issues (scan_id, path, code, message) VALUES ($scan, $path, $code, $message);"))
        {
            issue.Parameters.AddWithValue("$scan", scanId);
            var pPath = issue.Parameters.Add("$path", SqliteType.Text);
            var pCode = issue.Parameters.Add("$code", SqliteType.Text);
            var pMessage = issue.Parameters.Add("$message", SqliteType.Text);
            foreach (var item in issues)
            {
                pPath.Value = item.RelativePath;
                pCode.Value = item.Code;
                pMessage.Value = item.Message;
                issue.ExecuteNonQuery();
            }
        }

        var total = Convert.ToInt32(ScalarWith(connection, transaction,
            "SELECT COUNT(*) FROM works WHERE root_id = $root;", ("$root", rootId)));

        using (var finish = Command(connection, transaction, """
            UPDATE works SET modified_at =
                (SELECT MAX(a.modified_at) FROM work_assets wa JOIN assets a ON a.id = wa.asset_id WHERE wa.work_id = works.id)
                WHERE root_id = $root;
            UPDATE scan_runs SET finished_at = $now, state = 'completed', works_found = $works, issues = $issues WHERE id = $id;
            UPDATE library_roots SET last_scan_at = $now WHERE id = $root;
            """))
        {
            finish.Parameters.AddWithValue("$now", now);
            finish.Parameters.AddWithValue("$works", included.Count);
            finish.Parameters.AddWithValue("$issues", issues.Count);
            finish.Parameters.AddWithValue("$id", scanId);
            finish.Parameters.AddWithValue("$root", rootId);
            finish.ExecuteNonQuery();
        }

        transaction.Commit();
        return new ScanSummary(rootId, included.Count, total - existingCount, missing, issues.Count);
    }

    /// <summary>
    /// 判定の規則が変わり、今回の走査でフォルダーの作品の中に入った作品（例: 1 つずつの「A_01.mp3」→ フォルダー全体で 1 作品）。
    /// 逆に、フォルダーの作品が中の 1 つずつの作品に分かれたとき（音楽フォルダーにした など）も、そのフォルダーの作品を外す。
    /// ファイルはあるので「見つからない」にはせず、一覧から外す。お気に入り・タグ・手動で直した値があるものは消さない（従来どおり見つからないにする）。
    /// v0.53.3: 以前は 1 つの SQL で「今回見えなかった作品 × ルートの全作品」をパスの前方一致で突き合わせていて、
    /// 数万件のルートでは走査の保存が何十分も終わらず、その間ほかの保存（AI のタグなど）も待たされていた。
    /// 判定は同じまま、ルートの作品を 1 回読んでメモリの表で調べる（作品数 × フォルダーの深さ）。
    /// </summary>
    private static List<string> FindAbsorbedWorks(SqliteConnection connection, SqliteTransaction transaction, string rootId, string scanId)
    {
        var stale =new List<(string Id, string Key, string Unit)>();
        var currentKeys = new HashSet<string>(StringComparer.Ordinal);
        var currentFolders = new HashSet<string>(StringComparer.Ordinal);
        var currentAncestors = new HashSet<string>(StringComparer.Ordinal); // 今回の作品の上にあるフォルダー（自分は含まない）
        using (var select = Command(connection, transaction, "SELECT id, path_key, unit, last_scan_id FROM works WHERE root_id = $root;"))
        {
            select.Parameters.AddWithValue("$root", rootId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var (id, key, unit) = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                if (reader.IsDBNull(3) || reader.GetString(3) != scanId)
                {
                    stale.Add((id, key, unit));
                    continue;
                }
                currentKeys.Add(key);
                if (unit == "folder")
                    currentFolders.Add(key);
                for (var i = key.IndexOf('\\'); i >= 0; i = key.IndexOf('\\', i + 1))
                    currentAncestors.Add(key[..i]);
            }
        }
        if (stale.Count == 0)
            return [];

        // 束の作品の中身（今回の束の中身と、見えなかった束の中身）
        var currentGroupFiles = new HashSet<string>(StringComparer.Ordinal);
        var staleGroupFiles = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using (var select = Command(connection, transaction, """
            SELECT w.id, w.last_scan_id, a.path_key FROM works w
            JOIN work_assets wa ON wa.work_id = w.id
            JOIN assets a ON a.id = wa.asset_id
            WHERE w.root_id = $root AND w.unit = 'group';
            """))
        {
            select.Parameters.AddWithValue("$root", rootId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var assetKey = reader.GetString(2);
                if (!reader.IsDBNull(1) && reader.GetString(1) == scanId)
                    currentGroupFiles.Add(assetKey);
                else if (staleGroupFiles.TryGetValue(reader.GetString(0), out var list))
                    list.Add(assetKey);
                else
                    staleGroupFiles[reader.GetString(0)] = [assetKey];
            }
        }

        bool InsideCurrentFolder(string key)
        {
            for (var i = key.IndexOf('\\'); i >= 0; i = key.IndexOf('\\', i + 1))
            {
                if (currentFolders.Contains(key[..i]))
                    return true;
            }
            return false;
        }

        var absorbed = stale.Where(w =>
            InsideCurrentFolder(w.Key) // 今回のフォルダーの作品の中に入った
            || (w.Unit == "folder" && currentAncestors.Contains(w.Key)) // 逆向き（v0.25.0）: フォルダーの作品が中の 1 つずつの作品に分かれた
            || (w.Unit == "file" && currentGroupFiles.Contains(w.Key)) // ファイルの束（v0.44.0）: 1 つずつだったファイルが束の作品に入った
            || (w.Unit == "group" && staleGroupFiles.TryGetValue(w.Id, out var files) && files.Any(currentKeys.Contains))) // 逆向き: 束が分かれた
            .Select(w => w.Id)
            .ToList();
        return absorbed;
    }

    /// <summary>
    /// 今回は作品にならなかったが、ファイル・フォルダーはまだある作品を外す（v0.56.0。メディアの拡張子から rar などを外したとき）。
    /// タグ・お気に入り・手で直した値・ゲームの設定がある作品は残す（このあと「見つからない」になる。これまでと同じ）。
    /// </summary>
    private static void RemoveUnseenPresentWorks(SqliteConnection connection, SqliteTransaction transaction, string rootId, string scanId,
        IReadOnlyCollection<string> presentPaths)
    {
        var present = new HashSet<string>(presentPaths.Select(PathKey), StringComparer.Ordinal);
        var unseen = new List<string>();
        using (var select = Command(connection, transaction, """
            SELECT id, source_path FROM works
            WHERE root_id = $root AND availability <> 'missing' AND (last_scan_id IS NULL OR last_scan_id <> $scan);
            """))
        {
            select.Parameters.AddWithValue("$root", rootId);
            select.Parameters.AddWithValue("$scan", scanId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                if (present.Contains(PathKey(reader.GetString(1))))
                    unseen.Add(reader.GetString(0));
            }
        }
        using var delete = Command(connection, transaction, """
            DELETE FROM works
            WHERE id = $id
              AND favorite = 0
              AND NOT EXISTS (SELECT 1 FROM work_tags WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM game_settings WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM work_facts WHERE work_id = works.id AND pattern = 'manual');
            """);
        var pId = delete.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in unseen)
        {
            pId.Value = id;
            delete.ExecuteNonQuery();
        }
    }

    private static void RemoveAbsorbedWorks(SqliteConnection connection, SqliteTransaction transaction, string rootId, string scanId)
    {
        using var delete = Command(connection, transaction, """
            DELETE FROM works
            WHERE id = $id
              AND favorite = 0
              AND NOT EXISTS (SELECT 1 FROM work_tags WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM game_settings WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM work_facts WHERE work_id = works.id AND pattern = 'manual');
            """);
        var pId = delete.Parameters.Add("$id", SqliteType.Text);
        var absorbed = FindAbsorbedWorks(connection, transaction, rootId, scanId);
        CarryOverToSuccessors(connection, transaction, absorbed, scanId);
        foreach (var id in absorbed)
        {
            pId.Value = id;
            delete.ExecuteNonQuery();
        }
        // 外した作品の名前の履歴も消す（ほかの操作で外した作品の分も、従来どおりここでまとめて消す）
        using var forget = Command(connection, transaction,
            "DELETE FROM name_history WHERE NOT EXISTS (SELECT 1 FROM works WHERE works.id = name_history.work_id);");
        forget.ExecuteNonQuery();
    }

    /// <summary>
    /// 作品の単位が変わったとき（まとめ方を変えた など。v0.55.0。設計 §6.3 の 5）、外れる作品のタグ・お気に入り・自動のタグの覚えを、
    /// 同じファイルを持つ今回の作品へ引き継ぐ。フォルダーにまとめたときは中のファイルのタグを合わせ、ファイルに分けたときはフォルダーのタグを各ファイルに付ける。
    /// 引き継げた作品のタグ・お気に入りは外す（ほかの手で直した値がなければ、このあと一覧から外れる）。
    /// </summary>
    private static void CarryOverToSuccessors(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<string> absorbed, string scanId)
    {
        if (absorbed.Count == 0)
            return;
        using var carry = Command(connection, transaction, """
            CREATE TEMP TABLE IF NOT EXISTS carry_pairs (old_id TEXT NOT NULL, new_id TEXT NOT NULL, PRIMARY KEY (old_id, new_id));
            DELETE FROM carry_pairs;
            INSERT OR IGNORE INTO carry_pairs (old_id, new_id)
                SELECT DISTINCT o.work_id, n.work_id
                FROM work_assets o
                JOIN work_assets n ON n.asset_id = o.asset_id AND n.work_id <> o.work_id
                JOIN works w ON w.id = n.work_id AND w.last_scan_id = $scan
                WHERE o.work_id IN (SELECT value FROM json_each($ids));
            INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at)
                SELECT p.new_id, t.tag_id, t.added_at FROM carry_pairs p JOIN work_tags t ON t.work_id = p.old_id;
            INSERT OR IGNORE INTO auto_tags (work_id, tag_key, created_at)
                SELECT p.new_id, a.tag_key, a.created_at FROM carry_pairs p JOIN auto_tags a ON a.work_id = p.old_id;
            INSERT OR IGNORE INTO ai_tags (work_id, tag_key, score, added, created_at)
                SELECT p.new_id, a.tag_key, a.score, a.added, a.created_at FROM carry_pairs p JOIN ai_tags a ON a.work_id = p.old_id;
            UPDATE works SET favorite = 1
                WHERE id IN (SELECT p.new_id FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE o.favorite = 1);
            DELETE FROM work_tags WHERE work_id IN (SELECT old_id FROM carry_pairs);
            UPDATE works SET favorite = 0 WHERE id IN (SELECT old_id FROM carry_pairs);
            DELETE FROM carry_pairs;
            """);
        carry.Parameters.AddWithValue("$scan", scanId);
        carry.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(absorbed));
        carry.ExecuteNonQuery();
    }

    private static int MarkUnseenMissing(SqliteConnection connection, SqliteTransaction transaction, string table, string rootId,
        string scanId, string now, IReadOnlyCollection<string>? unreadablePrefixes)
    {
        var pathColumn = table == "works" ? "source_path" : "relative_path";
        var unseen = new List<(string Id, string Path)>();
        using (var select = Command(connection, transaction, $"""
            SELECT id, {pathColumn} FROM {table}
            WHERE root_id = $root AND availability <> 'missing' AND (last_scan_id IS NULL OR last_scan_id <> $scan);
            """))
        {
            select.Parameters.AddWithValue("$root", rootId);
            select.Parameters.AddWithValue("$scan", scanId);
            using var reader = select.ExecuteReader();
            while (reader.Read())
                unseen.Add((reader.GetString(0), reader.GetString(1)));
        }

        var updateSql = table == "works"
            ? "UPDATE works SET availability = 'missing', updated_at = $now WHERE id = $id;"
            : "UPDATE assets SET availability = 'missing' WHERE id = $id;";
        using var update = Command(connection, transaction, updateSql);
        update.Parameters.AddWithValue("$now", now);
        var pId = update.Parameters.Add("$id", SqliteType.Text);

        var count = 0;
        foreach (var (id, path) in unseen)
        {
            if (unreadablePrefixes is not null && unreadablePrefixes.Any(prefix => IsUnder(path, prefix)))
                continue;
            pId.Value = id;
            update.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    // ---- 手動編集 ----

    public void SetTitleManually(string workId, string title) => SetLockedField(workId, TitleField, "title", title);

    public void SetKindManually(string workId, MediaKind kind) => SetLockedField(workId, KindField, "kind", EnumText.ToText(kind));

    private void SetLockedField(string workId, string field, string column, string value)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, $"""
            UPDATE works SET {column} = $value, updated_at = $now WHERE id = $id;
            INSERT OR IGNORE INTO field_locks (work_id, field) VALUES ($id, $field);
            """);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$field", field);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>項目の値を手動で置き換える（空なら値なし）。以後の再走査で自動検出値に戻さない。</summary>
    public void SetFactsManually(string workId, string field, IReadOnlyList<string> values)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var clear = Command(connection, transaction, """
            DELETE FROM work_facts WHERE work_id = $id AND field = $field;
            INSERT OR IGNORE INTO field_locks (work_id, field) VALUES ($id, 'fact:' || $field);
            UPDATE works SET updated_at = $now WHERE id = $id;
            """))
        {
            clear.Parameters.AddWithValue("$id", workId);
            clear.Parameters.AddWithValue("$field", field);
            clear.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
            clear.ExecuteNonQuery();
        }
        using var insert = Command(connection, transaction,
            "INSERT OR IGNORE INTO work_facts (work_id, field, value, pattern) VALUES ($id, $field, $value, 'manual');");
        insert.Parameters.AddWithValue("$id", workId);
        insert.Parameters.AddWithValue("$field", field);
        var pValue = insert.Parameters.Add("$value", SqliteType.Text);
        foreach (var value in values.Select(v => v.Trim()).Where(v => v.Length > 0))
        {
            pValue.Value = value;
            insert.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>作品の年齢区分を直接付ける。null ならフォルダーの既定に戻す（§5.9）。</summary>
    public void SetAgeRatingManually(string workId, AgeRating? rating) => SetAgeRatingManually([workId], rating);

    /// <summary>複数の作品の年齢区分を 1 つのトランザクションで変える（まとめた編集）。</summary>
    public void SetAgeRatingManually(IReadOnlyCollection<string> workIds, AgeRating? rating)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, rating is null
            ? """
              UPDATE works SET age_rating = 'unrated', updated_at = $now WHERE id = $id;
              DELETE FROM field_locks WHERE work_id = $id AND field = $field;
              """
            : """
              UPDATE works SET age_rating = $value, updated_at = $now WHERE id = $id;
              INSERT OR IGNORE INTO field_locks (work_id, field) VALUES ($id, $field);
              """);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.Parameters.AddWithValue("$field", AgeRatingField);
        if (rating is { } value)
            command.Parameters.AddWithValue("$value", EnumText.ToText(value));
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // ---- お気に入り・タグ（§5.3） ----

    public WorkProgress? GetProgress(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT page, position_ms, updated_at FROM work_progress WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        return new WorkProgress(reader.IsDBNull(0) ? null : reader.GetInt32(0), reader.IsDBNull(1) ? null : reader.GetInt64(1), ParseUtc(reader.GetString(2)));
    }

    /// <summary>作品を最後に使った記録（v0.57.0。ホーム）。続きからと遊んだ時間の新しいほうを、新しい順に limit 件。</summary>
    public IReadOnlyList<WorkActivity> ListActivity(int limit)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT id, MAX(page), MAX(position_ms), MAX(used) AS last FROM (
                SELECT work_id AS id, page, position_ms, updated_at AS used FROM work_progress
                UNION ALL
                SELECT work_id, NULL, NULL, updated_at FROM play_time)
            GROUP BY id ORDER BY last DESC LIMIT $limit;
            """);
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var list = new List<WorkActivity>();
        while (reader.Read())
        {
            list.Add(new WorkActivity(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2), ParseUtc(reader.GetString(3))));
        }
        return list;
    }

    /// <summary>続きからの位置を保存する（作品が消えていれば何もしない）。</summary>
    public void SaveProgress(string workId, int? page, long? positionMs)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO work_progress (work_id, page, position_ms, updated_at)
            SELECT $id, $page, $position, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET page = excluded.page, position_ms = excluded.position_ms, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$page", page is { } p ? p : DBNull.Value);
        command.Parameters.AddWithValue("$position", positionMs is { } ms ? ms : DBNull.Value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>既定で流す別版のフォルダー（v0.28.0。決めていなければ null）。</summary>
    public string? GetPreferredVariant(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT variant FROM play_settings WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        return command.ExecuteScalar() as string;
    }

    /// <summary>既定で流す別版のフォルダーを決める（null で最初のフォルダーに戻す）。作品が消えていれば何もしない。</summary>
    public void SetPreferredVariant(string workId, string? variant)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO play_settings (work_id, variant, updated_at)
            SELECT $id, $variant, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET variant = excluded.variant, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$variant", variant is null ? DBNull.Value : variant);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    // ---- しおり（v0.31.0） ----

    /// <summary>作品のしおりのページ（小さい順）。</summary>
    public IReadOnlyList<int> GetBookmarks(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT page FROM bookmarks WHERE work_id = $id ORDER BY page;");
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        var pages = new List<int>();
        while (reader.Read())
            pages.Add(reader.GetInt32(0));
        return pages;
    }

    /// <summary>しおりを挟む（on）・外す。作品が消えていれば何もしない。</summary>
    public void SetBookmark(string workId, int page, bool on)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, on
            ? "INSERT OR IGNORE INTO bookmarks (work_id, page, created_at) SELECT $id, $page, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id);"
            : "DELETE FROM bookmarks WHERE work_id = $id AND page = $page;");
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$page", page);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    // ---- ゲーム（§5.8） ----

    public GameSettings? GetGameSettings(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT exe_path, arguments, working_dir FROM game_settings WHERE work_id = $id;");
        command.Parameters.AddWithValue("$id", workId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;
        string[] arguments;
        try
        {
            arguments = System.Text.Json.JsonSerializer.Deserialize<string[]>(reader.GetString(1)) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            arguments = [];
        }
        return new GameSettings(reader.GetString(0), arguments, reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    public void SaveGameSettings(string workId, GameSettings settings)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO game_settings (work_id, exe_path, arguments, working_dir, updated_at)
            SELECT $id, $exe, $args, $dir, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET exe_path = excluded.exe_path, arguments = excluded.arguments,
                working_dir = excluded.working_dir, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$exe", settings.ExePath);
        command.Parameters.AddWithValue("$args", System.Text.Json.JsonSerializer.Serialize(settings.Arguments));
        command.Parameters.AddWithValue("$dir", (object?)settings.WorkingDirectory ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>遊んだ時間を足す（v0.37.0）。作品が消えていれば何もしない。</summary>
    public void AddPlayTime(string workId, TimeSpan played)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO play_time (work_id, total_ms, sessions, updated_at)
            SELECT $id, $ms, 1, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $id)
            ON CONFLICT (work_id) DO UPDATE SET total_ms = total_ms + excluded.total_ms, sessions = sessions + 1, updated_at = excluded.updated_at;
            """);
        command.Parameters.AddWithValue("$id", workId);
        command.Parameters.AddWithValue("$ms", (long)Math.Max(0, played.TotalMilliseconds));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    public void SetFavorite(IReadOnlyCollection<string> workIds, bool favorite)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE works SET favorite = $value WHERE id = $id;");
        command.Parameters.AddWithValue("$value", favorite ? 1 : 0);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>受信箱の「残す」: 確認した日時を記録する（null で未確認に戻す）。ファイルは変えない。</summary>
    public void SetReviewed(IReadOnlyCollection<string> workIds, DateTime? reviewedAt)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE works SET reviewed_at = $value WHERE id = $id;");
        command.Parameters.AddWithValue("$value", reviewedAt is { } at ? Utc(at) : DBNull.Value);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// 作品のタグを names に置き換える。表記の揺れは同じタグにまとめ（TagNames.Key）、別名はその統合先のタグにする。
    /// 初めてのタグは整えた名前で作る。どの作品にも付いておらず別名もないタグは消す。
    /// </summary>
    public void SetWorkTags(string workId, IReadOnlyList<string> names) =>
        SetWorkTags(new Dictionary<string, IReadOnlyList<string>> { [workId] = names });

    /// <summary>複数の作品のタグを 1 つのトランザクションで置き換える（まとめた編集）。</summary>
    public void SetWorkTags(IReadOnlyDictionary<string, IReadOnlyList<string>> tagsByWork)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var clear = Command(connection, transaction, "DELETE FROM work_tags WHERE work_id = $id;");
        var pClear = clear.Parameters.Add("$id", SqliteType.Text);
        using var alias = Command(connection, transaction, "SELECT tag_id FROM tag_aliases WHERE alias_key = $key;");
        var pAlias = alias.Parameters.Add("$key", SqliteType.Text);
        using var upsert = Command(connection, transaction, """
            INSERT INTO tags (id, name, name_key, created_at) VALUES ($id, $name, $key, $now)
            ON CONFLICT (name_key) DO UPDATE SET name_key = excluded.name_key
            RETURNING id;
            """);
        var (pId, pName, pKey) = (upsert.Parameters.Add("$id", SqliteType.Text), upsert.Parameters.Add("$name", SqliteType.Text), upsert.Parameters.Add("$key", SqliteType.Text));
        var now = Utc(DateTime.UtcNow);
        upsert.Parameters.AddWithValue("$now", now);
        using var link = Command(connection, transaction,
            "INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at) VALUES ($work, $tag, $now);");
        var (pWork, pTag) = (link.Parameters.Add("$work", SqliteType.Text), link.Parameters.Add("$tag", SqliteType.Text));
        link.Parameters.AddWithValue("$now", now);

        var tagIds = new Dictionary<string, string>(StringComparer.Ordinal); // キー → タグ ID
        foreach (var (workId, names) in tagsByWork)
        {
            pClear.Value = workId;
            clear.ExecuteNonQuery();
            foreach (var name in names.Select(TagNames.Clean).Where(n => n.Length > 0).DistinctBy(TagNames.Key))
            {
                var key = TagNames.Key(name);
                if (!tagIds.TryGetValue(key, out var tagId))
                {
                    pAlias.Value = key;
                    if (alias.ExecuteScalar() is string aliased)
                    {
                        tagId = aliased;
                    }
                    else
                    {
                        (pId.Value, pName.Value, pKey.Value) = (NewId(), name, key);
                        tagId = (string)upsert.ExecuteScalar()!;
                    }
                    tagIds[key] = tagId;
                }
                (pWork.Value, pTag.Value) = (workId, tagId);
                link.ExecuteNonQuery();
            }
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
    }

    /// <summary>
    /// 自動のタグを付ける（v0.40.0）。作品ごとに、まだ自動で付けたことのない名前だけを付けて覚える
    /// （一度付けた名前は、手で外した・名前を変えた・消したあとも付け直さない）。別名はその統合先のタグにする。付けた数を返す。
    /// </summary>
    public int ApplyAutoTags(IReadOnlyDictionary<string, IReadOnlyList<string>> tagsByWork)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        // v0.53.3: 付けたことのある名前は、その作品の分だけ読む（以前は毎回すべての作品の分を読み、AI のタグが増えるほど遅くなっていた）
        var applied = new HashSet<(string, string)>();
        using (var read = Command(connection, transaction, "SELECT tag_key FROM auto_tags WHERE work_id = $work;"))
        {
            var pReadWork = read.Parameters.Add("$work", SqliteType.Text);
            foreach (var workId in tagsByWork.Keys)
            {
                pReadWork.Value = workId;
                using var rows = read.ExecuteReader();
                while (rows.Read())
                    applied.Add((workId, rows.GetString(0)));
            }
        }
        using var alias = Command(connection, transaction, "SELECT tag_id FROM tag_aliases WHERE alias_key = $key;");
        var pAlias = alias.Parameters.Add("$key", SqliteType.Text);
        using var upsert = Command(connection, transaction, """
            INSERT INTO tags (id, name, name_key, created_at) VALUES ($id, $name, $key, $now)
            ON CONFLICT (name_key) DO UPDATE SET name_key = excluded.name_key
            RETURNING id;
            """);
        var (pId, pName, pKey) = (upsert.Parameters.Add("$id", SqliteType.Text), upsert.Parameters.Add("$name", SqliteType.Text), upsert.Parameters.Add("$key", SqliteType.Text));
        var now = Utc(DateTime.UtcNow);
        upsert.Parameters.AddWithValue("$now", now);
        using var link = Command(connection, transaction, """
            INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at)
            SELECT $work, $tag, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pWork, pTag) = (link.Parameters.Add("$work", SqliteType.Text), link.Parameters.Add("$tag", SqliteType.Text));
        link.Parameters.AddWithValue("$now", now);
        using var remember = Command(connection, transaction, """
            INSERT OR IGNORE INTO auto_tags (work_id, tag_key, created_at)
            SELECT $work, $key, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pRememberWork, pRememberKey) = (remember.Parameters.Add("$work", SqliteType.Text), remember.Parameters.Add("$key", SqliteType.Text));
        remember.Parameters.AddWithValue("$now", now);

        var tagIds = new Dictionary<string, string>(StringComparer.Ordinal);
        var added = 0;
        foreach (var (workId, names) in tagsByWork)
        {
            foreach (var name in names.Select(TagNames.Clean).Where(n => n.Length > 0).DistinctBy(TagNames.Key))
            {
                var key = TagNames.Key(name);
                if (!applied.Add((workId, key)))
                    continue;
                if (!tagIds.TryGetValue(key, out var tagId))
                {
                    pAlias.Value = key;
                    if (alias.ExecuteScalar() is string aliased)
                        tagId = aliased;
                    else
                    {
                        (pId.Value, pName.Value, pKey.Value) = (NewId(), name, key);
                        tagId = (string)upsert.ExecuteScalar()!;
                    }
                    tagIds[key] = tagId;
                }
                (pWork.Value, pTag.Value) = (workId, tagId);
                added += link.ExecuteNonQuery();
                (pRememberWork.Value, pRememberKey.Value) = (workId, key);
                remember.ExecuteNonQuery();
            }
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
        return added;
    }

    /// <summary>
    /// AI のタグを付ける（v0.68.0。「AI:」は付けない。ai_tags に信頼率と、足したかを残す）。作品ごとに、まだ AI が付けたことのない
    /// 名前だけを付ける（手で外したタグは付け直さない）。同じ名前のタグが前から付いていれば足さず、信頼率だけを残す。別名は統合先のタグにする。
    /// 作品に足した数を返す。
    /// </summary>
    public int ApplyAiTags(IReadOnlyDictionary<string, IReadOnlyList<(string Name, double Score)>> tagsByWork)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var applied = new HashSet<(string, string)>();
        using (var read = Command(connection, transaction, "SELECT tag_key FROM ai_tags WHERE work_id = $work;"))
        {
            var pReadWork = read.Parameters.Add("$work", SqliteType.Text);
            foreach (var workId in tagsByWork.Keys)
            {
                pReadWork.Value = workId;
                using var rows = read.ExecuteReader();
                while (rows.Read())
                    applied.Add((workId, rows.GetString(0)));
            }
        }
        using var alias = Command(connection, transaction, "SELECT t.id, t.name_key FROM tag_aliases a JOIN tags t ON t.id = a.tag_id WHERE a.alias_key = $key;");
        var pAlias = alias.Parameters.Add("$key", SqliteType.Text);
        using var upsert = Command(connection, transaction, """
            INSERT INTO tags (id, name, name_key, created_at) VALUES ($id, $name, $key, $now)
            ON CONFLICT (name_key) DO UPDATE SET name_key = excluded.name_key
            RETURNING id;
            """);
        var (pId, pName, pKey) = (upsert.Parameters.Add("$id", SqliteType.Text), upsert.Parameters.Add("$name", SqliteType.Text), upsert.Parameters.Add("$key", SqliteType.Text));
        var now = Utc(DateTime.UtcNow);
        upsert.Parameters.AddWithValue("$now", now);
        using var link = Command(connection, transaction, """
            INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at)
            SELECT $work, $tag, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pWork, pTag) = (link.Parameters.Add("$work", SqliteType.Text), link.Parameters.Add("$tag", SqliteType.Text));
        link.Parameters.AddWithValue("$now", now);
        using var remember = Command(connection, transaction, """
            INSERT OR IGNORE INTO ai_tags (work_id, tag_key, score, added, created_at)
            SELECT $work, $key, $score, $added, $now WHERE EXISTS (SELECT 1 FROM works WHERE id = $work);
            """);
        var (pRememberWork, pRememberKey, pScore, pAdded) = (remember.Parameters.Add("$work", SqliteType.Text), remember.Parameters.Add("$key", SqliteType.Text),
            remember.Parameters.Add("$score", SqliteType.Real), remember.Parameters.Add("$added", SqliteType.Integer));
        remember.Parameters.AddWithValue("$now", now);

        var tagIds = new Dictionary<string, (string Id, string Key)>(StringComparer.Ordinal);
        var added = 0;
        foreach (var (workId, tags) in tagsByWork)
        {
            foreach (var (name, score) in tags.Select(t => (Name: TagNames.Clean(t.Name), t.Score)).Where(t => t.Name.Length > 0).DistinctBy(t => TagNames.Key(t.Name)))
            {
                var key = TagNames.Key(name);
                if (!tagIds.TryGetValue(key, out var tag))
                {
                    pAlias.Value = key;
                    using (var aliased = alias.ExecuteReader())
                        tag = aliased.Read() ? (aliased.GetString(0), aliased.GetString(1)) : default;
                    if (tag.Id is null)
                    {
                        (pId.Value, pName.Value, pKey.Value) = (NewId(), name, key);
                        tag = ((string)upsert.ExecuteScalar()!, key);
                    }
                    tagIds[key] = tag;
                }
                if (!applied.Add((workId, tag.Key)))
                    continue;
                (pWork.Value, pTag.Value) = (workId, tag.Id);
                var linked = link.ExecuteNonQuery();
                added += linked;
                (pRememberWork.Value, pRememberKey.Value, pScore.Value, pAdded.Value) = (workId, tag.Key, score, linked);
                remember.ExecuteNonQuery();
            }
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
        return added;
    }

    /// <summary>AI のタグを付けた覚えのある作品（v0.54.0。v0.68.0 から ai_tags）。手で外したタグの覚えも含む。</summary>
    public IReadOnlySet<string> GetAiTaggedWorkIds()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT DISTINCT work_id FROM ai_tags;");
        using var reader = command.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
    }

    /// <summary>作品の AI のタグの信頼率（タグのキー → 0〜1。前の版で付けた分は null）。AI が付けて今も付いているタグだけ。</summary>
    public IReadOnlyDictionary<string, double?> GetAiTagScores(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT a.tag_key, a.score FROM ai_tags a
            WHERE a.work_id = $work AND EXISTS (SELECT 1 FROM work_tags wt JOIN tags t ON t.id = wt.tag_id WHERE wt.work_id = a.work_id AND t.name_key = a.tag_key);
            """);
        command.Parameters.AddWithValue("$work", workId);
        using var reader = command.ExecuteReader();
        var scores = new Dictionary<string, double?>(StringComparer.Ordinal);
        while (reader.Read())
            scores[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetDouble(1);
        return scores;
    }

    /// <summary>
    /// AI が足したタグを作品からまとめて外す（v0.51.0。v0.68.0 から ai_tags で見分ける）。workIds が null ならすべての作品。
    /// 前から自分で付けていた同じ名前のタグは外さない。付けた覚えも消すので、あとでもう一度付けるよう指示すれば付け直す。外した数を返す。
    /// </summary>
    public int RemoveAiTags(IReadOnlyCollection<string>? workIds = null)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var unlink = Command(connection, transaction, """
            DELETE FROM work_tags WHERE ($all OR work_id = $work)
                AND EXISTS (SELECT 1 FROM ai_tags a JOIN tags t ON t.name_key = a.tag_key
                            WHERE a.work_id = work_tags.work_id AND t.id = work_tags.tag_id AND a.added = 1);
            """);
        using var forget = Command(connection, transaction, "DELETE FROM ai_tags WHERE ($all OR work_id = $work);");
        var removed = 0;
        foreach (var command in new[] { unlink, forget })
        {
            command.Parameters.AddWithValue("$all", workIds is null);
            command.Parameters.Add("$work", SqliteType.Text).Value = "";
        }
        foreach (var workId in workIds ?? [""])
        {
            unlink.Parameters["$work"].Value = workId;
            forget.Parameters["$work"].Value = workId;
            removed += unlink.ExecuteNonQuery();
            forget.ExecuteNonQuery();
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
        return removed;
    }

    private static void DeleteUnusedTags(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var orphans = Command(connection, transaction, """
            DELETE FROM tags WHERE NOT EXISTS (SELECT 1 FROM work_tags WHERE tag_id = tags.id)
                AND NOT EXISTS (SELECT 1 FROM tag_aliases WHERE tag_id = tags.id);
            """);
        orphans.ExecuteNonQuery();
    }

    /// <summary>タグの管理画面の一覧（作品数の多い順、同数なら名前順）。別名だけが残っているタグは 0 件で出す。</summary>
    public IReadOnlyList<TagInfo> GetTagInfos()
    {
        using var connection = database.Open();
        var aliases = new Dictionary<string, List<string>>();
        using (var command = Command(connection, null, "SELECT tag_id, alias FROM tag_aliases ORDER BY alias;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!aliases.TryGetValue(reader.GetString(0), out var list))
                    aliases[reader.GetString(0)] = list = [];
                list.Add(reader.GetString(1));
            }
        }
        using var tags = Command(connection, null, """
            SELECT t.id, t.name, COUNT(wt.work_id) AS n FROM tags t LEFT JOIN work_tags wt ON wt.tag_id = t.id
            GROUP BY t.id ORDER BY n DESC, t.name;
            """);
        using var rows = tags.ExecuteReader();
        var result = new List<TagInfo>();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            result.Add(new TagInfo(id, rows.GetString(1), rows.GetInt32(2), aliases.TryGetValue(id, out var list) ? list : []));
        }
        return result;
    }

    /// <summary>タグの名前を変える（表記の揺れの直しを含む）。新しい名前が自分の別名なら、その別名は外す。</summary>
    public void RenameTag(string tagId, string newName)
    {
        var name = TagNames.Clean(newName);
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var unalias = Command(connection, transaction, "DELETE FROM tag_aliases WHERE alias_key = $key AND tag_id = $id;"))
        {
            unalias.Parameters.AddWithValue("$key", TagNames.Key(name));
            unalias.Parameters.AddWithValue("$id", tagId);
            unalias.ExecuteNonQuery();
        }
        // タグで整理する規則も新しい名前に付け替える（UPDATE tags より先に、古いキーで探す）
        using (var rules = Command(connection, transaction, """
            UPDATE OR REPLACE tag_move_rules SET tag_name = $name, tag_key = $key
            WHERE tag_key = (SELECT name_key FROM tags WHERE id = $id);
            """))
        {
            rules.Parameters.AddWithValue("$name", name);
            rules.Parameters.AddWithValue("$key", TagNames.Key(name));
            rules.Parameters.AddWithValue("$id", tagId);
            rules.ExecuteNonQuery();
        }
        // v0.68.0: AI の信頼率の記録も新しいキーへ
        using (var ai = Command(connection, transaction, """
            UPDATE OR REPLACE ai_tags SET tag_key = $key WHERE tag_key = (SELECT name_key FROM tags WHERE id = $id);
            """))
        {
            ai.Parameters.AddWithValue("$key", TagNames.Key(name));
            ai.Parameters.AddWithValue("$id", tagId);
            ai.ExecuteNonQuery();
        }
        using (var update = Command(connection, transaction, "UPDATE tags SET name = $name, name_key = $key WHERE id = $id;"))
        {
            update.Parameters.AddWithValue("$name", name);
            update.Parameters.AddWithValue("$key", TagNames.Key(name));
            update.Parameters.AddWithValue("$id", tagId);
            update.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>
    /// タグ source を target に統合する。source の作品は target を持つようになり、
    /// source の名前と別名は target の別名になる（あとで source の名前で付けても target になる）。
    /// </summary>
    public void MergeTag(string sourceId, string targetId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var now = Utc(DateTime.UtcNow);
        foreach (var sql in new[]
        {
            "INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at) SELECT work_id, $target, added_at FROM work_tags WHERE tag_id = $source;",
            "UPDATE tag_aliases SET tag_id = $target WHERE tag_id = $source;",
            "INSERT OR REPLACE INTO tag_aliases (alias_key, alias, tag_id, created_at) SELECT name_key, name, $target, $now FROM tags WHERE id = $source;",
            // source の規則は target の規則にする（target にすでに規則があればそちらを残す）
            """
            UPDATE OR IGNORE tag_move_rules SET tag_key = (SELECT name_key FROM tags WHERE id = $target), tag_name = (SELECT name FROM tags WHERE id = $target)
            WHERE tag_key = (SELECT name_key FROM tags WHERE id = $source);
            """,
            "DELETE FROM tag_move_rules WHERE tag_key = (SELECT name_key FROM tags WHERE id = $source);",
            // v0.68.0: AI の信頼率の記録も target のキーへ（target にもあればそちらを残す）
            "UPDATE OR IGNORE ai_tags SET tag_key = (SELECT name_key FROM tags WHERE id = $target) WHERE tag_key = (SELECT name_key FROM tags WHERE id = $source);",
            "DELETE FROM ai_tags WHERE tag_key = (SELECT name_key FROM tags WHERE id = $source);",
            "DELETE FROM tags WHERE id = $source;",
        })
        {
            using var command = Command(connection, transaction, sql);
            command.Parameters.AddWithValue("$source", sourceId);
            command.Parameters.AddWithValue("$target", targetId);
            command.Parameters.AddWithValue("$now", now);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>タグを消す（全作品から外し、別名も消す）。</summary>
    public void DeleteTag(string tagId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM tags WHERE id = $id;");
        command.Parameters.AddWithValue("$id", tagId);
        command.ExecuteNonQuery();
    }

    /// <summary>タグの別名をすべて外す。どの作品にも付いていなければタグも消える。</summary>
    public void RemoveTagAliases(string tagId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, "DELETE FROM tag_aliases WHERE tag_id = $id;"))
        {
            command.Parameters.AddWithValue("$id", tagId);
            command.ExecuteNonQuery();
        }
        DeleteUnusedTags(connection, transaction);
        transaction.Commit();
    }

    /// <summary>使われているタグと作品数（多い順、同数なら名前順）。</summary>
    public IReadOnlyList<(string Name, int Count)> GetTags()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT t.name, COUNT(*) FROM tags t JOIN work_tags wt ON wt.tag_id = t.id
            GROUP BY t.id ORDER BY COUNT(*) DESC, t.name;
            """);
        using var reader = command.ExecuteReader();
        var tags = new List<(string, int)>();
        while (reader.Read())
            tags.Add((reader.GetString(0), reader.GetInt32(1)));
        return tags;
    }

    // ---- フォルダー設定（§5.1） ----

    public IReadOnlyList<FolderSetting> GetFolderSettings()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT root_id, relative_path, handling, age_rating, is_music, format_id, grouping FROM folder_settings;");
        using var reader = command.ExecuteReader();
        var settings = new List<FolderSetting>();
        while (reader.Read())
        {
            settings.Add(new FolderSetting(
                reader.GetString(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : EnumText.Parse<FolderHandling>(reader.GetString(2)),
                reader.IsDBNull(3) ? null : EnumText.Parse<AgeRating>(reader.GetString(3)),
                reader.IsDBNull(4) ? null : reader.GetInt64(4) != 0,
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : FolderGrouping.Parse(reader.GetString(6))));
        }
        return settings;
    }

    /// <summary>
    /// 形式・音楽フォルダーを付けたあと、まだ走査し終えていないルート（v0.52.0。作品の分け方が変わる設定のあと、走査が途中で終わったもの）。
    /// </summary>
    public IReadOnlyList<string> GetRootsScannedBeforeFormatChange()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT DISTINCT f.root_id FROM folder_settings f JOIN library_roots r ON r.id = f.root_id
            WHERE (f.format_id IS NOT NULL OR f.is_music IS NOT NULL OR f.grouping IS NOT NULL) AND (r.last_scan_at IS NULL OR f.updated_at > r.last_scan_at);
            """);
        using var reader = command.ExecuteReader();
        var roots = new List<string>();
        while (reader.Read())
            roots.Add(reader.GetString(0));
        return roots;
    }

    /// <summary>フォルダーに設定を付ける（null の項目は親から受け継ぐ）。すべて null なら設定を外す。</summary>
    public void SetFolderSetting(FolderSetting setting)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, setting.IsEmpty
            ? "DELETE FROM folder_settings WHERE root_id = $root AND path_key = $key;"
            : """
              INSERT INTO folder_settings (root_id, relative_path, path_key, handling, age_rating, is_music, format_id, grouping, updated_at)
              VALUES ($root, $path, $key, $handling, $age, $music, $format, $grouping, $now)
              ON CONFLICT (root_id, path_key) DO UPDATE SET
                  relative_path = excluded.relative_path, handling = excluded.handling,
                  age_rating = excluded.age_rating, is_music = excluded.is_music, format_id = excluded.format_id,
                  grouping = excluded.grouping, updated_at = excluded.updated_at;
              """);
        var path = setting.RelativePath.Replace('/', '\\').Trim('\\');
        command.Parameters.AddWithValue("$root", setting.RootId);
        command.Parameters.AddWithValue("$path", path);
        command.Parameters.AddWithValue("$key", PathKey(path));
        command.Parameters.AddWithValue("$handling", setting.Handling is { } h ? EnumText.ToText(h) : DBNull.Value);
        command.Parameters.AddWithValue("$age", setting.AgeRating is { } a ? EnumText.ToText(a) : DBNull.Value);
        command.Parameters.AddWithValue("$music", setting.IsMusic is { } m ? (m ? 1 : 0) : DBNull.Value);
        command.Parameters.AddWithValue("$format", (object?)setting.FormatId ?? DBNull.Value);
        command.Parameters.AddWithValue("$grouping", (object?)setting.Grouping?.ToText() ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    // ---- フォルダーの形式（v0.44.0） ----

    /// <summary>自分で作った形式（作った順）。用意した形式（FolderFormats.BuiltIn）は含まない。</summary>
    public IReadOnlyList<FolderFormat> GetFolderFormats()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id, name, templates FROM folder_formats ORDER BY created_at, name;");
        using var reader = command.ExecuteReader();
        var formats = new List<FolderFormat>();
        while (reader.Read())
            formats.Add(new FolderFormat(reader.GetString(0), reader.GetString(1), reader.GetString(2).Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        return formats;
    }

    public FolderFormat AddFolderFormat(string name, IReadOnlyList<string> templates)
    {
        var format = new FolderFormat(NewId(), name, templates);
        using var connection = database.Open();
        using var command = Command(connection, null, "INSERT INTO folder_formats (id, name, templates, created_at) VALUES ($id, $name, $templates, $now);");
        command.Parameters.AddWithValue("$id", format.Id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$templates", string.Join("\n", templates));
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        return format;
    }

    /// <summary>形式を消す。その形式を付けたフォルダーは形式なし（親に従う）に戻す。</summary>
    public void DeleteFolderFormat(string formatId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE folder_settings SET format_id = NULL WHERE format_id = $id;
            DELETE FROM folder_settings WHERE handling IS NULL AND age_rating IS NULL AND is_music IS NULL AND format_id IS NULL AND grouping IS NULL;
            DELETE FROM folder_formats WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", formatId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    // ---- 名前の履歴（v0.25.0。ユーザー決定 2026-10-29: 古い名前はアプリ内に残す） ----

    /// <summary>名前を変えたことを残す（名前はファイル名・フォルダー名。拡張子を含む）。</summary>
    public void AddNameHistory(string workId, string oldName, string newName)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "INSERT INTO name_history (work_id, old_name, new_name, renamed_at) VALUES ($work, $old, $new, $now);");
        command.Parameters.AddWithValue("$work", workId);
        command.Parameters.AddWithValue("$old", oldName);
        command.Parameters.AddWithValue("$new", newName);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>作品の名前の履歴（新しい順）。</summary>
    public IReadOnlyList<NameHistoryEntry> GetNameHistory(string workId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT old_name, new_name, renamed_at FROM name_history WHERE work_id = $work ORDER BY id DESC;");
        command.Parameters.AddWithValue("$work", workId);
        using var reader = command.ExecuteReader();
        var entries = new List<NameHistoryEntry>();
        while (reader.Read())
            entries.Add(new NameHistoryEntry(reader.GetString(0), reader.GetString(1), ParseUtc(reader.GetString(2))));
        return entries;
    }

    // ---- 外国語の名前の訳（v0.26.0） ----

    /// <summary>覚えている訳（元の文字 → 訳）。</summary>
    public IReadOnlyDictionary<string, string> GetTranslations()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT source, translated FROM translations;");
        using var reader = command.ExecuteReader();
        var translations = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read())
            translations[reader.GetString(0)] = reader.GetString(1);
        return translations;
    }

    /// <summary>訳を覚える（同じ元の文字があれば置き換える）。engine は訳したもの（「Ollama: モデル名」など）。</summary>
    public void SetTranslation(string source, string translated, string engine)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO translations (source, translated, engine, created_at) VALUES ($source, $translated, $engine, $now)
            ON CONFLICT (source) DO UPDATE SET translated = excluded.translated, engine = excluded.engine, created_at = excluded.created_at;
            """);
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$translated", translated);
        command.Parameters.AddWithValue("$engine", engine);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>覚えている訳をすべて消す（件数を返す）。</summary>
    public int ClearTranslations()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM translations;");
        return command.ExecuteNonQuery();
    }

    // ---- 移動先プリセットと移動の計画（§5.10。P3-2） ----

    /// <summary>移動先プリセット（キーの順）。</summary>
    public IReadOnlyList<MovePreset> GetMovePresets()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, key, name, root_id, relative_path, subfolder FROM move_presets ORDER BY key, created_at;");
        using var reader = command.ExecuteReader();
        var presets = new List<MovePreset>();
        while (reader.Read())
        {
            presets.Add(new MovePreset(reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), EnumText.Parse<SubfolderRule>(reader.GetString(5))));
        }
        return presets;
    }

    /// <summary>移動先プリセットを足す。キーは空いている最も小さい番号（1〜9）。9 個とも使っていれば null。</summary>
    public MovePreset? AddMovePreset(string rootId, string relativePath, string name, SubfolderRule subfolder)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var used = new HashSet<int>();
        using (var keys = Command(connection, transaction, "SELECT key FROM move_presets;"))
        using (var reader = keys.ExecuteReader())
        {
            while (reader.Read())
                used.Add(reader.GetInt32(0));
        }
        var key = Enumerable.Range(1, 9).FirstOrDefault(k => !used.Contains(k));
        if (key == 0)
            return null;
        var preset = new MovePreset(NewId(), key, name, rootId, relativePath.Replace('/', '\\').Trim('\\'), subfolder);
        using (var command = Command(connection, transaction, """
            INSERT INTO move_presets (id, key, name, root_id, relative_path, subfolder, created_at)
            VALUES ($id, $key, $name, $root, $path, $sub, $now);
            """))
        {
            command.Parameters.AddWithValue("$id", preset.Id);
            command.Parameters.AddWithValue("$key", preset.Key);
            command.Parameters.AddWithValue("$name", preset.Name);
            command.Parameters.AddWithValue("$root", preset.RootId);
            command.Parameters.AddWithValue("$path", preset.RelativePath);
            command.Parameters.AddWithValue("$sub", EnumText.ToText(subfolder));
            command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
            command.ExecuteNonQuery();
        }
        transaction.Commit();
        return preset;
    }

    /// <summary>名前と小分けを変える。</summary>
    public void UpdateMovePreset(string presetId, string name, SubfolderRule subfolder)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE move_presets SET name = $name, subfolder = $sub WHERE id = $id;");
        command.Parameters.AddWithValue("$id", presetId);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$sub", EnumText.ToText(subfolder));
        command.ExecuteNonQuery();
    }

    /// <summary>キー（1〜9）を変える。その番号を使っているプリセットがあれば、番号を入れ替える。</summary>
    public void SetMovePresetKey(string presetId, int key)
    {
        if (key is < 1 or > 9)
            throw new ArgumentOutOfRangeException(nameof(key));
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE move_presets SET key = (SELECT key FROM move_presets WHERE id = $id) WHERE key = $key AND id <> $id;
            UPDATE move_presets SET key = $key WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", presetId);
        command.Parameters.AddWithValue("$key", key);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>プリセットを消す。そのプリセットで計画に積んでいた作品は計画から外す（受信箱に戻る）。</summary>
    public void DeleteMovePreset(string presetId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, """
            UPDATE works SET planned_preset = NULL, planned_at = NULL WHERE planned_preset = $id;
            DELETE FROM move_presets WHERE id = $id;
            """);
        command.Parameters.AddWithValue("$id", presetId);
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    // ---- タグで整理する規則（v0.41.0） ----

    /// <summary>タグで整理する規則（作った順）。</summary>
    public IReadOnlyList<TagMoveRule> GetTagMoveRules()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT id, tag_name, preset_id FROM tag_move_rules ORDER BY created_at, tag_name;");
        using var reader = command.ExecuteReader();
        var rules = new List<TagMoveRule>();
        while (reader.Read())
            rules.Add(new TagMoveRule(reader.GetString(0), reader.GetString(1), reader.GetString(2)));
        return rules;
    }

    /// <summary>規則を足す。同じタグの規則があれば移動先を差し替える。</summary>
    public TagMoveRule SetTagMoveRule(string tagName, string presetId)
    {
        var name = TagNames.Clean(tagName);
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO tag_move_rules (id, tag_key, tag_name, preset_id, created_at) VALUES ($id, $key, $name, $preset, $now)
            ON CONFLICT(tag_key) DO UPDATE SET tag_name = excluded.tag_name, preset_id = excluded.preset_id
            RETURNING id;
            """);
        command.Parameters.AddWithValue("$id", NewId());
        command.Parameters.AddWithValue("$key", TagNames.Key(name));
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$preset", presetId);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        return new TagMoveRule((string)command.ExecuteScalar()!, name, presetId);
    }

    public void DeleteTagMoveRule(string ruleId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM tag_move_rules WHERE id = $id;");
        command.Parameters.AddWithValue("$id", ruleId);
        command.ExecuteNonQuery();
    }

    /// <summary>作品を移動の計画に積む（presetId が null なら計画から外す）。ファイルは変えない。</summary>
    public void SetPlannedMove(IReadOnlyCollection<string> workIds, string? presetId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE works SET planned_preset = $preset, planned_at = $at WHERE id = $id;");
        command.Parameters.AddWithValue("$preset", (object?)presetId ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", presetId is null ? DBNull.Value : Utc(DateTime.UtcNow));
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in workIds)
        {
            pId.Value = id;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    // ---- アプリでのファイル操作の反映 ----

    /// <summary>
    /// 名前の変更・移動を反映する（作品 ID・手動の値・タグは保つ）。moves の From は今のルート、To は targetRootId（null なら今のルート）からの相対パス
    /// （フォルダーなら配下も移る）。タイトルと自動検出値は新しい名前から作り直す。手動で直したタイトル・項目は変えない。
    /// 移動先のパスに「見つからない」の古い記録が残っていれば消す（先が空いていることは実行の前に確かめてある）。
    /// </summary>
    public void RelocateWork(string workId, IReadOnlyList<(string From, string To)> moves, string title, IReadOnlyList<NameFact> facts,
        string? targetRootId = null)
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
            "UPDATE folder_settings SET root_id = $newRoot, relative_path = $path, path_key = $key WHERE root_id = $root AND path_key = $old;"))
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

        using (var clear = Command(connection, transaction, """
            DELETE FROM work_facts
            WHERE work_id = $id AND pattern <> 'manual'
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

    /// <summary>作品を DB から除く（アプリでごみ箱へ移したとき）。ほかの作品が使っていないファイルの記録も消す。</summary>
    public void RemoveWork(string workId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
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
        transaction.Commit();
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

    // ---- バックアップ連動（§5.12。P4-2） ----

    /// <summary>ルートで今までに見つけたファイル（作品の中身。見つからなくなったものも含む）のパスのキー（v0.50.0: 走査で新しく入ったファイルを知るため）。</summary>
    public HashSet<string> GetAssetPathKeys(string rootId)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "SELECT path_key FROM assets WHERE root_id = $root;");
        command.Parameters.AddWithValue("$root", rootId);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        while (reader.Read())
            keys.Add(reader.GetString(0));
        return keys;
    }

    /// <summary>写し先を登録・変更する（v0.63.0: 登録の中の写す元のフォルダー sourcePath ごと。"" は登録の全体）。</summary>
    public void SetBackupPair(string rootId, VolumeInfo volume, string relativePath, string sourcePath = "")
    {
        sourcePath = sourcePath.Replace('/', '\\').Trim('\\');
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var volumeId = UpsertVolume(connection, transaction, volume);
        using var command = Command(connection, transaction, """
            INSERT INTO backup_pairs (root_id, source_path, source_key, volume_id, relative_path, created_at)
            VALUES ($root, $source, $key, $volume, $relative, $now)
            ON CONFLICT (root_id, source_key) DO UPDATE SET volume_id = excluded.volume_id, relative_path = excluded.relative_path,
                source_path = excluded.source_path;
            """);
        command.Parameters.AddWithValue("$root", rootId);
        command.Parameters.AddWithValue("$source", sourcePath);
        command.Parameters.AddWithValue("$key", PathKey(sourcePath));
        command.Parameters.AddWithValue("$volume", volumeId);
        command.Parameters.AddWithValue("$relative", relativePath);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    /// <summary>
    /// 写し先の登録を外す（バックアップ側のファイルには触れない）。v0.63.0: 写す元のフォルダーごと。その下で、ほかの写し先に
    /// 当たらなくなる待っている反映を取り消し、削除予定も取り消す。
    /// </summary>
    public void RemoveBackupPair(string rootId, string sourcePath = "")
    {
        var sourceKey = PathKey(sourcePath);
        if (!GetBackupPairs().Any(p => p.RootId == rootId && PathKey(p.SourcePath) == sourceKey))
            return; // 写し先がなければ何も取り消さない（上の写し先の反映は残す）
        var others = GetBackupPairs().Where(p => p.RootId == rootId && PathKey(p.SourcePath) != sourceKey).Select(p => PathKey(p.SourcePath)).ToList();
        bool Lost(string path)
        {
            var key = PathKey(path);
            bool Under(string prefix) => prefix.Length == 0 || key == prefix || key.StartsWith(prefix + "\\", StringComparison.Ordinal);
            // この写し先に当たっていて（ほかに、もっと長く当たる写し先がない）
            return Under(sourceKey) && !others.Any(o => o.Length > sourceKey.Length && Under(o));
        }
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        var tasks = new List<string>();
        using (var read = Command(connection, transaction, "SELECT id, from_root, from_path, to_root, to_path FROM backup_queue WHERE from_root = $root OR to_root = $root;"))
        {
            read.Parameters.AddWithValue("$root", rootId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if ((reader.GetString(1) == rootId && Lost(reader.GetString(2))) || (reader.GetString(3) == rootId && Lost(reader.GetString(4))))
                    tasks.Add(reader.GetString(0));
            }
        }
        var deletions = new List<string>();
        using (var read = Command(connection, transaction,
            "SELECT id, relative_path FROM pending_backup_deletions WHERE root_id = $root AND state IN ('pending', 'failed');"))
        {
            read.Parameters.AddWithValue("$root", rootId);
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                if (Lost(reader.GetString(1)))
                    deletions.Add(reader.GetString(0));
            }
        }
        using (var command = Command(connection, transaction, "DELETE FROM backup_pairs WHERE root_id = $root AND source_key = $key;"))
        {
            command.Parameters.AddWithValue("$root", rootId);
            command.Parameters.AddWithValue("$key", sourceKey);
            command.ExecuteNonQuery();
        }
        using (var command = Command(connection, transaction, "DELETE FROM backup_queue WHERE id = $id;"))
        {
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var task in tasks)
            {
                id.Value = task;
                command.ExecuteNonQuery();
            }
        }
        using (var command = Command(connection, transaction, "UPDATE pending_backup_deletions SET state = 'cancelled', finished_at = $now WHERE id = $id;"))
        {
            command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
            var id = command.Parameters.Add("$id", SqliteType.Text);
            foreach (var deletion in deletions)
            {
                id.Value = deletion;
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
    }

    public IReadOnlyList<BackupPair> GetBackupPairs()
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT b.root_id, v.volume_guid, b.relative_path, v.last_mount, b.source_path
            FROM backup_pairs b JOIN volumes v ON v.id = b.volume_id ORDER BY b.created_at;
            """);
        using var reader = command.ExecuteReader();
        var pairs = new List<BackupPair>();
        while (reader.Read())
            pairs.Add(new BackupPair(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4)));
        return pairs;
    }

    /// <summary>バックアップ側へ反映する操作を、この順に積む（作品 1 件の本体と付属ファイル）。</summary>
    public void EnqueueBackupTasks(string operation, IReadOnlyList<(string FromRoot, string FromPath, string ToRoot, string ToPath)> tasks)
    {
        if (tasks.Count == 0)
            return;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        long seq;
        using (var max = Command(connection, transaction, "SELECT COALESCE(MAX(seq), 0) FROM backup_queue;"))
            seq = (long)max.ExecuteScalar()!;
        using var command = Command(connection, transaction, """
            INSERT INTO backup_queue (id, seq, op, from_root, from_path, to_root, to_path, created_at)
            VALUES ($id, $seq, $op, $fromRoot, $fromPath, $toRoot, $toPath, $now);
            """);
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        var pSeq = command.Parameters.Add("$seq", SqliteType.Integer);
        command.Parameters.AddWithValue("$op", operation);
        var pFromRoot = command.Parameters.Add("$fromRoot", SqliteType.Text);
        var pFromPath = command.Parameters.Add("$fromPath", SqliteType.Text);
        var pToRoot = command.Parameters.Add("$toRoot", SqliteType.Text);
        var pToPath = command.Parameters.Add("$toPath", SqliteType.Text);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        foreach (var task in tasks)
        {
            pId.Value = NewId();
            pSeq.Value = ++seq;
            pFromRoot.Value = task.FromRoot;
            pFromPath.Value = task.FromPath;
            pToRoot.Value = task.ToRoot;
            pToPath.Value = task.ToPath;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>待っている・失敗した反映（積んだ順）。</summary>
    public IReadOnlyList<BackupTask> GetBackupTasks()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, seq, op, from_root, from_path, to_root, to_path, state, error, created_at FROM backup_queue ORDER BY seq;");
        using var reader = command.ExecuteReader();
        var tasks = new List<BackupTask>();
        while (reader.Read())
        {
            tasks.Add(new BackupTask(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.IsDBNull(8) ? null : reader.GetString(8), ParseUtc(reader.GetString(9))));
        }
        return tasks;
    }

    /// <summary>反映の状態を変える。state が done なら一覧から消す。</summary>
    public void SetBackupTaskState(string id, string state, string? error)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, state == "done"
            ? "DELETE FROM backup_queue WHERE id = $id;"
            : "UPDATE backup_queue SET state = $state, error = $error WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    /// <summary>バックアップ削除予定に登録する（paths はルートからの相対パス）。</summary>
    public void AddPendingBackupDeletions(string rootId, IReadOnlyList<string> paths, DateTime deletedAtUtc, DateTime dueAtUtc)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction,
            "INSERT INTO pending_backup_deletions (id, root_id, relative_path, deleted_at, due_at) VALUES ($id, $root, $path, $deleted, $due);");
        var pId = command.Parameters.Add("$id", SqliteType.Text);
        command.Parameters.AddWithValue("$root", rootId);
        var pPath = command.Parameters.Add("$path", SqliteType.Text);
        command.Parameters.AddWithValue("$deleted", Utc(deletedAtUtc));
        command.Parameters.AddWithValue("$due", Utc(dueAtUtc));
        foreach (var path in paths)
        {
            pId.Value = NewId();
            pPath.Value = path;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>バックアップ削除予定（予定日の順）。includeFinished なら済んだもの・取り消したものも返す。</summary>
    public IReadOnlyList<PendingBackupDeletion> GetPendingBackupDeletions(bool includeFinished = false)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, root_id, relative_path, deleted_at, due_at, state, error, finished_at FROM pending_backup_deletions"
            + (includeFinished ? "" : " WHERE state IN ('pending', 'failed')") + " ORDER BY due_at, relative_path;");
        using var reader = command.ExecuteReader();
        var list = new List<PendingBackupDeletion>();
        while (reader.Read())
        {
            list.Add(new PendingBackupDeletion(reader.GetString(0), reader.GetString(1), reader.GetString(2), ParseUtc(reader.GetString(3)),
                ParseUtc(reader.GetString(4)), reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : ParseUtc(reader.GetString(7))));
        }
        return list;
    }

    /// <summary>削除予定の状態を変える（done / failed / cancelled）。</summary>
    public void SetBackupDeletionState(string id, string state, string? error, DateTime? finishedAtUtc)
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "UPDATE pending_backup_deletions SET state = $state, error = $error, finished_at = $finished WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$state", state);
        command.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        command.Parameters.AddWithValue("$finished", finishedAtUtc is { } at ? Utc(at) : DBNull.Value);
        command.ExecuteNonQuery();
    }

    // ---- パターン辞書の設定 ----

    /// <summary>無効にした組み込みパターンの ID と、ユーザー定義パターン。</summary>
    public (IReadOnlyList<string> DisabledBuiltins, IReadOnlyList<(string Id, string Name, string Regex, bool Enabled)> UserPatterns) GetNamingPatterns()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, name, regex, enabled, builtin FROM naming_patterns ORDER BY created_at, id;");
        using var reader = command.ExecuteReader();
        var disabled = new List<string>();
        var user = new List<(string, string, string, bool)>();
        while (reader.Read())
        {
            var enabled = reader.GetInt64(3) != 0;
            if (reader.GetInt64(4) != 0)
            {
                if (!enabled)
                    disabled.Add(reader.GetString(0));
            }
            else if (!reader.IsDBNull(2))
            {
                user.Add((reader.GetString(0), reader.GetString(1), reader.GetString(2), enabled));
            }
        }
        return (disabled, user);
    }

    /// <summary>組み込みパターン（"P5" 等）の有効/無効を切り替える。次の走査から反映する。</summary>
    public void SetBuiltinPatternEnabled(string patternId, bool enabled)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, """
            INSERT INTO naming_patterns (id, name, enabled, builtin, created_at) VALUES ($id, $id, $enabled, 1, $now)
            ON CONFLICT (id) DO UPDATE SET enabled = excluded.enabled;
            """);
        command.Parameters.AddWithValue("$id", patternId);
        command.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
    }

    /// <summary>ユーザー定義パターンを追加して ID を返す。正規表現の検査は呼び出し側で行う。</summary>
    public string AddUserPattern(string name, string regex)
    {
        using var connection = database.Open();
        var id = NewId();
        using var command = Command(connection, null, """
            INSERT INTO naming_patterns (id, name, regex, enabled, builtin, created_at) VALUES ($id, $name, $regex, 1, 0, $now);
            """);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$regex", regex);
        command.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        command.ExecuteNonQuery();
        return id;
    }

    // ---- 読み出し ----

    /// <summary>作品の一覧（タイトルの自然順）。ids を渡すとその作品だけを読む（変更した作品の読み直し）。</summary>
    public IReadOnlyList<WorkSummary> ListWorks(IReadOnlyCollection<string>? ids = null)
    {
        var idsJson = ids is null ? null : System.Text.Json.JsonSerializer.Serialize(ids);
        using var connection = database.Open();
        using var command = Command(connection, null, """
            SELECT w.id, w.root_id, w.source_path, w.unit, w.kind, w.title, w.age_rating, w.needs_review,
                   w.detect_reason, w.availability, w.size_bytes, w.updated_at, w.thumb_path, w.thumb_mode,
                   EXISTS (SELECT 1 FROM field_locks l WHERE l.work_id = w.id AND l.field = 'age_rating'),
                   w.created_at,
                   w.modified_at,
                   w.favorite,
                   w.reviewed_at,
                   w.planned_preset,
                   (SELECT h.old_name FROM name_history h WHERE h.work_id = w.id ORDER BY h.id DESC LIMIT 1),
                   (SELECT p.total_ms FROM play_time p WHERE p.work_id = w.id),
                   w.main_ext,
                   EXISTS (SELECT 1 FROM ai_tags a JOIN tags t ON t.name_key = a.tag_key JOIN work_tags wt ON wt.tag_id = t.id AND wt.work_id = a.work_id
                           WHERE a.work_id = w.id AND a.added = 1)
            FROM works w JOIN library_roots r ON r.id = w.root_id
            WHERE r.enabled = 1 AND ($ids IS NULL OR w.id IN (SELECT value FROM json_each($ids)));
            """);
        command.Parameters.AddWithValue("$ids", (object?)idsJson ?? DBNull.Value);
        var facts = ReadAllFacts(connection, idsJson);
        var tags = ReadAllTags(connection, idsJson);
        using var reader = command.ExecuteReader();
        var works = new List<WorkSummary>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            works.Add(new WorkSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                EnumText.Parse<WorkUnit>(reader.GetString(3)),
                EnumText.Parse<MediaKind>(reader.GetString(4)),
                reader.GetString(5),
                EnumText.Parse<AgeRating>(reader.GetString(6)),
                reader.GetInt64(7) != 0,
                reader.IsDBNull(8) ? null : reader.GetString(8),
                EnumText.Parse<Availability>(reader.GetString(9)),
                reader.GetInt64(10),
                ParseUtc(reader.GetString(11)),
                reader.IsDBNull(12) ? null : reader.GetString(12),
                EnumText.Parse<ThumbnailMode>(reader.GetString(13)))
            {
                Facts = facts.TryGetValue(id, out var list) ? list : [],
                AgeRatingIsManual = reader.GetInt64(14) != 0,
                CreatedAt = ParseUtc(reader.GetString(15)),
                ModifiedAt = reader.IsDBNull(16) ? null : ParseUtc(reader.GetString(16)),
                IsFavorite = reader.GetInt64(17) != 0,
                ReviewedAt = reader.IsDBNull(18) ? null : ParseUtc(reader.GetString(18)),
                PlannedPresetId = reader.IsDBNull(19) ? null : reader.GetString(19),
                PreviousName = reader.IsDBNull(20) ? null : reader.GetString(20),
                PlayTime = reader.IsDBNull(21) ? TimeSpan.Zero : TimeSpan.FromMilliseconds(reader.GetInt64(21)),
                MainExtension = reader.IsDBNull(22) ? null : reader.GetString(22),
                HasAiTags = reader.GetInt64(23) != 0,
                Tags = tags.TryGetValue(id, out var tagList) ? tagList : [],
            });
        }
        works.Sort((a, b) => NaturalStringComparer.Instance.Compare(a.Title, b.Title));
        return works;
    }

    /// <summary>全作品のタグを作品 ID ごとに読む（名前順）。</summary>
    private static Dictionary<string, List<string>> ReadAllTags(SqliteConnection connection, string? idsJson)
    {
        using var command = Command(connection, null, """
            SELECT wt.work_id, t.name FROM work_tags wt JOIN tags t ON t.id = wt.tag_id
            WHERE $ids IS NULL OR wt.work_id IN (SELECT value FROM json_each($ids)) ORDER BY t.name;
            """);
        command.Parameters.AddWithValue("$ids", (object?)idsJson ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var tags = new Dictionary<string, List<string>>();
        while (reader.Read())
        {
            var workId = reader.GetString(0);
            if (!tags.TryGetValue(workId, out var list))
                tags[workId] = list = [];
            list.Add(reader.GetString(1));
        }
        return tags;
    }

    /// <summary>全作品の値を作品 ID ごとに読む（登録順）。</summary>
    private static Dictionary<string, List<NameFact>> ReadAllFacts(SqliteConnection connection, string? idsJson)
    {
        using var command = Command(connection, null, """
            SELECT work_id, field, value, pattern FROM work_facts
            WHERE $ids IS NULL OR work_id IN (SELECT value FROM json_each($ids)) ORDER BY rowid;
            """);
        command.Parameters.AddWithValue("$ids", (object?)idsJson ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var facts = new Dictionary<string, List<NameFact>>();
        while (reader.Read())
        {
            var workId = reader.GetString(0);
            if (!facts.TryGetValue(workId, out var list))
                facts[workId] = list = [];
            list.Add(new NameFact(reader.GetString(1), reader.GetString(2), reader.GetString(3)));
        }
        return facts;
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

    // ---- メディアの定義（v0.54.0。docs/design/media-definitions.md） ----

    /// <summary>メディアの定義を並び順で（対象フォルダーつき）。</summary>
    public IReadOnlyList<MediaDefinition> GetMediaDefinitions()
    {
        using var connection = database.Open();
        var folders = new Dictionary<string, List<MediaFolder>>(StringComparer.Ordinal);
        using (var command = Command(connection, null, "SELECT media_id, root_id, relative_path FROM media_folders ORDER BY root_id, relative_path;"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (!folders.TryGetValue(reader.GetString(0), out var list))
                    folders[reader.GetString(0)] = list = [];
                list.Add(new MediaFolder(reader.GetString(1), reader.GetString(2)));
            }
        }
        using var select = Command(connection, null, """
            SELECT id, name, icon, open_as, builtin_key, sort_order, hidden, extensions_json, grouping_json, read_ai_prompt FROM media_definitions ORDER BY sort_order, name;
            """);
        using var rows = select.ExecuteReader();
        var media = new List<MediaDefinition>();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            var extensions = System.Text.Json.JsonSerializer.Deserialize<List<string>>(rows.GetString(7)) ?? [];
            media.Add(new MediaDefinition(id, rows.GetString(1), rows.GetString(2), EnumText.Parse<MediaKind>(rows.GetString(3)),
                rows.IsDBNull(4) ? null : rows.GetString(4), rows.GetInt32(5), rows.GetInt32(6) != 0, extensions,
                folders.TryGetValue(id, out var list) ? list : [])
            {
                Grouping = rows.IsDBNull(8) ? null : FolderGrouping.Parse(rows.GetString(8)),
                ReadAiPrompt = rows.GetInt32(9) != 0,
            });
        }
        return media;
    }

    /// <summary>名前・アイコン・左の一覧に出すかを変える（名前は空・ほかのメディアと同じは不可。呼ぶ側で確かめる）。</summary>
    public void UpdateMediaDefinition(string id, string name, string icon, bool hidden)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "UPDATE media_definitions SET name = $name, icon = $icon, hidden = $hidden WHERE id = $id;");
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$icon", icon);
        command.Parameters.AddWithValue("$hidden", hidden ? 1 : 0);
        command.ExecuteNonQuery();
    }

    /// <summary>自分のメディアを足す（v0.55.0。D7。並びはいちばん下）。名前・アイコンは呼ぶ側で確かめる。</summary>
    public MediaDefinition AddMediaDefinition(string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false)
    {
        var id = NewId();
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, """
            INSERT INTO media_definitions (id, name, icon, open_as, builtin_key, sort_order, extensions_json, grouping_json, hidden, read_ai_prompt)
            VALUES ($id, $name, $icon, $openAs, NULL, (SELECT COALESCE(MAX(sort_order), -1) + 1 FROM media_definitions), $ext, $grouping, 0, $prompt);
            """))
        {
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$icon", icon);
            command.Parameters.AddWithValue("$openAs", EnumText.ToText(openAs));
            command.Parameters.AddWithValue("$ext", System.Text.Json.JsonSerializer.Serialize(extensions));
            command.Parameters.AddWithValue("$grouping", (object?)grouping?.ToText() ?? DBNull.Value);
            command.Parameters.AddWithValue("$prompt", readAiPrompt ? 1 : 0);
            command.ExecuteNonQuery();
        }
        ReplaceMediaFolders(connection, transaction, id, folders);
        transaction.Commit();
        return GetMediaDefinitions().First(m => m.Id == id);
    }

    /// <summary>
    /// メディアの中身を変える（v0.55.0。名前・アイコン・開き方・拡張子・まとめ方・対象フォルダー）。基本メディアの開き方は変えない（固定）。
    /// まとめ方は「このメディアで選んだもの」を覚えるだけで、フォルダーへの書き込みは呼ぶ側（D16。重なりの確認のあと）。
    /// </summary>
    public void SaveMediaDefinition(string id, string name, string icon, MediaKind openAs, IReadOnlyList<string> extensions,
        IReadOnlyList<MediaFolder> folders, FolderGrouping? grouping, bool readAiPrompt = false)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using (var command = Command(connection, transaction, """
            UPDATE media_definitions SET name = $name, icon = $icon,
                open_as = CASE WHEN builtin_key IS NULL THEN $openAs ELSE open_as END,
                extensions_json = $ext, grouping_json = $grouping, read_ai_prompt = $prompt
            WHERE id = $id;
            """))
        {
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$icon", icon);
            command.Parameters.AddWithValue("$openAs", EnumText.ToText(openAs));
            command.Parameters.AddWithValue("$ext", System.Text.Json.JsonSerializer.Serialize(extensions));
            command.Parameters.AddWithValue("$grouping", (object?)grouping?.ToText() ?? DBNull.Value);
            command.Parameters.AddWithValue("$prompt", readAiPrompt ? 1 : 0);
            command.ExecuteNonQuery();
        }
        ReplaceMediaFolders(connection, transaction, id, folders);
        transaction.Commit();
    }

    private static void ReplaceMediaFolders(SqliteConnection connection, SqliteTransaction transaction, string id, IReadOnlyList<MediaFolder> folders)
    {
        using (var clear = Command(connection, transaction, "DELETE FROM media_folders WHERE media_id = $id;"))
        {
            clear.Parameters.AddWithValue("$id", id);
            clear.ExecuteNonQuery();
        }
        using var insert = Command(connection, transaction,
            "INSERT OR IGNORE INTO media_folders (media_id, root_id, relative_path) VALUES ($id, $root, $path);");
        insert.Parameters.AddWithValue("$id", id);
        var (pRoot, pPath) = (insert.Parameters.Add("$root", SqliteType.Text), insert.Parameters.Add("$path", SqliteType.Text));
        foreach (var folder in folders)
        {
            (pRoot.Value, pPath.Value) = (folder.RootId, folder.RelativePath.Replace('/', '\\').Trim('\\'));
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>自分のメディアを消す（v0.55.0。D18: 基本メディアは消せない。作品・ファイル・フォルダーのまとめ方には触れない）。消せたら true。</summary>
    public bool DeleteMediaDefinition(string id)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, "DELETE FROM media_definitions WHERE id = $id AND builtin_key IS NULL;");
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>左の一覧の並び順（ids の順に 0, 1, 2…）。</summary>
    public void SetMediaOrder(IReadOnlyList<string> ids)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = Command(connection, transaction, "UPDATE media_definitions SET sort_order = $order WHERE id = $id;");
        var (pOrder, pId) = (command.Parameters.Add("$order", SqliteType.Integer), command.Parameters.Add("$id", SqliteType.Text));
        for (var i = 0; i < ids.Count; i++)
        {
            (pOrder.Value, pId.Value) = (i, ids[i]);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    /// <summary>Windows のパスは大文字小文字を区別しないので、照合用のキーを大文字で持つ。</summary>
    public static string PathKey(string relativePath) => relativePath.Replace('/', '\\').Trim('\\').ToUpperInvariant();

    private static bool IsUnder(string path, string prefix)
    {
        if (prefix.Length == 0) return true;
        var key = PathKey(path);
        var prefixKey = PathKey(prefix);
        return key == prefixKey || key.StartsWith(prefixKey + "\\", StringComparison.Ordinal);
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    private static object? ScalarWith(SqliteConnection connection, SqliteTransaction transaction, string sql, (string Name, object Value) parameter)
    {
        using var command = Command(connection, transaction, sql);
        command.Parameters.AddWithValue(parameter.Name, parameter.Value);
        return command.ExecuteScalar();
    }

    private static string NewId() => Guid.NewGuid().ToString("D");

    private static string Utc(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static DateTime ParseUtc(string text) =>
        DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
}
