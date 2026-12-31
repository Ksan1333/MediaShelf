using System.Globalization;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting;

public sealed class BatchAlreadyConfirmedException() : InvalidOperationException("このページはすでに確定済みです。");

/// <summary>ローカルの SQLite データベース（設計書§4）。</summary>
public sealed partial class Store
{
    readonly string connectionString;
    readonly TimeProvider clock;

    /// <summary>
    /// 入れるメディアのフォルダーを答えるもの（提供元・メディアの ID〔null なら任せる〕→ フォルダーのフルパス。決められなければ null）。
    /// MediaShelf がライブラリのメディアから答える（2026-12-17）。どのスレッドからも呼ぶ。
    /// </summary>
    public Func<string, string?, string?>? MediaFolder { get; set; }

    public Store(string path, TimeProvider? clock = null)
    {
        connectionString = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate }.ToString();
        this.clock = clock ?? TimeProvider.System;
        using var c = Open();
        Exec(c, "PRAGMA journal_mode=WAL;");
        Exec(c, Schema);
        Exec(c, ComikeSchema);
        Exec(c, EventSchema);
        Exec(c, ShootSchema);
        Exec(c, CreatorNameSchema);
        Exec(c, PageInfoSchema);
        Exec(c, BoothSchema);
        Exec(c, PostSchema);
        Exec(c, VerdictSchema);
        // 後から追加した列（既存のデータベースにも足す）
        EnsureColumn(c, "download_queue", "folder", "TEXT");
        EnsureColumn(c, "download_queue", "error", "TEXT"); // 2026-11-14: エラーで止まった作品も再起動後に残す
        EnsureColumn(c, "download_queue", "failed_at", "TEXT");
        EnsureColumn(c, "download_queue", "options", "INTEGER NOT NULL DEFAULT 0"); // 2026-11-15: 再ダウンロード・音声だけ
        EnsureColumn(c, "creator", "adult", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(c, "creator", "avatar_checked_at", "TEXT");
        EnsureColumn(c, "creator", "links_checked_at", "TEXT");
        EnsureColumn(c, "creator", "viewed_at", "TEXT"); // 2026-12-19: 作者のページを見た日時（久しぶりの人を選ぶ）
        EnsureColumn(c, "creator", "aliases", "TEXT"); // 2026-12-23: 別名義（1 行に 1 つ）
        if (EnsureColumn(c, "creator", "circles", "TEXT")) // 2026-12-23: サークル名（1 行に 1 つ）
            FillCirclesFromComike(c);
        MoveKindsToTags(c);
        EnsureColumn(c, "item_account", "thumb", "TEXT");
        EnsureColumn(c, "item_account", "bulk_name", "TEXT"); // 2026-12-31: この作者の作品としてまとめて保存した（置く所の名前）
        EnsureColumn(c, "comike_circle", "buys", "TEXT"); // 2026-12-26: 即売会で買うもの（1 行に 1 つ）
        EnsureColumn(c, "comike_circle", "visited_at", "TEXT"); // 2026-12-26: 即売会で回った日時
        EnsureColumn(c, "shoot", "image", "TEXT"); // 2026-12-23: 撮影会・コスプレイベントの絵
        // DLsite のサークルのページを「Web」でなく DLsite のアカウント（RG12345）として扱うようにしたので、前に登録したものも直す
        MoveWebAccounts(c, Sources.Dlsite, "%dlsite.com/%/maker_id/%");
        KnowMisskey(c, []);
        MoveWebAccounts(c, Sources.Booth, "%.booth.pm%"); // 2026-12-31: 「Web」として登録していた BOOTH のショップ
        MoveWebAccounts(c, Sources.Nhentai, "%nhentai.net/%"); // 2027-01-01: 同じく nhentai の作者
        // hitomi.la の作者の URL を日本語の一覧にそろえる（2026-11-22 ユーザー希望「今の登録も書き換える」。1 回だけ）
        if (Scalar(c, "SELECT value FROM meta WHERE key='hitomi_url_rule'") as string != "japanese")
        {
            MigrateHitomiUrls(c);
            Exec(c, "INSERT INTO meta(key,value) VALUES('hitomi_url_rule','japanese') ON CONFLICT(key) DO UPDATE SET value=excluded.value");
        }
        // 作者のプロフィールのリンクの読み方を変えたので、前の読み方で調べた作者も調べ直す（2：X のプロフィールのリンクを全部足す）
        if (Scalar(c, "SELECT value FROM meta WHERE key='creator_links_rule'") as string != "2")
        {
            Exec(c, "UPDATE creator SET links_checked_at=NULL");
            Exec(c, "INSERT INTO meta(key,value) VALUES('creator_links_rule','2') ON CONFLICT(key) DO UPDATE SET value=excluded.value");
        }
    }

    /// <summary>登録した hitomi.la のアカウントの URL を「-japanese.html」にする（見分ける名前はそのまま）。</summary>
    static void MigrateHitomiUrls(SqliteConnection c)
    {
        var rows = new List<(long Creator, string Account, string Url)>();
        using (var cmd = Cmd(c, "SELECT creator_id, account_id, url FROM creator_account WHERE source=$h", ("$h", Sources.Hitomi)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        foreach (var (creator, account, url) in rows)
        {
            if (CreatorAccounts.Parse(url) is not { Source: Sources.Hitomi } a || a.Url == url) continue;
            Exec(c, "UPDATE creator_account SET url=$u WHERE creator_id=$c AND source=$h AND account_id=$a",
                ("$u", a.Url), ("$c", creator), ("$h", Sources.Hitomi), ("$a", account));
        }
    }

    /// <summary>
    /// 「Web」（対応していないサイト）として登録したアカウントのうち、今は source の作者のページと分かるものを、source のアカウントにする。
    /// </summary>
    /// <param name="like">見る識別子（「ホスト＋パス」）の形。</param>
    static void MoveWebAccounts(SqliteConnection c, string source, string like)
    {
        var rows = new List<(long Creator, string Account, string Url)>();
        using (var cmd = Cmd(c, "SELECT creator_id, account_id, url FROM creator_account WHERE source=$w AND account_id LIKE $l", ("$w", Sources.Web), ("$l", like)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) rows.Add((r.GetInt64(0), r.GetString(1), r.GetString(2)));
        foreach (var (creator, account, url) in rows)
        {
            if (CreatorAccounts.Parse(url) is not { } a || a.Source != source) continue;
            Exec(c, "UPDATE OR IGNORE creator_account SET source=$s, account_id=$a, url=$u WHERE creator_id=$c AND source=$w AND account_id=$o",
                ("$s", a.Source), ("$a", a.AccountId), ("$u", a.Url), ("$c", creator), ("$w", Sources.Web), ("$o", account));
            // 同じ作者に同じサークルが2つあった（別のフロアの URL など）ときは、残った古いほうを消す
            Exec(c, "DELETE FROM creator_account WHERE creator_id=$c AND source=$w AND account_id=$o", ("$c", creator), ("$w", Sources.Web), ("$o", account));
        }
        // 自分で外した印も直す（直さないと、プロフィールのリンクからまた足される）
        var removed = new List<(long Creator, string Account)>();
        using (var cmd = Cmd(c, "SELECT creator_id, account_id FROM creator_account_removed WHERE source=$w AND account_id LIKE $l", ("$w", Sources.Web), ("$l", like)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) removed.Add((r.GetInt64(0), r.GetString(1)));
        foreach (var (creator, account) in removed)
        {
            if (CreatorAccounts.Parse(account) is not { } a || a.Source != source) continue;
            Exec(c, "UPDATE OR REPLACE creator_account_removed SET source=$s, account_id=$a WHERE creator_id=$c AND source=$w AND account_id=$o",
                ("$s", a.Source), ("$a", a.AccountId), ("$c", creator), ("$w", Sources.Web), ("$o", account));
        }
    }

    /// <summary>Misskey だと確かめたサーバーを覚える（設定）。「Web」として登録していた、そのサーバーの作者のページは、Misskey のアカウントにする。</summary>
    public void KnowMisskey(string host)
    {
        using var c = Open();
        KnowMisskey(c, [host.ToLowerInvariant()]);
    }

    static void KnowMisskey(SqliteConnection c, string[] more)
    {
        var known = (Scalar(c, "SELECT value FROM meta WHERE key=$k", ("$k", SettingKeys.MisskeyHosts)) as string)?.Split(',', StringSplitOptions.RemoveEmptyEntries) ?? [];
        Misskey.Know([.. known, .. more]);
        if (more.Except(known).Any())
            Exec(c, "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value", ("$k", SettingKeys.MisskeyHosts), ("$v", string.Join(',', known.Union(more))));
        MoveWebAccounts(c, Sources.Misskey, "%/@%");
    }

    const string Schema = """
        CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS item(
            source TEXT NOT NULL, external_id TEXT NOT NULL, url TEXT, title TEXT,
            added_at TEXT, added_at_raw TEXT, published_at TEXT, discovered_at TEXT NOT NULL,
            views INTEGER, rating REAL, duration_sec INTEGER, pages INTEGER,
            original_rank INTEGER, rank_context TEXT, reviewed_at TEXT,
            PRIMARY KEY(source, external_id));
        CREATE TABLE IF NOT EXISTS review_batch(
            id INTEGER PRIMARY KEY AUTOINCREMENT, source TEXT NOT NULL, filter TEXT NOT NULL, sort TEXT NOT NULL,
            created_at TEXT NOT NULL, confirmed_at TEXT);
        CREATE TABLE IF NOT EXISTS batch_item(
            batch_id INTEGER NOT NULL REFERENCES review_batch(id) ON DELETE CASCADE, position INTEGER NOT NULL,
            external_id TEXT NOT NULL, selected INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(batch_id, position));
        CREATE TABLE IF NOT EXISTS job(
            id INTEGER PRIMARY KEY AUTOINCREMENT, source TEXT NOT NULL, external_id TEXT NOT NULL, state TEXT NOT NULL,
            attempts INTEGER NOT NULL DEFAULT 0, target_path TEXT, format TEXT, error TEXT,
            created_at TEXT NOT NULL, updated_at TEXT NOT NULL,
            UNIQUE(source, external_id));
        CREATE TABLE IF NOT EXISTS asset(
            source TEXT NOT NULL, external_id TEXT NOT NULL, path TEXT, completed_at TEXT NOT NULL,
            PRIMARY KEY(source, external_id));
        CREATE TABLE IF NOT EXISTS playlist(
            id TEXT PRIMARY KEY, input TEXT NOT NULL, position INTEGER NOT NULL, initial_count INTEGER,
            last_success_at TEXT, last_new_count INTEGER, last_savable_count INTEGER, last_error TEXT, last_attempt_at TEXT);
        CREATE TABLE IF NOT EXISTS membership(
            playlist_id TEXT NOT NULL REFERENCES playlist(id) ON DELETE CASCADE, video_id TEXT NOT NULL,
            position INTEGER, status TEXT NOT NULL, first_seen_at TEXT NOT NULL,
            PRIMARY KEY(playlist_id, video_id));
        CREATE TABLE IF NOT EXISTS sync_run(
            id INTEGER PRIMARY KEY AUTOINCREMENT, target TEXT NOT NULL, started_at TEXT NOT NULL,
            finished_at TEXT, result TEXT, detail TEXT);
        CREATE TABLE IF NOT EXISTS download_log(
            id INTEGER PRIMARY KEY AUTOINCREMENT, source TEXT NOT NULL, external_id TEXT, title TEXT, url TEXT,
            path TEXT, completed_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS download_queue(
            source TEXT NOT NULL, external_id TEXT NOT NULL, url TEXT NOT NULL, title TEXT, queued_at TEXT NOT NULL,
            PRIMARY KEY(source, external_id));
        CREATE TABLE IF NOT EXISTS download_unavailable(
            source TEXT NOT NULL, external_id TEXT NOT NULL, title TEXT, url TEXT, folder TEXT, error TEXT NOT NULL,
            failed_at TEXT NOT NULL, PRIMARY KEY(source, external_id));
        CREATE TABLE IF NOT EXISTS youtube_skip(
            video_id TEXT PRIMARY KEY, skipped_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS playlist_meta(
            id TEXT PRIMARY KEY, title TEXT, channel TEXT, thumbnail TEXT, item_count INTEGER, fetched_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS creator(
            id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, kind TEXT, memo TEXT,
            favorite INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS creator_account(
            creator_id INTEGER NOT NULL REFERENCES creator(id) ON DELETE CASCADE, source TEXT NOT NULL, account_id TEXT NOT NULL,
            url TEXT NOT NULL, position INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(source, account_id));
        CREATE INDEX IF NOT EXISTS creator_account_by_creator ON creator_account(creator_id);
        CREATE TABLE IF NOT EXISTS creator_tag(
            creator_id INTEGER NOT NULL REFERENCES creator(id) ON DELETE CASCADE, tag TEXT NOT NULL,
            PRIMARY KEY(creator_id, tag));
        CREATE TABLE IF NOT EXISTS creator_account_removed(
            creator_id INTEGER NOT NULL REFERENCES creator(id) ON DELETE CASCADE, source TEXT NOT NULL, account_id TEXT NOT NULL,
            PRIMARY KEY(creator_id, source, account_id));
        CREATE TABLE IF NOT EXISTS creator_account_elsewhere(
            creator_id INTEGER NOT NULL REFERENCES creator(id) ON DELETE CASCADE, source TEXT NOT NULL, account_id TEXT NOT NULL,
            PRIMARY KEY(creator_id, source, account_id));
        CREATE TABLE IF NOT EXISTS item_account(
            source TEXT NOT NULL, external_id TEXT NOT NULL, account_id TEXT NOT NULL, title TEXT, url TEXT, seen_at TEXT NOT NULL,
            PRIMARY KEY(source, external_id, account_id));
        CREATE INDEX IF NOT EXISTS item_account_by_account ON item_account(source, account_id);
        CREATE TABLE IF NOT EXISTS edition(
            source TEXT NOT NULL, external_id TEXT NOT NULL, original_id TEXT NOT NULL, recorded_at TEXT NOT NULL,
            PRIMARY KEY(source, external_id));
        """;

    DateTimeOffset Now => clock.GetUtcNow();

    // ───────────── 設定 ─────────────

    public string? GetSetting(string key)
    {
        using var c = Open();
        return Scalar(c, "SELECT value FROM meta WHERE key=$k", ("$k", key)) as string;
    }

    /// <summary>
    /// 設定に入っている場所（yt-dlp・ffmpeg など）のうち、<paramref name="oldPrefix"/> で始まるものを
    /// <paramref name="newPrefix"/> に付け替える（データの置き場を移したとき）。付け替えた数を返す。
    /// </summary>
    public int RebaseSettingPaths(string oldPrefix, string newPrefix)
    {
        if (oldPrefix.Length == 0 || oldPrefix == newPrefix) return 0;
        using var c = Open();
        return Exec(c, "UPDATE meta SET value = $n || substr(value, length($o) + 1) WHERE substr(value, 1, length($o)) = $o",
            ("$o", oldPrefix), ("$n", newPrefix));
    }

    /// <summary>
    /// フォルダーを移したとき、保存の記録・待っているダウンロード・指定した保存先の場所を付け替える（2026-12-17。メディアのフォルダーを 1 か所に集める）。
    /// 付け替えた保存の記録の数を返す。
    /// </summary>
    public int RebaseSavedPaths(string from, string to)
    {
        (from, to) = (from.TrimEnd('\\'), to.TrimEnd('\\'));
        if (from.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)) return 0;
        using var c = Open();
        using var tx = c.BeginTransaction();
        string Update(string table, string column) =>
            $"UPDATE {table} SET {column} = $n || substr({column}, length($o) + 1) WHERE ({column} = $o COLLATE NOCASE OR substr({column}, 1, length($o) + 1) = $o || '\\' COLLATE NOCASE)";
        var done = Exec(c, Update("asset", "path"), ("$o", from), ("$n", to));
        Exec(c, Update("job", "target_path"), ("$o", from), ("$n", to));
        Exec(c, Update("download_log", "path"), ("$o", from), ("$n", to));
        Exec(c, Update("download_queue", "folder"), ("$o", from), ("$n", to)); // 待っているダウンロードが、前の場所へ保存しないように
        Exec(c, Update("download_unavailable", "folder"), ("$o", from), ("$n", to));
        Exec(c, Update("meta", "value") + " AND key LIKE 'save_folder%'", ("$o", from), ("$n", to));
        tx.Commit();
        return done;
    }

    /// <summary>空文字・null は削除。</summary>
    public void SetSetting(string key, string? value)
    {
        using var c = Open();
        if (string.IsNullOrWhiteSpace(value)) Exec(c, "DELETE FROM meta WHERE key=$k", ("$k", key));
        else Exec(c, "INSERT INTO meta(key,value) VALUES($k,$v) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
            ("$k", key), ("$v", value.Trim()));
    }

    // ───────────── 候補の取り込み ─────────────

    /// <summary>
    /// 候補を登録する。同じ (提供元, ID) の再取込はメタデータだけを更新し、確認状態は変えない。
    /// 空の値で既存の値を消すことはない。
    /// </summary>
    public ImportResult Import(IEnumerable<CandidateInput> inputs, string? rankContext = null)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        int added = 0, updated = 0;
        var now = Iso(Now);
        foreach (var x in inputs)
        {
            bool exists = Scalar(c, "SELECT 1 FROM item WHERE source=$s AND external_id=$id", ("$s", x.Source), ("$id", x.ExternalId)) != null;
            Exec(c, """
                INSERT INTO item(source, external_id, url, title, added_at, added_at_raw, discovered_at,
                                 views, rating, duration_sec, pages, original_rank, rank_context)
                VALUES($s, $id, $url, $title, $added, $raw, $now, $views, $rating, $dur, $pages, $rank,
                       CASE WHEN $rank IS NULL THEN NULL ELSE $ctx END)
                ON CONFLICT(source, external_id) DO UPDATE SET
                    url = COALESCE(excluded.url, url),
                    title = COALESCE(excluded.title, title),
                    added_at = COALESCE(excluded.added_at, added_at),
                    added_at_raw = CASE WHEN excluded.added_at IS NOT NULL THEN NULL
                                        ELSE COALESCE(excluded.added_at_raw, added_at_raw) END,
                    views = COALESCE(excluded.views, views),
                    rating = COALESCE(excluded.rating, rating),
                    duration_sec = COALESCE(excluded.duration_sec, duration_sec),
                    pages = COALESCE(excluded.pages, pages),
                    original_rank = COALESCE(excluded.original_rank, original_rank),
                    rank_context = CASE WHEN excluded.original_rank IS NOT NULL THEN excluded.rank_context ELSE rank_context END
                """,
                ("$s", x.Source), ("$id", x.ExternalId), ("$url", x.Url), ("$title", x.Title),
                ("$added", Iso(x.AddedAt)), ("$raw", x.AddedAtRaw), ("$now", now), ("$views", x.Views),
                ("$rating", x.Rating), ("$dur", x.DurationSeconds), ("$pages", x.Pages),
                ("$rank", x.OriginalRank), ("$ctx", rankContext));
            if (exists) updated++; else added++;
        }
        tx.Commit();
        return new(added, updated);
    }

    /// <summary>ブラウザで開いている作品を、その場で確認済みにする（未登録なら登録する）。</summary>
    public void MarkReviewed(string source, string id, string? url = null, string? title = null) =>
        MarkReviewed(source, [(id, url, title)]);

    /// <summary>サイトの一覧ページで表示していた作品をまとめて確認済みにする（1トランザクション）。</summary>
    public void MarkReviewed(string source, IEnumerable<(string Id, string? Url, string? Title)> items)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Iso(Now);
        foreach (var (id, url, title) in items) UpsertReviewed(c, source, id, url, title, now);
        tx.Commit();
    }

    /// <summary>ダウンロードが完了した作品を記録する。確認済みにし、保存ジョブを消し、保存先を残す。</summary>
    /// <summary>保存したファイルのパス（記録がなければ null）。</summary>
    public string? GetSavedPath(string source, string id)
    {
        using var c = Open();
        return Scalar(c, "SELECT path FROM asset WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id)) as string;
    }

    public void RecordSaved(string source, string id, string? url, string? title, string? path)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Iso(Now);
        UpsertReviewed(c, source, id, url, title, now);
        Exec(c, "DELETE FROM job WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
        Exec(c, """
            INSERT INTO asset(source, external_id, path, completed_at) VALUES($s, $id, $path, $now)
            ON CONFLICT(source, external_id) DO UPDATE SET path=excluded.path, completed_at=excluded.completed_at
            """, ("$s", source), ("$id", id), ("$path", path), ("$now", now));
        tx.Commit();
    }

    /// <summary>
    /// 翻訳版の作品を、日本語版（DLsite の作品番号）の保存に回したことを記録する（2026-11-12 ユーザー報告「ASMROnlineで保存しても網掛がかからないし、
    /// 保存済みともならない」: ASMR Online の画面で、回した先の保存の状態を出すため）。
    /// </summary>
    public void RecordEdition(string source, string id, string originalId)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO edition(source, external_id, original_id, recorded_at) VALUES($s, $id, $o, $now)
            ON CONFLICT(source, external_id) DO UPDATE SET original_id=excluded.original_id, recorded_at=excluded.recorded_at
            """, ("$s", source), ("$id", id), ("$o", originalId), ("$now", Iso(Now)));
    }

    /// <summary>指定IDのうち、日本語版の保存に回したものの、回した先の作品番号（記録のないIDは含まない）。</summary>
    public Dictionary<string, string> GetEditions(string source, IEnumerable<string> ids)
    {
        using var c = Open();
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var id in ids.Distinct())
        {
            using var cmd = Cmd(c, "SELECT original_id FROM edition WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
            if (cmd.ExecuteScalar() is string original) result[id] = original;
        }
        return result;
    }

    /// <summary>日本語版の保存に回した元の作品番号（<paramref name="originalId"/> に回したもののうち最後のもの。なければ null）。</summary>
    public string? FindEditionFrom(string source, string originalId)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT external_id FROM edition WHERE source=$s AND original_id=$o ORDER BY recorded_at DESC LIMIT 1",
            ("$s", source), ("$o", originalId));
        return cmd.ExecuteScalar() as string;
    }

    /// <summary>サイト上のバッジ表示用に、指定IDの確認・保存状態を返す（未登録のIDは含まない）。</summary>
    public Dictionary<string, ItemState> GetStates(string source, IEnumerable<string> ids)
    {
        using var c = Open();
        var result = new Dictionary<string, ItemState>(StringComparer.Ordinal);
        foreach (var id in ids.Distinct())
        {
            using var cmd = Cmd(c, ItemSelect + " WHERE i.source=$s AND i.external_id=$id", ("$s", source), ("$id", id));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) continue;
            var item = ReadItem(r);
            result[id] = new(item.ReviewedAt != null, item.Saved, item.Job);
        }
        return result;
    }

    static void UpsertReviewed(SqliteConnection c, string source, string id, string? url, string? title, string? now)
    {
        Exec(c, """
            INSERT INTO item(source, external_id, url, title, discovered_at, reviewed_at) VALUES($s, $id, $url, $title, $now, $now)
            ON CONFLICT(source, external_id) DO UPDATE SET
                url = COALESCE(excluded.url, url), title = COALESCE(excluded.title, title),
                reviewed_at = COALESCE(reviewed_at, excluded.reviewed_at)
            """, ("$s", source), ("$id", id), ("$url", url), ("$title", title), ("$now", now));
        // 作品の ID・URL から投稿者が分かるサイト（Pawchive・X）は、ここで投稿者を記録しておく（作者の照合に使う）
        if (CreatorAccounts.AccountOfItem(source, id, url) is { } account)
            InsertItemAccount(c, source, id, account, title, url, null, now!);
    }

    public Item? GetItem(string source, string id)
    {
        using var c = Open();
        using var cmd = Cmd(c, ItemSelect + " WHERE i.source=$s AND i.external_id=$id", ("$s", source), ("$id", id));
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadItem(r) : null;
    }

    // ───────────── 新着レビュー ─────────────

    /// <summary>
    /// 1ページ分を表示用に固定する。表示した ID と順序を review_batch に記録し、確定はこの範囲だけに作用する。
    /// </summary>
    public ReviewBatch OpenBatch(ReviewQuery q)
    {
        using var c = Open();
        var byStatus = LoadItems(c, q.Source).Where(i => Matches(i, q.Filter)).ToList();
        int unknown = byStatus.Count(i => i.AddedAt is null);
        IEnumerable<Item> matching = byStatus;
        if (q.UnknownDateOnly) matching = byStatus.Where(i => i.AddedAt is null);
        else if (q.Day is { } day) matching = byStatus.Where(i => i.AddedAt is { } t && Jst.DayOf(t) == day);

        var ordered = Sorting.Apply(matching.ToList(), q.Sort, q.Seed);
        var page = ordered.Skip(q.Page * q.PageSize).Take(q.PageSize).ToList();
        if (page.Count == 0) return ReviewBatch.Empty with { TotalMatching = ordered.Count, UnknownDateCount = unknown };

        using var tx = c.BeginTransaction();
        Exec(c, "INSERT INTO review_batch(source, filter, sort, created_at) VALUES($s, $f, $o, $now)",
            ("$s", q.Source), ("$f", q.Filter.ToString()), ("$o", q.Sort.ToString()), ("$now", Iso(Now)));
        long id = (long)Scalar(c, "SELECT last_insert_rowid()")!;
        for (int i = 0; i < page.Count; i++)
            Exec(c, "INSERT INTO batch_item(batch_id, position, external_id) VALUES($b, $p, $id)",
                ("$b", id), ("$p", i), ("$id", page[i].ExternalId));
        tx.Commit();
        return new(id, page, ordered.Count, unknown);
    }

    /// <summary>
    /// ページの確定（1トランザクション）。表示した全IDに確認時刻を書き、選択IDだけ保存ジョブを登録する。
    /// 同じバッチの二重確定は <see cref="BatchAlreadyConfirmedException"/>。保存ジョブは項目ごとに1件まで。
    /// </summary>
    public ConfirmResult Confirm(long batchId, IReadOnlyCollection<string> selectedIds)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var source = Scalar(c, "SELECT source FROM review_batch WHERE id=$b", ("$b", batchId)) as string
            ?? throw new InvalidOperationException("表示中のページが見つかりません。再読込してください。");
        var now = Iso(Now);
        if (Exec(c, "UPDATE review_batch SET confirmed_at=$now WHERE id=$b AND confirmed_at IS NULL", ("$now", now), ("$b", batchId)) != 1)
            throw new BatchAlreadyConfirmedException();

        var shown = new List<string>();
        using (var cmd = Cmd(c, "SELECT external_id FROM batch_item WHERE batch_id=$b ORDER BY position", ("$b", batchId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) shown.Add(r.GetString(0));
        var selected = selectedIds.ToHashSet(StringComparer.Ordinal);
        if (!selected.IsSubsetOf(shown)) throw new ArgumentException("表示していない作品は確定できません。", nameof(selectedIds));

        foreach (var id in shown)
            Exec(c, "UPDATE item SET reviewed_at=COALESCE(reviewed_at, $now) WHERE source=$s AND external_id=$id",
                ("$now", now), ("$s", source), ("$id", id));

        int manual = 0, already = 0;
        // 確定しても保存ジョブは自動で動かさない（保存は利用者がサイト上の「保存」ボタンを押した作品だけを 1 件ずつ）。自動で動かす数（Queued）はいつも 0
        foreach (var id in shown.Where(selected.Contains))
        {
            Exec(c, "UPDATE batch_item SET selected=1 WHERE batch_id=$b AND external_id=$id", ("$b", batchId), ("$id", id));
            bool saved = Scalar(c, "SELECT 1 FROM asset WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id)) != null;
            int inserted = saved ? 0 : Exec(c, """
                INSERT INTO job(source, external_id, state, created_at, updated_at) VALUES($s, $id, $st, $now, $now)
                ON CONFLICT(source, external_id) DO NOTHING
                """, ("$s", source), ("$id", id), ("$st", ToDb(JobState.Manual)), ("$now", now));
            if (inserted == 0) already++;
            else manual++;
        }
        tx.Commit();
        return new(shown.Count, 0, manual, already);
    }

    /// <summary>手動で保存し終えた作品のジョブを完了にする。</summary>
    public int MarkSaved(string source, IEnumerable<string> ids)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        int n = 0;
        var now = Iso(Now);
        foreach (var id in ids)
        {
            n += Exec(c, "DELETE FROM job WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
            Exec(c, "INSERT INTO asset(source, external_id, completed_at) VALUES($s, $id, $now) ON CONFLICT DO NOTHING",
                ("$s", source), ("$id", id), ("$now", now));
        }
        tx.Commit();
        return n;
    }

    /// <summary>保存対象から外す（確認済みのまま残る）。</summary>
    public int CancelJobs(string source, IEnumerable<string> ids)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        int n = ids.Sum(id => Exec(c, "DELETE FROM job WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id)));
        tx.Commit();
        return n;
    }

    /// <summary>確定されずに残った古い表示記録を消す。</summary>
    public void PruneBatches(TimeSpan olderThan)
    {
        using var c = Open();
        Exec(c, "DELETE FROM review_batch WHERE confirmed_at IS NULL AND created_at < $t", ("$t", Iso(Now - olderThan)));
    }

    static bool Matches(Item i, ReviewFilter f) => f switch
    {
        ReviewFilter.Unreviewed => i.ReviewedAt is null,
        ReviewFilter.Reviewed => i.ReviewedAt is not null,
        ReviewFilter.Unsaved => i.ReviewedAt is not null && !i.Saved && i.Job is null,
        ReviewFilter.ManualPending => i.Job == JobState.Manual,
        _ => false,
    };

    const string ItemSelect = """
        SELECT i.source, i.external_id, i.url, i.title, i.added_at, i.added_at_raw, i.published_at, i.discovered_at,
               i.views, i.rating, i.duration_sec, i.pages, i.original_rank, i.rank_context, i.reviewed_at,
               j.state, a.external_id IS NOT NULL
        FROM item i
        LEFT JOIN job j ON j.source = i.source AND j.external_id = i.external_id
        LEFT JOIN asset a ON a.source = i.source AND a.external_id = i.external_id
        """;

    static List<Item> LoadItems(SqliteConnection c, string source)
    {
        using var cmd = Cmd(c, ItemSelect + " WHERE i.source=$s", ("$s", source));
        using var r = cmd.ExecuteReader();
        var list = new List<Item>();
        while (r.Read()) list.Add(ReadItem(r));
        return list;
    }

    static Item ReadItem(SqliteDataReader r) => new()
    {
        Source = r.GetString(0),
        ExternalId = r.GetString(1),
        Url = Str(r, 2),
        Title = Str(r, 3),
        AddedAt = Dto(r, 4),
        AddedAtRaw = Str(r, 5),
        PublishedAt = Dto(r, 6),
        DiscoveredAt = Dto(r, 7) ?? default,
        Views = r.IsDBNull(8) ? null : r.GetInt64(8),
        Rating = r.IsDBNull(9) ? null : r.GetDouble(9),
        DurationSeconds = r.IsDBNull(10) ? null : r.GetInt32(10),
        Pages = r.IsDBNull(11) ? null : r.GetInt32(11),
        OriginalRank = r.IsDBNull(12) ? null : r.GetInt32(12),
        RankContext = Str(r, 13),
        ReviewedAt = Dto(r, 14),
        Job = r.IsDBNull(15) ? null : Enum.Parse<JobState>(r.GetString(15), ignoreCase: true),
        Saved = r.GetInt64(16) != 0,
    };

    // ───────────── 再生リスト ─────────────

    public IReadOnlyList<PlaylistInfo> GetPlaylists()
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT id, input, position, initial_count, last_success_at, last_new_count, last_savable_count, last_error, last_attempt_at
            FROM playlist ORDER BY position
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<PlaylistInfo>();
        while (r.Read())
            list.Add(new(r.GetString(0), r.GetString(1), r.GetInt32(2), Int(r, 3), Dto(r, 4), Int(r, 5), Int(r, 6), Str(r, 7), Dto(r, 8)));
        return list;
    }

    /// <summary>登録リストを置き換える。外したリストの所属情報は消えるが、動画の記録と archive.txt は変えない。</summary>
    public void SetPlaylists(IEnumerable<(string Id, string Input)> lists)
    {
        var unique = lists.DistinctBy(l => l.Id).ToList();
        using var c = Open();
        using var tx = c.BeginTransaction();
        var existing = new List<string>();
        using (var cmd = Cmd(c, "SELECT id FROM playlist"))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) existing.Add(r.GetString(0));
        foreach (var id in existing.Except(unique.Select(l => l.Id)))
            Exec(c, "DELETE FROM playlist WHERE id=$id", ("$id", id));
        for (int i = 0; i < unique.Count; i++)
            Exec(c, "INSERT INTO playlist(id, input, position) VALUES($id, $in, $p) ON CONFLICT(id) DO UPDATE SET input=excluded.input, position=excluded.position",
                ("$id", unique[i].Id), ("$in", unique[i].Input), ("$p", i));
        tx.Commit();
    }

    /// <summary>
    /// 1リストを末尾まで読んだ結果を反映する。途中挿入にも対応するため既知IDで打ち切らず、全件で差分を取る。
    /// 戻り値は前回から増えた動画数と、archive にない視聴可能な動画数。
    /// </summary>
    public (int New, int Savable) ApplyPlaylistSnapshot(string playlistId, IReadOnlyList<PlaylistEntry> entries, IReadOnlySet<string> archive)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var now = Iso(Now);
        var known = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = Cmd(c, "SELECT video_id FROM membership WHERE playlist_id=$p", ("$p", playlistId)))
        using (var r = cmd.ExecuteReader())
            while (r.Read()) known.Add(r.GetString(0));

        var seen = new HashSet<string>(StringComparer.Ordinal);
        int fresh = 0, savable = 0;
        foreach (var e in entries)
        {
            if (!seen.Add(e.VideoId)) continue;
            if (!known.Contains(e.VideoId)) fresh++;
            if (e.IsAvailable && !archive.Contains(e.VideoId)) savable++;
            Exec(c, """
                INSERT INTO membership(playlist_id, video_id, position, status, first_seen_at) VALUES($p, $v, $pos, $st, $now)
                ON CONFLICT(playlist_id, video_id) DO UPDATE SET position=excluded.position, status=excluded.status
                """, ("$p", playlistId), ("$v", e.VideoId), ("$pos", e.Position), ("$st", e.Status), ("$now", now));
            // 非公開・削除済みの仮タイトルで、以前に取れた本来のタイトルを上書きしない
            Exec(c, """
                INSERT INTO item(source, external_id, url, title, discovered_at, duration_sec) VALUES('youtube', $v, $url, $title, $now, $d)
                ON CONFLICT(source, external_id) DO UPDATE SET
                    title = CASE WHEN $ok = 1 THEN excluded.title ELSE COALESCE(title, excluded.title) END,
                    duration_sec = COALESCE(excluded.duration_sec, duration_sec)
                """, ("$v", e.VideoId), ("$url", Sources.CanonicalUrl(Sources.YouTube, e.VideoId)), ("$title", e.Title),
                ("$now", now), ("$ok", e.IsAvailable ? 1 : 0), ("$d", e.DurationSec));
        }
        foreach (var gone in known.Except(seen))
            Exec(c, "DELETE FROM membership WHERE playlist_id=$p AND video_id=$v", ("$p", playlistId), ("$v", gone));
        Exec(c, """
            UPDATE playlist SET initial_count=COALESCE(initial_count, $n), last_success_at=$now, last_attempt_at=$now,
                last_new_count=$new, last_savable_count=$sav, last_error=NULL WHERE id=$p
            """, ("$n", seen.Count), ("$now", now), ("$new", fresh), ("$sav", savable), ("$p", playlistId));
        tx.Commit();
        return (fresh, savable);
    }

    /// <summary>失敗時は最終成功時刻・所属情報を進めない。</summary>
    public void RecordPlaylistFailure(string playlistId, string error)
    {
        using var c = Open();
        Exec(c, "UPDATE playlist SET last_attempt_at=$now, last_error=$e WHERE id=$p", ("$now", Iso(Now)), ("$e", error), ("$p", playlistId));
    }

    /// <summary>archive.txt にない動画。複数リストに入っている動画も1件にまとめる。</summary>
    public IReadOnlyList<YouTubeCandidate> GetYouTubeCandidates(IReadOnlySet<string> archive)
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT m.video_id, m.status, m.playlist_id, i.title, i.duration_sec FROM membership m
            JOIN playlist p ON p.id = m.playlist_id
            LEFT JOIN item i ON i.source = 'youtube' AND i.external_id = m.video_id
            ORDER BY p.position, m.position
            """);
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, (string? Title, string Status, List<string> Lists, int? Duration)>(StringComparer.Ordinal);
        var order = new List<string>();
        while (r.Read())
        {
            var video = r.GetString(0);
            if (archive.Contains(video)) continue;
            var status = r.GetString(1);
            if (!map.TryGetValue(video, out var v))
            {
                map[video] = v = (Str(r, 3), status, [], r.IsDBNull(4) ? null : r.GetInt32(4));
                order.Add(video);
            }
            else if (status is "public" or "unlisted")
                map[video] = v = v with { Status = status };
            v.Lists.Add(r.GetString(2));
        }
        return order.Select(id => new YouTubeCandidate(id, map[id].Title, map[id].Status, map[id].Lists, map[id].Duration)).ToList();
    }

    // ───────────── 保存しない YouTube の動画（2026-11-15） ─────────────

    /// <summary>「保存しない」にした動画の ID。保存の記録（archive）とは別に持ち、いつでも戻せる。</summary>
    public HashSet<string> GetYouTubeSkips()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT video_id FROM youtube_skip");
        using var r = cmd.ExecuteReader();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        while (r.Read()) ids.Add(r.GetString(0));
        return ids;
    }

    /// <summary>動画を「保存しない」にする（skipped が false なら戻す）。</summary>
    public void SetYouTubeSkipped(IEnumerable<string> videoIds, bool skipped)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var id in videoIds)
            Exec(c, skipped
                    ? "INSERT INTO youtube_skip(video_id, skipped_at) VALUES($v, $now) ON CONFLICT(video_id) DO NOTHING"
                    : "DELETE FROM youtube_skip WHERE video_id=$v",
                ("$v", id), ("$now", Iso(Now)));
        tx.Commit();
    }

    /// <summary>再生リスト1件に入っている動画すべて（archive 済みも含む）。差分確認したときの並び順。</summary>
    public IReadOnlyList<YouTubeCandidate> GetPlaylistVideos(string playlistId)
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT m.video_id, m.status, i.title, i.duration_sec FROM membership m
            LEFT JOIN item i ON i.source = 'youtube' AND i.external_id = m.video_id
            WHERE m.playlist_id = $p
            ORDER BY m.position
            """, ("$p", playlistId));
        using var r = cmd.ExecuteReader();
        var list = new List<YouTubeCandidate>();
        while (r.Read()) list.Add(new(r.GetString(0), Str(r, 2), r.GetString(1), [playlistId], r.IsDBNull(3) ? null : r.GetInt32(3)));
        return list;
    }

    public long StartSyncRun(string target)
    {
        using var c = Open();
        Exec(c, "INSERT INTO sync_run(target, started_at) VALUES($t, $now)", ("$t", target), ("$now", Iso(Now)));
        return (long)Scalar(c, "SELECT last_insert_rowid()")!;
    }

    public void FinishSyncRun(long id, string result, string? detail)
    {
        using var c = Open();
        Exec(c, "UPDATE sync_run SET finished_at=$now, result=$r, detail=$d WHERE id=$id",
            ("$now", Iso(Now)), ("$r", result), ("$d", detail), ("$id", id));
    }


    // ───────────── ダウンロード履歴 ─────────────

    /// <summary>完了したダウンロードを履歴に残す（作品IDが分からない直接ダウンロードも含む）。</summary>
    public long AddDownloadLog(string source, string? id, string? title, string? url, string? path)
    {
        using var c = Open();
        Exec(c, "INSERT INTO download_log(source, external_id, title, url, path, completed_at) VALUES($s, $id, $t, $u, $p, $now)",
            ("$s", source), ("$id", string.IsNullOrEmpty(id) ? null : id), ("$t", title), ("$u", url), ("$p", path), ("$now", Iso(Now)));
        return (long)Scalar(c, "SELECT last_insert_rowid()")!;
    }

    /// <summary>新しい順に履歴を返す。</summary>
    public List<DownloadLogEntry> GetDownloadLog(int limit = 500)
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT id, source, external_id, title, url, path, completed_at FROM download_log ORDER BY id DESC LIMIT $n", ("$n", limit));
        using var r = cmd.ExecuteReader();
        var list = new List<DownloadLogEntry>();
        while (r.Read())
            list.Add(new(r.GetInt64(0), r.GetString(1), Str(r, 2), Str(r, 3), Str(r, 4), Str(r, 5), Dto(r, 6)!.Value));
        return list;
    }

    /// <summary>届いたもの全部（古い順）。動画の長さ・ページ数は、サイトの一覧か保存したファイルから分かったものだけ（<see cref="SetItemLength"/>）。</summary>
    public List<Arrival> GetArrivals()
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT d.id, d.source, d.external_id, d.title, d.url, d.path, d.completed_at, i.duration_sec, i.pages
            FROM download_log d LEFT JOIN item i ON i.source=d.source AND i.external_id=d.external_id ORDER BY d.id
            """);
        using var r = cmd.ExecuteReader();
        var list = new List<Arrival>();
        while (r.Read())
            list.Add(new(new(r.GetInt64(0), r.GetString(1), Str(r, 2), Str(r, 3), Str(r, 4), Str(r, 5), Dto(r, 6)!.Value),
                r.IsDBNull(7) ? null : r.GetInt32(7), r.IsDBNull(8) ? null : r.GetInt32(8)));
        return list;
    }

    /// <summary>保存したファイルから分かった、動画の長さ・ページ数を覚える（サイトの一覧で分かっていれば、そのまま）。</summary>
    public void SetItemLength(string source, string id, int? durationSeconds, int? pages)
    {
        using var c = Open();
        Exec(c, "UPDATE item SET duration_sec=COALESCE(duration_sec, $d), pages=COALESCE(pages, $p) WHERE source=$s AND external_id=$id",
            ("$s", source), ("$id", id), ("$d", durationSeconds), ("$p", pages));
    }

    /// <summary>履歴から消す（ファイルと保存済みの記録はそのまま）。</summary>
    public void DeleteDownloadLog(IEnumerable<long> ids)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var id in ids) Exec(c, "DELETE FROM download_log WHERE id=$id", ("$id", id));
        tx.Commit();
    }

    /// <summary>履歴を全部消す（ファイルと保存済みの記録はそのまま）。</summary>
    public void ClearDownloadLog()
    {
        using var c = Open();
        Exec(c, "DELETE FROM download_log");
    }

    // ───────────── 取得できなかった作品（完了扱い。保存記録や archive には入れない） ─────────────

    public void RecordUnavailable(string source, string id, string? title, string? url, string? folder, string error)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO download_unavailable(source, external_id, title, url, folder, error, failed_at) VALUES($s, $id, $t, $u, $f, $e, $now)
            ON CONFLICT(source, external_id) DO UPDATE SET title=COALESCE(excluded.title, title), url=excluded.url,
                folder=COALESCE(excluded.folder, folder), error=excluded.error, failed_at=excluded.failed_at
            """, ("$s", source), ("$id", id), ("$t", title), ("$u", url), ("$f", folder), ("$e", error), ("$now", Iso(Now)));
    }

    public void RemoveUnavailable(string source, string id)
    {
        using var c = Open();
        Exec(c, "DELETE FROM download_unavailable WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
    }

    /// <summary>新しい順。</summary>
    public List<UnavailableEntry> GetUnavailable()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT source, external_id, title, url, folder, error, failed_at FROM download_unavailable ORDER BY failed_at DESC");
        using var r = cmd.ExecuteReader();
        var list = new List<UnavailableEntry>();
        while (r.Read())
            list.Add(new(r.GetString(0), r.GetString(1), Str(r, 2), Str(r, 3), Str(r, 4), r.GetString(5), Dto(r, 6)!.Value));
        return list;
    }

    // ───────────── 保存待ち（再起動しても続きから処理する） ─────────────

    /// <summary>保存待ち・処理中の作品を記録する。すでにあれば何もしない（並び順を保つ）。</summary>
    /// <param name="folder">保存先のサブフォルダ（YouTube の再生リスト名など）。</param>
    /// <param name="options">保存のしかた（再ダウンロード・音声だけ）。</param>
    public void AddQueued(string source, string id, string url, string? title, string? folder = null, DownloadOptions options = DownloadOptions.None)
    {
        using var c = Open();
        // エラーで止まっていた作品をもう一度並べたときは、エラーの印を消し、保存のしかたを新しくする（並び順は保つ）
        Exec(c, """
            INSERT INTO download_queue(source, external_id, url, title, queued_at, folder, options) VALUES($s, $id, $u, $t, $now, $f, $o)
            ON CONFLICT DO UPDATE SET error=NULL, failed_at=NULL, folder=excluded.folder, options=excluded.options
            """,
            ("$s", source), ("$id", id), ("$u", url), ("$t", title), ("$now", Iso(Now)), ("$f", folder), ("$o", (int)options));
    }

    /// <summary>
    /// エラーで止まった作品を記録する（2026-11-14 ユーザー希望「ソフトを再起動するとエラーの投稿が消えてしまうのやめてほしい」）。
    /// 次の起動ではエラーのまま一覧に出す（自動では始めない）。
    /// </summary>
    public void RecordQueuedFailure(string source, string id, string url, string? title, string? folder, string error,
        DownloadOptions options = DownloadOptions.None)
    {
        using var c = Open();
        Exec(c, """
            INSERT INTO download_queue(source, external_id, url, title, queued_at, folder, error, failed_at, options) VALUES($s, $id, $u, $t, $now, $f, $e, $now, $o)
            ON CONFLICT DO UPDATE SET title=COALESCE(excluded.title, title), error=excluded.error, failed_at=excluded.failed_at, options=excluded.options
            """,
            ("$s", source), ("$id", id), ("$u", url), ("$t", title), ("$now", Iso(Now)), ("$f", folder), ("$e", error), ("$o", (int)options));
    }

    public void RemoveQueued(string source, string id)
    {
        using var c = Open();
        Exec(c, "DELETE FROM download_queue WHERE source=$s AND external_id=$id", ("$s", source), ("$id", id));
    }

    /// <summary>古い順に返す。</summary>
    public List<QueuedDownload> GetQueued()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT source, external_id, url, title, folder, error, failed_at, options FROM download_queue ORDER BY queued_at, rowid");
        using var r = cmd.ExecuteReader();
        var list = new List<QueuedDownload>();
        while (r.Read()) list.Add(new(r.GetString(0), r.GetString(1), r.GetString(2), Str(r, 3), Str(r, 4), Str(r, 5), Dto(r, 6), (DownloadOptions)r.GetInt32(7)));
        return list;
    }

    /// <summary>保存待ち・処理中の数と、取れなかった数（エラーで止まった・取得できない）。</summary>
    public (int Active, int Failed) CountDownloads()
    {
        using var c = Open();
        using var cmd = Cmd(c, """
            SELECT COUNT(*) FILTER (WHERE error IS NULL),
                   COUNT(*) FILTER (WHERE error IS NOT NULL) + (SELECT COUNT(*) FROM download_unavailable)
            FROM download_queue
            """);
        using var r = cmd.ExecuteReader();
        r.Read();
        return (r.GetInt32(0), r.GetInt32(1));
    }

    // ───────────── 再生リストの情報（タイトル・サムネイル・動画数） ─────────────

    public void SavePlaylistMeta(IEnumerable<PlaylistMeta> metas)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var m in metas)
            Exec(c, """
                INSERT INTO playlist_meta(id, title, channel, thumbnail, item_count, fetched_at) VALUES($id, $t, $ch, $th, $n, $now)
                ON CONFLICT(id) DO UPDATE SET title=excluded.title, channel=excluded.channel, thumbnail=excluded.thumbnail,
                    item_count=excluded.item_count, fetched_at=excluded.fetched_at
                """, ("$id", m.Id), ("$t", m.Title), ("$ch", m.Channel), ("$th", m.Thumbnail), ("$n", m.ItemCount), ("$now", Iso(Now)));
        tx.Commit();
    }

    public Dictionary<string, PlaylistMeta> GetPlaylistMeta()
    {
        using var c = Open();
        using var cmd = Cmd(c, "SELECT id, title, channel, thumbnail, item_count FROM playlist_meta");
        using var r = cmd.ExecuteReader();
        var map = new Dictionary<string, PlaylistMeta>(StringComparer.Ordinal);
        while (r.Read()) map[r.GetString(0)] = new(r.GetString(0), Str(r, 1), Str(r, 2), Str(r, 3), Int(r, 4));
        return map;
    }
    // ───────────── ヘルパー ─────────────

    SqliteConnection Open()
    {
        var c = new SqliteConnection(connectionString);
        c.Open();
        Exec(c, "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
        return c;
    }

    static SqliteCommand Cmd(SqliteConnection c, string sql, params (string Name, object? Value)[] ps)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in ps) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }

    /// <summary>列がなければ足す。足したら true。</summary>
    static bool EnsureColumn(SqliteConnection c, string table, string column, string type)
    {
        using var cmd = Cmd(c, $"SELECT 1 FROM pragma_table_info('{table}') WHERE name=$n", ("$n", column));
        if (cmd.ExecuteScalar() is not null) return false;
        Exec(c, $"ALTER TABLE {table} ADD COLUMN {column} {type}");
        return true;
    }

    static int Exec(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = Cmd(c, sql, ps);
        return cmd.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection c, string sql, params (string, object?)[] ps)
    {
        using var cmd = Cmd(c, sql, ps);
        var v = cmd.ExecuteScalar();
        return v is DBNull ? null : v;
    }

    static string ToDb(JobState s) => s.ToString().ToLowerInvariant();
    static string? Iso(DateTimeOffset? t) => t?.ToString("o", CultureInfo.InvariantCulture);
    static string? Str(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);
    static int? Int(SqliteDataReader r, int i) => r.IsDBNull(i) ? null : r.GetInt32(i);
    static DateTimeOffset? Dto(SqliteDataReader r, int i) =>
        r.IsDBNull(i) ? null : DateTimeOffset.Parse(r.GetString(i), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
