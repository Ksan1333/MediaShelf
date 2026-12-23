namespace MediaShelf.Data;

/// <summary>スキーマ移行。配列の i 番目が版 i → i+1。既存の要素は変更しない（追記のみ）。</summary>
internal static class Schema
{
    public static readonly IReadOnlyList<string> Migrations =
    [
        // v1: P1-1 縦通し（ボリューム・ルート・作品・ファイル・手動値の保護・走査記録）
        """
        CREATE TABLE volumes (
            id           TEXT PRIMARY KEY,
            volume_guid  TEXT NOT NULL UNIQUE,
            serial       INTEGER NOT NULL,
            label        TEXT NOT NULL,
            last_mount   TEXT,
            last_seen_at TEXT NOT NULL
        );

        CREATE TABLE library_roots (
            id            TEXT PRIMARY KEY,
            volume_id     TEXT NOT NULL REFERENCES volumes(id),
            relative_root TEXT NOT NULL,
            root_key      TEXT NOT NULL,
            display_name  TEXT NOT NULL,
            enabled       INTEGER NOT NULL DEFAULT 1,
            created_at    TEXT NOT NULL,
            last_scan_at  TEXT,
            UNIQUE (volume_id, root_key)
        );

        CREATE TABLE works (
            id            TEXT PRIMARY KEY,
            root_id       TEXT NOT NULL REFERENCES library_roots(id),
            source_path   TEXT NOT NULL,
            path_key      TEXT NOT NULL,
            unit          TEXT NOT NULL,
            kind          TEXT NOT NULL,
            title         TEXT NOT NULL,
            age_rating    TEXT NOT NULL DEFAULT 'unrated',
            needs_review  INTEGER NOT NULL DEFAULT 0,
            detect_reason TEXT,
            availability  TEXT NOT NULL DEFAULT 'online',
            size_bytes    INTEGER NOT NULL DEFAULT 0,
            created_at    TEXT NOT NULL,
            updated_at    TEXT NOT NULL,
            last_scan_id  TEXT,
            UNIQUE (root_id, path_key)
        );
        CREATE INDEX ix_works_kind ON works(kind);

        CREATE TABLE assets (
            id            TEXT PRIMARY KEY,
            root_id       TEXT NOT NULL REFERENCES library_roots(id),
            relative_path TEXT NOT NULL,
            path_key      TEXT NOT NULL,
            size_bytes    INTEGER NOT NULL,
            modified_at   TEXT NOT NULL,
            availability  TEXT NOT NULL DEFAULT 'online',
            last_scan_id  TEXT,
            UNIQUE (root_id, path_key)
        );

        CREATE TABLE work_assets (
            work_id  TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            asset_id TEXT NOT NULL REFERENCES assets(id),
            role     TEXT NOT NULL,
            ordinal  INTEGER NOT NULL,
            PRIMARY KEY (work_id, asset_id)
        );
        CREATE INDEX ix_work_assets_asset ON work_assets(asset_id);

        -- 手動で編集した項目。再走査で上書きしない
        CREATE TABLE field_locks (
            work_id TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            field   TEXT NOT NULL,
            PRIMARY KEY (work_id, field)
        );

        CREATE TABLE scan_runs (
            id          TEXT PRIMARY KEY,
            root_id     TEXT NOT NULL REFERENCES library_roots(id),
            started_at  TEXT NOT NULL,
            finished_at TEXT,
            state       TEXT NOT NULL,
            works_found INTEGER,
            issues      INTEGER
        );

        CREATE TABLE scan_issues (
            scan_id TEXT NOT NULL REFERENCES scan_runs(id) ON DELETE CASCADE,
            path    TEXT NOT NULL,
            code    TEXT NOT NULL,
            message TEXT
        );
        """,

        // v2: サムネイルの元（走査時に決める）
        """
        ALTER TABLE works ADD COLUMN thumb_path TEXT;
        ALTER TABLE works ADD COLUMN thumb_mode TEXT NOT NULL DEFAULT 'none';
        """,

        // v3: パターン辞書（§2.4・§8）。work_facts は名前から読み取った値（pattern = 'manual' は手動）。
        // naming_patterns は組み込みパターンの有効/無効（builtin = 1）とユーザー定義の正規表現
        """
        CREATE TABLE work_facts (
            work_id TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            field   TEXT NOT NULL,
            value   TEXT NOT NULL,
            pattern TEXT NOT NULL,
            PRIMARY KEY (work_id, field, value)
        );
        CREATE INDEX ix_work_facts_value ON work_facts(field, value);

        CREATE TABLE naming_patterns (
            id         TEXT PRIMARY KEY,
            name       TEXT NOT NULL,
            regex      TEXT,
            field_map  TEXT,
            enabled    INTEGER NOT NULL DEFAULT 1,
            builtin    INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL
        );
        """,

        // v4: フォルダー設定（§5.1）。NULL の項目は親フォルダーから受け継ぐ。relative_path = '' はルート自身。
        // 作品に直接付けた年齢区分は works.age_rating ＋ field_locks('age_rating') で表す
        """
        CREATE TABLE folder_settings (
            root_id       TEXT NOT NULL REFERENCES library_roots(id),
            relative_path TEXT NOT NULL,
            path_key      TEXT NOT NULL,
            handling      TEXT,
            age_rating    TEXT,
            updated_at    TEXT NOT NULL,
            PRIMARY KEY (root_id, path_key)
        );
        """,

        // v5: タグとお気に入り（§5.3）。tags.name_key は表記の揺れをそろえたキー（TagNames.Key）
        """
        CREATE TABLE tags (
            id         TEXT PRIMARY KEY,
            name       TEXT NOT NULL,
            name_key   TEXT NOT NULL UNIQUE,
            created_at TEXT NOT NULL
        );

        CREATE TABLE work_tags (
            work_id  TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            tag_id   TEXT NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
            added_at TEXT NOT NULL,
            PRIMARY KEY (work_id, tag_id)
        );
        CREATE INDEX ix_work_tags_tag ON work_tags(tag_id);

        ALTER TABLE works ADD COLUMN favorite INTEGER NOT NULL DEFAULT 0;
        """,

        // v6: タグの別名（§5.3「別名の統合」）。統合したタグの名前を、統合先のタグの別名として残す。
        // alias_key は TagNames.Key。タグの name_key とは重ならないようにアプリ側で保つ
        """
        CREATE TABLE tag_aliases (
            alias_key  TEXT PRIMARY KEY,
            alias      TEXT NOT NULL,
            tag_id     TEXT NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
            created_at TEXT NOT NULL
        );
        CREATE INDEX ix_tag_aliases_tag ON tag_aliases(tag_id);
        """,

        // v7: 作品のファイルの最新の更新日時（並べ替えの「更新日」）。一覧のたびに集計すると 20 万件で遅いので、走査時に保存する
        """
        ALTER TABLE works ADD COLUMN modified_at TEXT;
        UPDATE works SET modified_at =
            (SELECT MAX(a.modified_at) FROM work_assets wa JOIN assets a ON a.id = wa.asset_id WHERE wa.work_id = works.id);
        """,

        // v8: 続きから（§5.4〜5.6）。ページは 0 始まり、再生位置は ms。updated_at は最後に開いた日時（最終利用日）
        """
        CREATE TABLE work_progress (
            work_id     TEXT PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
            page        INTEGER,
            position_ms INTEGER,
            updated_at  TEXT NOT NULL
        );
        """,

        // v9: ゲームの起動の設定（§5.8）。exe_path・working_dir は作品フォルダーからの相対パス、arguments は JSON の文字列の配列。
        // 最後に起動した日時は work_progress.updated_at に残す
        """
        CREATE TABLE game_settings (
            work_id     TEXT PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
            exe_path    TEXT NOT NULL,
            arguments   TEXT NOT NULL DEFAULT '[]',
            working_dir TEXT,
            updated_at  TEXT NOT NULL
        );
        """,

        // v10: 受信箱の「残す」（§5.10）。確認した日時。null なら未確認（受信箱のフォルダーにあれば受信箱に出す）。ファイルは動かさない
        """
        ALTER TABLE works ADD COLUMN reviewed_at TEXT;
        """,

        // v11: 移動先プリセット（§5.10 の 1〜9）と移動の計画（P3-2）。key は 1〜9（重ならないようにアプリ側で保つ）。
        // works.planned_preset は計画に積んだ移動先。実際の移動は P4（ジャーナル）で行い、ここではファイルを動かさない
        """
        CREATE TABLE move_presets (
            id            TEXT PRIMARY KEY,
            key           INTEGER NOT NULL,
            name          TEXT NOT NULL,
            root_id       TEXT NOT NULL REFERENCES library_roots(id),
            relative_path TEXT NOT NULL,
            subfolder     TEXT NOT NULL DEFAULT 'none',
            created_at    TEXT NOT NULL
        );

        ALTER TABLE works ADD COLUMN planned_preset TEXT;
        ALTER TABLE works ADD COLUMN planned_at TEXT;
        """,

        // v12: 「ライブラリから解除」（§5.13。P3-3）。ファイルは残し、再走査でも取り込まない。設定の画面から戻せる
        """
        CREATE TABLE excluded_works (
            root_id     TEXT NOT NULL REFERENCES library_roots(id),
            path_key    TEXT NOT NULL,
            source_path TEXT NOT NULL,
            title       TEXT NOT NULL,
            excluded_at TEXT NOT NULL,
            PRIMARY KEY (root_id, path_key)
        );
        """,

        // v13: D: 連動（§5.12。P4-2）。backup_pairs はルートごとのバックアップ先（ボリューム＋相対パス。ドライブ文字は持たない）。
        // backup_queue はバックアップ先へ反映する操作（move: バックアップ先で移す / copy: 保管先からコピーする）。未接続なら pending のまま残し、接続されたら行う。
        // pending_backup_deletions は保管先で削除したもののバックアップ先のコピー（期限が来たらバックアップ先のごみ箱へ）
        """
        CREATE TABLE backup_pairs (
            root_id       TEXT PRIMARY KEY REFERENCES library_roots(id),
            volume_id     TEXT NOT NULL REFERENCES volumes(id),
            relative_path TEXT NOT NULL,
            created_at    TEXT NOT NULL
        );

        CREATE TABLE backup_queue (
            id         TEXT PRIMARY KEY,
            seq        INTEGER NOT NULL,
            op         TEXT NOT NULL,
            from_root  TEXT NOT NULL,
            from_path  TEXT NOT NULL,
            to_root    TEXT NOT NULL,
            to_path    TEXT NOT NULL,
            state      TEXT NOT NULL DEFAULT 'pending',
            error      TEXT,
            created_at TEXT NOT NULL
        );

        CREATE TABLE pending_backup_deletions (
            id            TEXT PRIMARY KEY,
            root_id       TEXT NOT NULL,
            relative_path TEXT NOT NULL,
            deleted_at    TEXT NOT NULL,
            due_at        TEXT NOT NULL,
            state         TEXT NOT NULL DEFAULT 'pending',
            error         TEXT,
            finished_at   TEXT
        );
        """,

        // v14: 音楽フォルダー（中の音声は 1 曲ずつの作品）と、名前の履歴（古い名前をアプリ内に残す。v0.25.0。ユーザー決定 2026-10-29）
        """
        ALTER TABLE folder_settings ADD COLUMN is_music INTEGER;

        CREATE TABLE name_history (
            id         INTEGER PRIMARY KEY AUTOINCREMENT,
            work_id    TEXT NOT NULL,
            old_name   TEXT NOT NULL,
            new_name   TEXT NOT NULL,
            renamed_at TEXT NOT NULL
        );

        CREATE INDEX ix_name_history_work ON name_history (work_id, id);
        """,

        // v15: 外国語の名前の訳（ローカル AI の結果を覚える。v0.26.0）。source は AI に渡した文字（辞書を当てたあと）
        """
        CREATE TABLE translations (
            source     TEXT PRIMARY KEY,
            translated TEXT NOT NULL,
            engine     TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        """,

        // v16: 再生の作品ごとの設定（v0.28.0）。variant は既定で流す別版の一番上のフォルダー（SEあり / SEなし など。null なら最初のフォルダー）
        """
        CREATE TABLE play_settings (
            work_id    TEXT PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
            variant    TEXT,
            updated_at TEXT NOT NULL
        );
        """,

        // v17: マンガのしおり（v0.31.0）。page は 0 から数えたページ
        """
        CREATE TABLE bookmarks (
            work_id    TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            page       INTEGER NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (work_id, page)
        );
        """,

        // v18: ゲームを遊んだ時間（v0.37.0）。起動したプロセスが動いていた時間を足していく。sessions は数えた回数
        """
        CREATE TABLE play_time (
            work_id    TEXT PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
            total_ms   INTEGER NOT NULL,
            sessions   INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        );
        """,

        // v19: 走査のときの自動タグ（v0.40.0）。作品ごとに、一度自動で付けたタグの名前のキー（TagNames.Key）を覚える。
        // 覚えた名前はあとで手で外しても付け直さない
        """
        CREATE TABLE auto_tags (
            work_id    TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            tag_key    TEXT NOT NULL,
            created_at TEXT NOT NULL,
            PRIMARY KEY (work_id, tag_key)
        );
        """,

        // v20: タグで整理する規則（v0.41.0）。タグは名前のキー（TagNames.Key）で持つ（作品が 0 件になってタグが消えても規則は残す）。
        // タグの名前の変更・統合ではアプリがキーを付け替える。プリセットを外すと規則も消える
        """
        CREATE TABLE tag_move_rules (
            id         TEXT PRIMARY KEY,
            tag_key    TEXT NOT NULL UNIQUE,
            tag_name   TEXT NOT NULL,
            preset_id  TEXT NOT NULL REFERENCES move_presets(id) ON DELETE CASCADE,
            created_at TEXT NOT NULL
        );
        """,

        // v21: フォルダーの形式（v0.44.0）。folder_settings.format_id は用意した形式（fan 等）か folder_formats.id か none（受け継がない）。
        // 自分で作った形式は名前の型を改行で区切って持つ
        """
        ALTER TABLE folder_settings ADD COLUMN format_id TEXT;
        CREATE TABLE folder_formats (
            id         TEXT PRIMARY KEY,
            name       TEXT NOT NULL,
            templates  TEXT NOT NULL,
            created_at TEXT NOT NULL
        );
        """,

        // v22: メディアの定義（v0.54.0。docs/design/media-definitions.md §6）。写真（photo）は画像（image）にまとめる（D3）。
        // 基本メディア 5 つ（D5。アニメは無い D1、マンガはドキュメント D2）を入れ、対象フォルダーに今のルートをすべて入れる（§6.4）。
        // hidden の初期は v0.48.0 の既定（ゲーム・画像は隠す）。設定の LibraryItems があればアプリが読み替える
        """
        UPDATE works SET kind = 'image' WHERE kind = 'photo';
        CREATE TABLE media_definitions (
            id              TEXT PRIMARY KEY,
            name            TEXT NOT NULL UNIQUE,
            icon            TEXT NOT NULL,
            open_as         TEXT NOT NULL,
            builtin_key     TEXT UNIQUE,
            sort_order      INTEGER NOT NULL,
            extensions_json TEXT NOT NULL DEFAULT '[]',
            grouping_json   TEXT,
            read_ai_prompt  INTEGER NOT NULL DEFAULT 0,
            hidden          INTEGER NOT NULL DEFAULT 0
        );
        CREATE TABLE media_folders (
            media_id      TEXT NOT NULL REFERENCES media_definitions(id) ON DELETE CASCADE,
            root_id       TEXT NOT NULL REFERENCES library_roots(id),
            relative_path TEXT NOT NULL DEFAULT '',
            PRIMARY KEY (media_id, root_id, relative_path)
        );
        INSERT INTO media_definitions (id, name, icon, open_as, builtin_key, sort_order, extensions_json, hidden) VALUES
            ('video', '動画', 'film', 'video', 'video', 0, '["mp4","mkv","webm","avi","mov","wmv","mpg","mpeg","ts","m2ts","flv","m4v"]', 0),
            ('document', 'ドキュメント', 'book', 'manga', 'document', 1, '["zip","cbz","pdf"]', 0),
            ('audio', '音声', 'music', 'audio', 'audio', 2, '["mp3","wav","flac","m4a","ogg","opus","aac","wma","zip"]', 0),
            ('game', 'ゲーム', 'gamepad', 'game', 'game', 3, '["exe","swf","zip"]', 1),
            ('image', '画像', 'picture', 'image', 'image', 4, '["jpg","jpeg","png","gif","webp","bmp","heic","heif","avif","tif","tiff"]', 1);
        INSERT INTO media_folders (media_id, root_id, relative_path)
            SELECT m.id, r.id, '' FROM media_definitions m CROSS JOIN library_roots r;
        """,

        // v23: メディアの定義の段階 2（v0.55.0）。
        // - 基本メディアの並びを 画像・動画・ドキュメント・音声・ゲーム にする（2026-11-04 ユーザー指定）。
        // - フォルダーのまとめ方（D16。FolderGrouping.ToText）。
        // - 作品の拡張子（WorkExtension と同じ規則で埋める。ファイルの作品はファイル名、フォルダー・束は種類に合う中のファイルでいちばん多いもの）
        """
        UPDATE media_definitions SET sort_order = CASE builtin_key
            WHEN 'image' THEN 0 WHEN 'video' THEN 1 WHEN 'document' THEN 2 WHEN 'audio' THEN 3 WHEN 'game' THEN 4 ELSE sort_order END
            WHERE builtin_key IS NOT NULL;
        ALTER TABLE folder_settings ADD COLUMN grouping TEXT;
        ALTER TABLE works ADD COLUMN main_ext TEXT;
        UPDATE works SET main_ext = lower(substr(source_path, length(rtrim(source_path, replace(source_path, '.', ''))) + 1))
            WHERE unit = 'file' AND instr(source_path, '.') > 0;
        UPDATE works SET main_ext = (
            SELECT lower(substr(a.relative_path, length(rtrim(a.relative_path, replace(a.relative_path, '.', ''))) + 1)) AS e
            FROM work_assets wa JOIN assets a ON a.id = wa.asset_id
            WHERE wa.work_id = works.id AND instr(a.relative_path, '.') > 0 AND wa.role IN (
                SELECT value FROM json_each(CASE works.kind
                    WHEN 'game' THEN '["executable"]' WHEN 'audio' THEN '["audiotrack"]' WHEN 'video' THEN '["video"]'
                    WHEN 'manga' THEN '["bookarchive","bookpdf","image","cover"]' WHEN 'image' THEN '["image","cover"]'
                    ELSE '["video","audiotrack","bookarchive","bookpdf","image","cover","executable"]' END))
            GROUP BY e ORDER BY COUNT(*) DESC, e LIMIT 1)
            WHERE unit <> 'file';
        UPDATE works SET main_ext = (
            SELECT lower(substr(a.relative_path, length(rtrim(a.relative_path, replace(a.relative_path, '.', ''))) + 1)) AS e
            FROM work_assets wa JOIN assets a ON a.id = wa.asset_id
            WHERE wa.work_id = works.id AND instr(a.relative_path, '.') > 0
              AND wa.role IN ('video', 'audiotrack', 'bookarchive', 'bookpdf', 'image', 'cover', 'executable')
            GROUP BY e ORDER BY COUNT(*) DESC, e LIMIT 1)
            WHERE unit <> 'file' AND main_ext IS NULL;
        """,

        // v24: バックアップのバックアップ先を、登録ごとではなく対象フォルダーごとに持つ（v0.63.0。2026-11-04 ユーザー決定: メディアの対象フォルダーごと）。
        // source_path は登録の中の場所（'' は登録の全体。前の組はすべて全体）。パスは、いちばん長く当てはまる source_path のバックアップ先に写す。
        """
        CREATE TABLE backup_pairs_v24 (
            root_id       TEXT NOT NULL REFERENCES library_roots(id),
            source_path   TEXT NOT NULL DEFAULT '',
            source_key    TEXT NOT NULL DEFAULT '',
            volume_id     TEXT NOT NULL REFERENCES volumes(id),
            relative_path TEXT NOT NULL,
            created_at    TEXT NOT NULL,
            PRIMARY KEY (root_id, source_key)
        );
        INSERT INTO backup_pairs_v24 (root_id, volume_id, relative_path, created_at)
            SELECT root_id, volume_id, relative_path, created_at FROM backup_pairs;
        DROP TABLE backup_pairs;
        ALTER TABLE backup_pairs_v24 RENAME TO backup_pairs;
        """,

        // v25: AI のタグから「AI:」をなくし、AI が付けたことと信頼率（score。0〜1）を別に持つ（v0.68.0。2026-11-05 ユーザー決定
        // 「名前から消す」「信頼率が60%以下のものは出さない」）。tag_key は TagNames.Key（「AI:」なし）。
        // added は AI が作品にタグを足したか（同じ名前のタグを前から付けていたら 0。「AI のタグを外す」で外さない）。
        // 前の版の「AI:」のタグは名前から「AI:」を外し、同じ名前（か別名）のタグがあればそちらへまとめる。信頼率は分からないので NULL
        """
        CREATE TABLE ai_tags (
            work_id    TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            tag_key    TEXT NOT NULL,
            score      REAL,
            added      INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL,
            PRIMARY KEY (work_id, tag_key)
        );
        CREATE TEMP TABLE ai_merge AS
            SELECT t.id AS ai_id, substr(t.name_key, 4) AS plain_key,
                   COALESCE((SELECT p.id FROM tags p WHERE p.name_key = substr(t.name_key, 4)),
                            (SELECT a.tag_id FROM tag_aliases a WHERE a.alias_key = substr(t.name_key, 4))) AS target_id
            FROM tags t WHERE substr(t.name_key, 1, 3) = 'ai:';
        INSERT OR IGNORE INTO ai_tags (work_id, tag_key, score, added, created_at)
            SELECT a.work_id, COALESCE((SELECT p.name_key FROM ai_merge m JOIN tags p ON p.id = m.target_id WHERE m.plain_key = substr(a.tag_key, 4)),
                                       substr(a.tag_key, 4)), NULL, 1, a.created_at
            FROM auto_tags a WHERE substr(a.tag_key, 1, 3) = 'ai:';
        DELETE FROM auto_tags WHERE substr(tag_key, 1, 3) = 'ai:';
        UPDATE ai_tags SET added = 0 WHERE EXISTS (
            SELECT 1 FROM work_tags wt JOIN tags p ON p.id = wt.tag_id
            WHERE wt.work_id = ai_tags.work_id AND p.name_key = ai_tags.tag_key AND substr(p.name_key, 1, 3) <> 'ai:');
        INSERT OR IGNORE INTO work_tags (work_id, tag_id, added_at)
            SELECT wt.work_id, m.target_id, wt.added_at FROM work_tags wt JOIN ai_merge m ON m.ai_id = wt.tag_id WHERE m.target_id IS NOT NULL;
        UPDATE tag_aliases SET tag_id = (SELECT m.target_id FROM ai_merge m WHERE m.ai_id = tag_aliases.tag_id)
            WHERE tag_id IN (SELECT ai_id FROM ai_merge WHERE target_id IS NOT NULL);
        DELETE FROM work_tags WHERE tag_id IN (SELECT ai_id FROM ai_merge WHERE target_id IS NOT NULL);
        DELETE FROM tags WHERE id IN (SELECT ai_id FROM ai_merge WHERE target_id IS NOT NULL);
        UPDATE tags SET name = substr(name, 4), name_key = substr(name_key, 4) WHERE substr(name_key, 1, 3) = 'ai:';
        UPDATE OR IGNORE tag_move_rules SET tag_key = substr(tag_key, 4), tag_name = substr(tag_name, 4) WHERE substr(tag_key, 1, 3) = 'ai:';
        DELETE FROM tag_move_rules WHERE substr(tag_key, 1, 3) = 'ai:';
        DROP TABLE ai_merge;
        """,

        // v26: 移動先プリセット・移動の計画・タグの規則をなくす（v0.79.0 で使わなくなり、v0.81.0 で消す。2026-11-06 ユーザー「消したいです」）。
        // 計画に積んだままの作品は列ごと消えるので受信箱に戻る（ファイルは動かさない）
        """
        DROP TABLE IF EXISTS tag_move_rules;
        DROP TABLE IF EXISTS move_presets;
        ALTER TABLE works DROP COLUMN planned_preset;
        ALTER TABLE works DROP COLUMN planned_at;
        """,

        // v27: 完全バックアップの組（v1.2.0。2026-11-06 ユーザー希望「指定したフォルダを指定したフォルダへ完全バックアップ」）。
        // バックアップ元・バックアップ先ともボリューム＋相対パス（ドライブ文字は持たない）。ライブラリの登録とは別（ルートを外しても残る）
        """
        CREATE TABLE mirror_pairs (
            id               TEXT PRIMARY KEY,
            source_volume_id TEXT NOT NULL REFERENCES volumes(id),
            source_path      TEXT NOT NULL,
            target_volume_id TEXT NOT NULL REFERENCES volumes(id),
            target_path      TEXT NOT NULL,
            created_at       TEXT NOT NULL
        );
        """,

        // v28: バックアップを最後に実行した日時と結果（2026-11-09 ユーザー希望「バックアップをいつ実行したかわかるようにしてほしい」）。
        // last_run_state は done / partial（一部できなかった）/ cancelled（中止）。これより前の実行は分からないので NULL のまま
        """
        ALTER TABLE backup_pairs ADD COLUMN last_run_at TEXT;
        ALTER TABLE backup_pairs ADD COLUMN last_run_state TEXT;
        ALTER TABLE mirror_pairs ADD COLUMN last_run_at TEXT;
        ALTER TABLE mirror_pairs ADD COLUMN last_run_state TEXT;
        """,

        // v29（2026-11-10 ユーザー決定「自動バックアップ機能は削除しましょう」「壊れたファイルに気づかないは直してください」）:
        // 自動バックアップの組・待っている反映・削除予定をなくす（バックアップ先のファイルには触れない）。
        // last_run_detail は一部できなかったときの内訳。verify_cursor は中身の照合の途中の印（'' は始めたばかり。NULL は途中でない）
        """
        DROP TABLE IF EXISTS pending_backup_deletions;
        DROP TABLE IF EXISTS backup_queue;
        DROP TABLE IF EXISTS backup_pairs;
        ALTER TABLE mirror_pairs ADD COLUMN last_run_detail TEXT;
        ALTER TABLE mirror_pairs ADD COLUMN verify_cursor TEXT;
        ALTER TABLE mirror_pairs ADD COLUMN last_verify_at TEXT;
        ALTER TABLE mirror_pairs ADD COLUMN last_verify_state TEXT;
        ALTER TABLE mirror_pairs ADD COLUMN last_verify_detail TEXT;
        CREATE TABLE mirror_verify_problems (
            pair_id  TEXT NOT NULL REFERENCES mirror_pairs(id) ON DELETE CASCADE,
            path     TEXT NOT NULL,
            kind     TEXT NOT NULL,
            detail   TEXT,
            found_at TEXT NOT NULL,
            PRIMARY KEY (pair_id, path)
        );
        """,

        // v30（2026-11-10 ユーザー希望「MediaShelf に重複ファイルがないか探して一覧に出す機能が欲しい」）: 重複を探すときに読んだ結果。
        // 大きさと更新日時（assets と同じ文字列）が同じ間は読み直さない。quick_hash は大きさ＋先頭と末尾、full_hash は全体の SHA-256。
        // ファイルの行（assets）を消しても残ってよいよう外部キーは付けず、探すたびに要らない行を消す
        """
        CREATE TABLE content_hashes (
            asset_id    TEXT PRIMARY KEY,
            size_bytes  INTEGER NOT NULL,
            modified_at TEXT NOT NULL,
            quick_hash  TEXT,
            full_hash   TEXT
        );
        """,

        // v31（2026-11-10 ユーザー希望「任意のフォルダだけを選んで探すようにしてほしい」）: ライブラリの外のファイルも探すので、
        // 読んだ結果をファイルの行（assets）ではなくパス（大文字）で覚える。v30 の結果は捨てる（次に探すときに読み直す）
        """
        DROP TABLE IF EXISTS content_hashes;
        CREATE TABLE content_hashes (
            path_key    TEXT PRIMARY KEY,
            size_bytes  INTEGER NOT NULL,
            modified_at TEXT NOT NULL,
            quick_hash  TEXT,
            full_hash   TEXT
        );
        """,

        // v32（2026-11-11 ユーザー希望「メディアとしてファンサイトというジャンルを考えてほしい」）: 基本メディア「ファンサイト」。
        // 対象フォルダーは空（自分で選ぶ。選んだフォルダーには投稿ごとの形式を付ける）。同じ名前の自分のメディアがあれば「ファンサイト（基本）」にする
        """
        INSERT OR IGNORE INTO media_definitions (id, name, icon, open_as, builtin_key, sort_order, extensions_json, hidden)
            SELECT 'fan', 'ファンサイト', 'palette', 'image', 'fan', COALESCE(MAX(sort_order), 0) + 1,
                '["jpg","jpeg","png","gif","webp","bmp","avif","mp4","mkv","webm","mov","m4v","mp3","wav","m4a","zip","pdf"]', 0
            FROM media_definitions;
        INSERT OR IGNORE INTO media_definitions (id, name, icon, open_as, builtin_key, sort_order, extensions_json, hidden)
            SELECT 'fan', 'ファンサイト（基本）', 'palette', 'image', 'fan', COALESCE(MAX(sort_order), 0) + 1,
                '["jpg","jpeg","png","gif","webp","bmp","avif","mp4","mkv","webm","mov","m4v","mp3","wav","m4a","zip","pdf"]', 0
            FROM media_definitions;
        """,

        // v33（2026-11-14 ユーザー希望「メディアフォルダから除去フォルダを設定できるようにしたい。それを走査対象から外したい」）:
        // メディアの除外するフォルダー（対象フォルダーの中）。excluded = 1 の行は対象ではなく除外。ルートを外す・まとめ直すときは対象フォルダーと一緒に動く
        """
        ALTER TABLE media_folders ADD COLUMN excluded INTEGER NOT NULL DEFAULT 0;
        """,

        // v34（2026-11-20 完全バックアップの改善の段階④）: 前回の完全バックアップで、バックアップ先と同じだったバックアップ元のファイル
        // （相対パス・大きさ・更新日時・NTFS のファイル ID）。次に比べるとき、同じファイル ID が別の場所にあれば、名前を変えた・移したものとして
        // バックアップ先の中で移す（規則 2）。files_serial は記録したときのバックアップ元のボリュームのシリアル番号（変わっていたら記録を使わない）
        """
        ALTER TABLE mirror_pairs ADD COLUMN files_serial INTEGER;
        CREATE TABLE mirror_files (
            pair_id     TEXT NOT NULL REFERENCES mirror_pairs(id) ON DELETE CASCADE,
            rel_path    TEXT NOT NULL,
            size        INTEGER NOT NULL,
            mtime_ticks INTEGER NOT NULL,
            file_id     INTEGER NOT NULL,
            PRIMARY KEY (pair_id, rel_path)
        ) WITHOUT ROWID;
        """,

        // v35（2026-11-20 完全バックアップの改善の段階⑤）: 完全バックアップの組ごとの除外の型（1 行に 1 つ。当たるものは両側とも比べない・写さない・消さない）
        """
        ALTER TABLE mirror_pairs ADD COLUMN excludes TEXT NOT NULL DEFAULT '';
        """,

        // v36（2026-11-21 ユーザー希望「AI分析でSFWかR-15かR-18か自動でタグ付けして保存するようにしてほしい」）: AI が画像から決めた年齢区分
        // （general・r15・r18。まだ AI で読んでいなければ NULL）。手で決めた区分（age_rating ＋ field_locks）には負け、フォルダーの既定には勝つ
        """
        ALTER TABLE works ADD COLUMN ai_age_rating TEXT;
        """,

        // v37（2026-11-22 ユーザー希望「登録してないフォルダもAI分析できるようにしてくれ」）: ライブラリに入っていないファイルを AI で読んだ結果
        // （タグと信頼率・年齢区分）。作品がないのでファイルの場所で覚える: ボリューム GUID ＋ マウント先からの相対パス（ボリュームの分からない場所は
        // volume_guid が '' でフルパス）。parent_key はフォルダーの部分（フォルダー画面で開いたフォルダーの結果を引く）。読んだときの大きさと更新日時
        // （mtime_ticks は UTC の Ticks）が今のファイルと違えば使わない。あとで走査してライブラリに入ったら作品へ移して消す
        """
        CREATE TABLE file_ai_results (
            volume_guid TEXT NOT NULL,
            path_key    TEXT NOT NULL,
            path        TEXT NOT NULL,
            parent_key  TEXT NOT NULL,
            size_bytes  INTEGER NOT NULL,
            mtime_ticks INTEGER NOT NULL,
            age_rating  TEXT NOT NULL,
            tags_json   TEXT NOT NULL,
            analyzed_at TEXT NOT NULL,
            PRIMARY KEY (volume_guid, path_key)
        ) WITHOUT ROWID;
        CREATE INDEX ix_file_ai_results_parent ON file_ai_results (volume_guid, parent_key);
        """,

        // v38（2026-11-22 ユーザー希望「★評価・色ラベル」）: 作品の★評価（0 は付けていない、1〜5）と色ラベル（red・orange・yellow・green・blue・purple・gray。付けていなければ NULL）
        """
        ALTER TABLE works ADD COLUMN rating INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE works ADD COLUMN color_label TEXT;
        """,

        // v39（2026-11-24 ユーザー希望「MediaShelf の重複だが、Pocket 版のベクトル分析で一致度 90% 以上のも候補に出してほしい」）: 重複を探すときに作った
        // 画像のベクトル（MediaShelf Pocket と同じ MobileNetV3 の 1024 個の float を長さ 1 にそろえ、半精度で詰めたもの）と画像の幅・高さ。content_hashes と同じく
        // パス（大文字）で覚え、大きさと更新日時が同じ間は作り直さない。model は作ったモデル（変えたら作り直す）
        """
        CREATE TABLE image_vectors (
            path_key    TEXT PRIMARY KEY,
            size_bytes  INTEGER NOT NULL,
            modified_at TEXT NOT NULL,
            model       TEXT NOT NULL,
            width       INTEGER NOT NULL,
            height      INTEGER NOT NULL,
            vector      BLOB NOT NULL
        ) WITHOUT ROWID;
        """,

        // v40（2026-12-01 ユーザー希望「同じ種類だけど巻が違うものが別のrarとしてばらばらになっているが、走査するたびに1つのファイルにまとめることは可能か？」。ADR 0015）:
        // フォルダーの「巻を 1 つの zip にまとめる」（1 のフォルダーは、走査のたびにすぐ下の同じシリーズの書庫をまとめる。受け継がない）
        """
        ALTER TABLE folder_settings ADD COLUMN merge_volumes INTEGER;
        """,

        // v41（2026-12-01 ユーザー希望「メディアがドキュメントの場合に、設定で巻をまとめるか否か選べると👍」。ADR 0015）: メディアの「巻を 1 つの zip にまとめる」
        // （1 なら、開き方が本のメディアの対象フォルダーとその中のすべてのフォルダーでまとめる）
        """
        ALTER TABLE media_definitions ADD COLUMN merge_volumes INTEGER NOT NULL DEFAULT 0;
        """,

        // v42（2026-12-19。機能を足すフェーズの表をまとめて作る。docs/design/features）:
        // 裏の作業の列（閉じても続きから）・コレクションとその中身・見た記録。
        // collection_items は作品（work_id）か、ライブラリの外のファイル（volume_guid ＋ マウント先からのパス。file_ai_results と同じ）のどちらか
        """
        CREATE TABLE background_jobs (
            id         TEXT PRIMARY KEY,
            kind       TEXT NOT NULL,
            name       TEXT NOT NULL,
            priority   INTEGER NOT NULL,
            state      TEXT NOT NULL,
            mark       TEXT,
            reason     TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE TABLE collections (
            id          TEXT PRIMARY KEY,
            name        TEXT NOT NULL,
            description TEXT NOT NULL DEFAULT '',
            cover       TEXT,
            date_from   TEXT,
            date_to     TEXT,
            rule_json   TEXT,
            position    INTEGER NOT NULL DEFAULT 0,
            lock_salt   BLOB,
            lock_hash   BLOB,
            lock_rounds INTEGER,
            created_at  TEXT NOT NULL,
            used_at     TEXT NOT NULL
        );
        CREATE TABLE collection_items (
            id            TEXT PRIMARY KEY,
            collection_id TEXT NOT NULL REFERENCES collections(id) ON DELETE CASCADE,
            work_id       TEXT REFERENCES works(id) ON DELETE CASCADE,
            volume_guid   TEXT,
            path_key      TEXT,
            path          TEXT,
            position      INTEGER NOT NULL,
            note          TEXT NOT NULL DEFAULT '',
            added_at      TEXT NOT NULL,
            CHECK ((work_id IS NULL) <> (path_key IS NULL)),
            UNIQUE (collection_id, work_id),
            UNIQUE (collection_id, volume_guid, path_key)
        );
        CREATE INDEX ix_collection_items_work ON collection_items (work_id);
        CREATE TABLE view_events (
            id         INTEGER PRIMARY KEY,
            work_id    TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            started_at TEXT NOT NULL,
            seconds    INTEGER NOT NULL,
            kind       TEXT NOT NULL,
            pages      INTEGER NOT NULL DEFAULT 0,
            finished   INTEGER NOT NULL DEFAULT 0,
            phone      INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX ix_view_events_started ON view_events (started_at);
        CREATE INDEX ix_view_events_work ON view_events (work_id);
        """,

        // v43（2026-12-20。docs/design/features/integrity.md・recommend.md）: 壊れたファイルの見張り（content_hashes の full_hash を、最後に正しかった指紋として使う。
        // state は ok・broken・unreadable で、null は見張りではまだ読んでいない。path は大文字にする前の場所、copy_path は戻せるコピー）と、
        // おすすめで出さないもの・その日に選んだ並び
        """
        ALTER TABLE content_hashes ADD COLUMN path TEXT;
        ALTER TABLE content_hashes ADD COLUMN state TEXT;
        ALTER TABLE content_hashes ADD COLUMN checked_at TEXT;
        ALTER TABLE content_hashes ADD COLUMN ok_at TEXT;
        ALTER TABLE content_hashes ADD COLUMN detail TEXT;
        ALTER TABLE content_hashes ADD COLUMN copy_path TEXT;
        CREATE TABLE recommend_hidden (
            work_id   TEXT PRIMARY KEY REFERENCES works(id) ON DELETE CASCADE,
            hidden_at TEXT NOT NULL
        );
        CREATE TABLE recommend_day (
            day      TEXT NOT NULL,
            shelf    TEXT NOT NULL,
            position INTEGER NOT NULL,
            work_id  TEXT NOT NULL REFERENCES works(id) ON DELETE CASCADE,
            PRIMARY KEY (day, shelf, position)
        );
        """,

        // v44（2026-12-20。docs/design/features/backup-321.md・shrink.md）: 完全バックアップの先の置き場所（家なら空）と、容量を減らす変換の記録
        // （場所は、どれもボリュームの中の相対パス。state は kept〔元を残している〕・restored〔元に戻した〕・deleted〔元を完全に消した〕・refused〔変換できない。detail に理由〕）
        """
        ALTER TABLE mirror_pairs ADD COLUMN place TEXT NOT NULL DEFAULT '';
        CREATE TABLE shrink_jobs (
            id           TEXT PRIMARY KEY,
            work_id      TEXT REFERENCES works(id) ON DELETE SET NULL,
            volume_guid  TEXT NOT NULL,
            source_path  TEXT NOT NULL,
            kept_path    TEXT NOT NULL,
            made_path    TEXT NOT NULL,
            kind         TEXT NOT NULL,
            size_before  INTEGER NOT NULL,
            size_after   INTEGER NOT NULL,
            made_at      TEXT NOT NULL,
            state        TEXT NOT NULL,
            detail       TEXT
        );
        CREATE INDEX ix_shrink_jobs_state ON shrink_jobs (state, made_at);
        """,

        // v45（2026-12-23）: 片側だけの音を、両方から出す作品
        "ALTER TABLE play_settings ADD COLUMN both_sides INTEGER NOT NULL DEFAULT 0;",

        // v46（2026-12-23）: 売り場（DLsite）の年齢の区分
        "ALTER TABLE works ADD COLUMN site_age_rating TEXT;",
    ];

}
