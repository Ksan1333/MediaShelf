using System.Globalization;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>走査の結果を DB に反映する（新しい作品・見つからなくなった作品・まとめ直した作品）。</summary>
public sealed partial class CatalogStore
{
    /// <summary>
    /// ルートの中の、ファイルがある作品の ID（scope があれば、そのフォルダー（ルートからの相対パス）のどれかの中だけ）。
    /// 走査のあとに自動のタグを付ける作品を選ぶ（2026-11-12 ユーザー希望「全体的に動作を軽量化」: 前はダウンロードを取り込むたびに全作品を読んでいた）。
    /// </summary>
    public IReadOnlyList<string> ListPresentWorkIds(string rootId, IReadOnlyCollection<string>? scope) => ListWorkIdsIn(rootId, scope, includeMissing: false);

    /// <summary>
    /// ルートの中の作品の ID（scope があれば、そのフォルダーのどれかの中だけ。includeMissing が false なら見つからない作品を除く）。
    /// 2026-11-17: フォルダーの名前の変更は、中の作品を選ぶのにライブラリ全体（見つからない作品とそのタグを含めて）を読んでいた。
    /// 名前の欄に 1 文字打つたびに確かめるので、そのたびに画面が止まっていた。
    /// </summary>
    public IReadOnlyList<string> ListWorkIdsIn(string rootId, IReadOnlyCollection<string>? scope, bool includeMissing) =>
        [.. ListWorkPathsIn(rootId, scope, includeMissing).Select(w => w.Id)];

    /// <summary>ルートの中の作品の ID とパス（ListWorkIdsIn と同じ作品。タグなどは読まない）。</summary>
    public IReadOnlyList<(string Id, string SourcePath)> ListWorkPathsIn(string rootId, IReadOnlyCollection<string>? scope, bool includeMissing)
    {
        using var connection = database.Open();
        using var read = Command(connection, null,
            "SELECT id, source_path FROM works WHERE root_id = $root AND ($missing = 1 OR availability <> 'missing');");
        read.Parameters.AddWithValue("$root", rootId);
        read.Parameters.AddWithValue("$missing", includeMissing ? 1 : 0);
        using var reader = read.ExecuteReader();
        var works = new List<(string, string)>();
        while (reader.Read())
        {
            var path = reader.GetString(1);
            if (scope is null || scope.Any(prefix => IsUnder(path, prefix)))
                works.Add((reader.GetString(0), path));
        }
        return works;
    }

    /// <summary>
    /// 作品の ID だけ（見つからない作品も含む。ListWorks() で読む作品と同じ、使っているルートの作品）。
    /// 2026-11-17: 走査の前に「前からあった作品」を覚えるのに、作品をタグごとすべて（見つからない作品の分も）読んでいた。
    /// </summary>
    public HashSet<string> ListWorkIds()
    {
        using var connection = database.Open();
        using var read = Command(connection, null, "SELECT w.id FROM works w JOIN library_roots r ON r.id = w.root_id WHERE r.enabled = 1;");
        using var reader = read.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read())
            ids.Add(reader.GetString(0));
        return ids;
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
    /// <param name="scope">
    /// 走査したフォルダー（ルートからの相対パス。v1.15.0: メディアごとの再走査。2026-11-11 ユーザー指示「走査するときはそのメディアだけを対象にして。全部走査しないで」）。
    /// null ならルート全体。指定したときは、その中の作品だけを見つからない・外すの対象にし、ルートの「最後に走査した日時」は変えない（形式の変更のあとの走査は残る）。
    /// </param>
    public ScanSummary ApplyScan(string rootId, IReadOnlyList<WorkCandidate> candidates, IReadOnlyList<ScanIssue> issues,
        DateTime startedUtc, IReadOnlyCollection<string>? unreadablePrefixes = null, IReadOnlyCollection<string>? presentPaths = null,
        IReadOnlyCollection<string>? scope = null)
    {
        Func<string, bool> inScope = scope is null ? _ => true : path => scope.Any(prefix => IsUnder(path, prefix));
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

        // 自動検出値は毎回作り直す。手動の値・保存したページにあった値（PagePattern）と、手動で編集した項目（field_locks の fact:項目）は残す
        using var clearFacts = Command(connection, transaction, $"""
            DELETE FROM work_facts
            WHERE work_id = $work AND pattern NOT IN ('manual', '{PagePattern}')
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

        RemoveAbsorbedWorks(connection, transaction, rootId, scanId, inScope);
        if (presentPaths is { Count: > 0 })
            RemoveUnseenPresentWorks(connection, transaction, rootId, scanId, presentPaths);
        var missing = MarkUnseenMissing(connection, transaction, "works", rootId, scanId, now, unreadablePrefixes, inScope);
        MarkUnseenMissing(connection, transaction, "assets", rootId, scanId, now, unreadablePrefixes, inScope);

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

        // フォルダーだけの走査では、今回の作品だけ更新日を直し、ルートの最後の走査日時は変えない
        using (var finish = Command(connection, transaction, scope is null ? """
            UPDATE works SET modified_at =
                (SELECT MAX(a.modified_at) FROM work_assets wa JOIN assets a ON a.id = wa.asset_id WHERE wa.work_id = works.id)
                WHERE root_id = $root;
            UPDATE scan_runs SET finished_at = $now, state = 'completed', works_found = $works, issues = $issues WHERE id = $id;
            UPDATE library_roots SET last_scan_at = $now WHERE id = $root;
            """ : """
            UPDATE works SET modified_at =
                (SELECT MAX(a.modified_at) FROM work_assets wa JOIN assets a ON a.id = wa.asset_id WHERE wa.work_id = works.id)
                WHERE root_id = $root AND last_scan_id = $id;
            UPDATE scan_runs SET finished_at = $now, state = 'completed', works_found = $works, issues = $issues WHERE id = $id;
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
    private static List<string> FindAbsorbedWorks(SqliteConnection connection, SqliteTransaction transaction, string rootId, string scanId,
        Func<string, bool> inScope)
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
                    if (inScope(key))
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
    /// タグ・お気に入り・手で直した値・しおり・ゲームの設定と遊んだ時間がある作品は残す（このあと「見つからない」になる。これまでと同じ）。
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
              AND favorite = 0 AND rating = 0 AND color_label IS NULL
              AND NOT EXISTS (SELECT 1 FROM work_tags WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM game_settings WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM collection_items WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM bookmarks WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM play_time WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM work_facts WHERE work_id = works.id AND pattern = 'manual');
            """);
        var pId = delete.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in unseen)
        {
            pId.Value = id;
            delete.ExecuteNonQuery();
        }
    }

    private static void RemoveAbsorbedWorks(SqliteConnection connection, SqliteTransaction transaction, string rootId, string scanId,
        Func<string, bool> inScope)
    {
        using var delete = Command(connection, transaction, """
            DELETE FROM works
            WHERE id = $id
              AND favorite = 0 AND rating = 0 AND color_label IS NULL
              AND NOT EXISTS (SELECT 1 FROM work_tags WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM game_settings WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM collection_items WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM bookmarks WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM play_time WHERE work_id = works.id)
              AND NOT EXISTS (SELECT 1 FROM work_facts WHERE work_id = works.id AND pattern = 'manual');
            """);
        var pId = delete.Parameters.Add("$id", SqliteType.Text);
        var absorbed = FindAbsorbedWorks(connection, transaction, rootId, scanId, inScope);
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
    /// 追加した日（いちばん古いもの）と、すべて確認済みだったときの確認済みの印も引き継ぐ（最近追加・新着の整理に出し直さない）。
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
            INSERT OR IGNORE INTO collection_items (id, collection_id, work_id, position, note, added_at)
                SELECT lower(hex(randomblob(16))), c.collection_id, p.new_id, c.position, c.note, c.added_at
                FROM carry_pairs p JOIN collection_items c ON c.work_id = p.old_id;
            UPDATE view_events SET work_id = (SELECT MIN(p.new_id) FROM carry_pairs p WHERE p.old_id = view_events.work_id)
                WHERE work_id IN (SELECT old_id FROM carry_pairs);
            -- 続きの位置・しおり・再生の設定は、1 つが 1 つに置き換わったときだけ（まとめた・分けたときは、ページの数え方が変わる）
            CREATE TEMP TABLE IF NOT EXISTS carry_single (old_id TEXT PRIMARY KEY, new_id TEXT NOT NULL);
            DELETE FROM carry_single;
            INSERT INTO carry_single (old_id, new_id)
                SELECT old_id, MIN(new_id) FROM carry_pairs GROUP BY old_id HAVING COUNT(*) = 1;
            -- 遊んだ時間は、引き継ぐ先が 1 つなら足し合わせる
            INSERT INTO play_time (work_id, total_ms, sessions, updated_at)
                SELECT s.new_id, SUM(t.total_ms), SUM(t.sessions), MAX(t.updated_at)
                FROM carry_single s JOIN play_time t ON t.work_id = s.old_id WHERE true GROUP BY s.new_id
                ON CONFLICT (work_id) DO UPDATE SET total_ms = total_ms + excluded.total_ms, sessions = sessions + excluded.sessions,
                    updated_at = MAX(updated_at, excluded.updated_at);
            DELETE FROM play_time WHERE work_id IN (SELECT old_id FROM carry_single);
            DELETE FROM carry_single WHERE new_id IN (SELECT new_id FROM carry_pairs GROUP BY new_id HAVING COUNT(*) > 1);
            INSERT OR IGNORE INTO work_progress (work_id, page, position_ms, updated_at)
                SELECT s.new_id, t.page, t.position_ms, t.updated_at FROM carry_single s JOIN work_progress t ON t.work_id = s.old_id;
            INSERT OR IGNORE INTO bookmarks (work_id, page, created_at)
                SELECT s.new_id, t.page, t.created_at FROM carry_single s JOIN bookmarks t ON t.work_id = s.old_id;
            DELETE FROM bookmarks WHERE work_id IN (SELECT old_id FROM carry_single); -- 引き継げなかったしおりは、元の作品に残す
            INSERT OR IGNORE INTO play_settings (work_id, variant, both_sides, updated_at)
                SELECT s.new_id, t.variant, t.both_sides, t.updated_at FROM carry_single s JOIN play_settings t ON t.work_id = s.old_id;
            DELETE FROM carry_single;
            UPDATE works SET favorite = 1
                WHERE id IN (SELECT p.new_id FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE o.favorite = 1);
            UPDATE works SET rating = (SELECT MAX(o.rating) FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE p.new_id = works.id)
                WHERE rating = 0 AND id IN (SELECT p.new_id FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE o.rating > 0);
            UPDATE works SET color_label = (SELECT o.color_label FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE p.new_id = works.id AND o.color_label IS NOT NULL LIMIT 1)
                WHERE color_label IS NULL AND id IN (SELECT p.new_id FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE o.color_label IS NOT NULL);
            UPDATE works SET created_at = MIN(created_at, (SELECT MIN(o.created_at) FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE p.new_id = works.id))
                WHERE id IN (SELECT new_id FROM carry_pairs);
            UPDATE works SET reviewed_at = (SELECT MAX(o.reviewed_at) FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE p.new_id = works.id)
                WHERE reviewed_at IS NULL AND id IN (SELECT new_id FROM carry_pairs)
                  AND NOT EXISTS (SELECT 1 FROM carry_pairs p JOIN works o ON o.id = p.old_id WHERE p.new_id = works.id AND o.reviewed_at IS NULL);
            DELETE FROM work_tags WHERE work_id IN (SELECT old_id FROM carry_pairs);
            DELETE FROM collection_items WHERE work_id IN (SELECT old_id FROM carry_pairs);
            UPDATE works SET favorite = 0, rating = 0, color_label = NULL WHERE id IN (SELECT old_id FROM carry_pairs);
            DELETE FROM carry_pairs;
            """);
        carry.Parameters.AddWithValue("$scan", scanId);
        carry.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(absorbed));
        carry.ExecuteNonQuery();
    }

    private static int MarkUnseenMissing(SqliteConnection connection, SqliteTransaction transaction, string table, string rootId,
        string scanId, string now, IReadOnlyCollection<string>? unreadablePrefixes, Func<string, bool> inScope)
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
            if (!inScope(path) || (unreadablePrefixes is not null && unreadablePrefixes.Any(prefix => IsUnder(path, prefix))))
                continue;
            pId.Value = id;
            update.ExecuteNonQuery();
            count++;
        }
        return count;
    }

    /// <summary>手で決めていない作品のタイトルを置き換える（読み取りの規則を変えたあとの読み直し。v1.14.1）。置き換えた数を返す。</summary>
    public int UpdateTitlesUnlessLocked(IReadOnlyList<(string WorkId, string Title)> titles)
    {
        if (titles.Count == 0)
            return 0;
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var update = Command(connection, transaction, $"""
            UPDATE works SET title = $title, updated_at = $now
            WHERE id = $id AND title <> $title
              AND NOT EXISTS (SELECT 1 FROM field_locks WHERE work_id = $id AND field = '{TitleField}');
            """);
        var id = update.Parameters.Add("$id", SqliteType.Text);
        var title = update.Parameters.Add("$title", SqliteType.Text);
        update.Parameters.AddWithValue("$now", Utc(DateTime.UtcNow));
        var count = 0;
        foreach (var (workId, value) in titles)
        {
            id.Value = workId;
            title.Value = value;
            count += update.ExecuteNonQuery();
        }
        transaction.Commit();
        return count;
    }
}
