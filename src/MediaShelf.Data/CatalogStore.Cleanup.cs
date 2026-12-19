using MediaShelf.Core.Model;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>
/// 見つからない作品の記録の数。Marked はそのうち、お気に入り・自分で付けたタグ・続きの位置など、手で付けた情報のあるもの。
/// Works は、ある作品も合わせた記録の数（消したときに減る大きさの見積もりに使う）。
/// </summary>
public sealed record MissingRecords(int Total, int Marked, int Works);

/// <summary>DB のファイルの大きさと、その中の使っていない分（バイト）。</summary>
public sealed record DatabaseSize(long Total, long Free)
{
    public long Used => Total - Free;
}

// データの掃除（2026-12-15）。
// 作品のファイルがなくなっても、記録は「見つからない」として残す（ファイルが元の場所に戻ったとき、前のタグなどを引き継ぐため）。
// フォルダーを大きく入れ替えると、この記録だけがたまっていく（持ち主の DB では 51 万件のうち 30 万件）。一覧には出ないが、走査と起動のときに読む表が大きくなる。
// SQLite は消した分の場所を使い回すだけで、ファイルは小さくならない。小さくするのは CompactDatabase。
public sealed partial class CatalogStore
{
    /// <summary>進み具合の 1 刻みで消す作品の数（この間は中止を見ない）。</summary>
    private const int CleanupPart = 10_000;

    /// <summary>
    /// スマホから見るサーバーが、初めて使うときに足す表（LibraryShelf。続きからの「読み終えた」と、シリーズの手直し）のうち、この DB にあるもの。
    /// どちらも作品の ID だけを持ち、作品を消しても一緒には消えない。
    /// </summary>
    private static List<string> RemoteTables(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = Command(connection, transaction, "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN ('remote_progress', 'remote_series');");
        using var reader = command.ExecuteReader();
        var tables = new List<string>();
        while (reader.Read())
            tables.Add(reader.GetString(0));
        return tables;
    }

    /// <summary>作品 w に、手で付けた情報がある（SQL の条件）。</summary>
    private static string HasManualInfo(IEnumerable<string> remoteTables) => $"""
        (w.favorite <> 0 OR w.rating <> 0 OR w.color_label IS NOT NULL OR w.age_rating <> 'unrated'
            {string.Concat(remoteTables.Select(t => $"OR EXISTS (SELECT 1 FROM {t} WHERE work_id = w.id) "))}
            OR EXISTS (SELECT 1 FROM field_locks WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM work_facts WHERE work_id = w.id AND pattern = 'manual')
            OR EXISTS (SELECT 1 FROM collection_items WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM work_progress WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM bookmarks WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM play_time WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM play_settings WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM game_settings WHERE work_id = w.id)
            OR EXISTS (SELECT 1 FROM work_tags wt JOIN tags t ON t.id = wt.tag_id WHERE wt.work_id = w.id
                AND NOT EXISTS (SELECT 1 FROM auto_tags au WHERE au.work_id = w.id
                    AND (au.tag_key = t.name_key OR au.tag_key IN (SELECT alias_key FROM tag_aliases WHERE tag_id = t.id)))
                AND NOT EXISTS (SELECT 1 FROM ai_tags ai WHERE ai.work_id = w.id AND ai.tag_key = t.name_key AND ai.added = 1)))
        """;

    /// <summary>見つからない作品の記録を数える。except は数えない作品（ごみ箱へ移して、まだ「元に戻す」で戻せるもの）。</summary>
    public MissingRecords CountMissingWorks(IReadOnlyCollection<string>? except = null)
    {
        using var connection = database.Open();
        using var command = Command(connection, null, $"""
            SELECT COUNT(*), IFNULL(SUM({HasManualInfo(RemoteTables(connection, null))}), 0), (SELECT COUNT(*) FROM works) FROM works w
            WHERE w.availability = 'missing' AND w.id NOT IN (SELECT value FROM json_each($except));
            """);
        command.Parameters.AddWithValue("$except", System.Text.Json.JsonSerializer.Serialize(except ?? []));
        using var reader = command.ExecuteReader();
        reader.Read();
        return new MissingRecords(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));
    }

    /// <summary>
    /// 見つからない作品の記録を消す。includeMarked が false なら、手で付けた情報のあるものは残す。消した数を返す。
    /// 1 つのトランザクションで行う: 中止したら何も消えない。1,000 件ずつ確定していくと、同じページを何百回も書き直して遅い
    /// （持ち主の DB の写しの 30 万件で 231 秒・書き込み 30GB 以上。表ごとに ID の順で消して 1 回で確定すると、その数分の 1）。
    /// </summary>
    public int RemoveMissingWorks(bool includeMarked, IReadOnlyCollection<string>? except = null,
        IProgress<(int Done, int Total)>? progress = null, CancellationToken cancellationToken = default)
    {
        using var connection = database.Open();
        using (var cache = Command(connection, null, "PRAGMA cache_size = -400000;")) // 変えたページをまとめて持つ（400MB まで。閉じると返す）
            cache.ExecuteNonQuery();
        using var transaction = connection.BeginTransaction();
        var remote = RemoteTables(connection, transaction);
        int total;
        using (var pick = Command(connection, transaction, $"""
            CREATE TEMP TABLE cleanup_works (number INTEGER PRIMARY KEY, id TEXT NOT NULL);
            CREATE TEMP TABLE cleanup_assets (number INTEGER PRIMARY KEY, id TEXT NOT NULL);
            INSERT INTO cleanup_works (id)
                SELECT w.id FROM works w
                WHERE w.availability = 'missing' AND w.id NOT IN (SELECT value FROM json_each($except))
                  AND ($marked = 1 OR NOT {HasManualInfo(remote)})
                ORDER BY w.id;
            INSERT INTO cleanup_assets (id)
                SELECT DISTINCT asset_id FROM work_assets WHERE work_id IN (SELECT id FROM cleanup_works) ORDER BY asset_id;
            SELECT COUNT(*) FROM cleanup_works;
            """))
        {
            pick.Parameters.AddWithValue("$except", System.Text.Json.JsonSerializer.Serialize(except ?? []));
            pick.Parameters.AddWithValue("$marked", includeMarked ? 1 : 0);
            total = Convert.ToInt32(pick.ExecuteScalar());
        }
        int assets;
        using (var count = Command(connection, transaction, "SELECT COUNT(*) FROM cleanup_assets;"))
            assets = Convert.ToInt32(count.ExecuteScalar());

        // 行の多い表と、作品と一緒に消えない表を先に消す（残りの小さい表は、作品を消すときに一緒に消える: ON DELETE CASCADE）
        (string Sql, int Count)[] steps =
        [
            .. new[] { "ai_tags", "work_tags", "work_assets", "name_history" }.Concat(remote)
                .Select(table => ($"DELETE FROM {table} WHERE work_id IN ({Part("works")});", total)),
            ($"DELETE FROM works WHERE id IN ({Part("works")});", total),
            ($"DELETE FROM assets WHERE id IN ({Part("assets")}) AND NOT EXISTS (SELECT 1 FROM work_assets WHERE asset_id = assets.id);", assets),
        ];
        var (done, all) = (0, steps.Sum(s => Parts(s.Count)));
        foreach (var (sql, count) in steps)
        {
            using var remove = Command(connection, transaction, sql);
            var pFrom = remove.Parameters.Add("$from", SqliteType.Integer);
            var pTo = remove.Parameters.Add("$to", SqliteType.Integer);
            for (var part = 0; part < Parts(count); part++)
            {
                cancellationToken.ThrowIfCancellationRequested(); // 確定していないので、何も消えない
                (pFrom.Value, pTo.Value) = (part * CleanupPart + 1, (part + 1) * CleanupPart);
                remove.ExecuteNonQuery();
                progress?.Report((++done, all));
            }
        }
        // どの作品のものでもない、見つからないファイルの記録
        using (var orphans = Command(connection, transaction,
            "DELETE FROM assets WHERE availability = 'missing' AND NOT EXISTS (SELECT 1 FROM work_assets WHERE asset_id = assets.id);"))
            orphans.ExecuteNonQuery();
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        return total;

        static string Part(string table) => $"SELECT id FROM cleanup_{table} WHERE number BETWEEN $from AND $to";
        static int Parts(int count) => (count + CleanupPart - 1) / CleanupPart;
    }

    /// <summary>サムネイルを使う作品（見つからない作品を除く。登録を止めているフォルダーの作品も含む）の、キャッシュの名前を決める値。</summary>
    public IReadOnlyList<(string Id, string? Path, ThumbnailMode Mode, DateTime UpdatedAt)> ReadThumbnailSources()
    {
        using var connection = database.Open();
        using var command = Command(connection, null,
            "SELECT id, thumb_path, thumb_mode, updated_at FROM works WHERE availability <> 'missing' AND thumb_mode <> 'none' AND thumb_path IS NOT NULL;");
        using var reader = command.ExecuteReader();
        var list = new List<(string, string?, ThumbnailMode, DateTime)>();
        while (reader.Read())
            list.Add((reader.GetString(0), reader.GetString(1), EnumText.Parse<ThumbnailMode>(reader.GetString(2)), ParseUtc(reader.GetString(3))));
        return list;
    }

    public DatabaseSize GetDatabaseSize()
    {
        using var connection = database.Open();
        long Read(string pragma)
        {
            using var command = Command(connection, null, $"PRAGMA {pragma};");
            return Convert.ToInt64(command.ExecuteScalar());
        }
        var page = Read("page_size");
        return new DatabaseSize(Read("page_count") * page, Read("freelist_count") * page);
    }

    /// <summary>
    /// DB を詰めて、中の使っていない分をディスクに返す（VACUUM。大きさに応じて数十秒〜数分）。その間、ほかの書き込みは待つ（読むのは待たない）。
    /// 途中で止めても・落ちても、DB は始める前のまま。空きが足りなければ始めずに IOException。
    /// </summary>
    public void CompactDatabase(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureRoomToCompact(GetDatabaseSize().Used);
        using var connection = database.Open();
        using (cancellationToken.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle)))
        using (var vacuum = Command(connection, null, "VACUUM;"))
        {
            vacuum.CommandTimeout = 120; // ほかの書き込みが終わるのを待つ長さ（詰めている時間は数えない）
            try
            {
                vacuum.ExecuteNonQuery();
            }
            catch (SqliteException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }
        try
        {
            ShrinkFile(connection);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            // ほかの書き込みが続いていて待ちきれなかった（SQLITE_BUSY・SQLITE_LOCKED）。詰め終えているので、失敗にはしない
        }
    }

    /// <summary>ファイルを短くできるまで待つ上限。</summary>
    private static readonly TimeSpan ShrinkLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 詰めた中身は書きかけの記録（WAL）に入っているので、DB のファイルへ写して短くする。
    /// ほかのつなぎが読んでいる間は写しきれない。ほかのプログラム（ウイルス対策の検査など）がファイルをメモリに写している間は、
    /// SQLite は短くするところだけを黙って飛ばす。どちらも、少し待ってやり直す。
    /// 上限まで待ってもだめなら、そのままにする（中身は無事で、ふだんの書き込みのあとに写すとき短くなる）。
    /// </summary>
    private void ShrinkFile(SqliteConnection connection)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (true)
        {
            using (var checkpoint = Command(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);"))
                checkpoint.ExecuteNonQuery();
            long Read(string pragma)
            {
                using var command = Command(connection, null, $"PRAGMA {pragma};");
                return Convert.ToInt64(command.ExecuteScalar());
            }
            if (new FileInfo(database.DatabasePath).Length <= Read("page_count") * Read("page_size")
                || System.Diagnostics.Stopwatch.GetElapsedTime(started) > ShrinkLimit)
                return;
            Thread.Sleep(250);
            // 写すものがないと、短くするところも行われない。同じ値を書いて、写すものを 1 ページだけ作る
            using var transaction = connection.BeginTransaction();
            using var read = Command(connection, transaction, "PRAGMA user_version;");
            using var write = Command(connection, transaction, $"PRAGMA user_version = {Convert.ToInt32(read.ExecuteScalar())};");
            write.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    /// <summary>詰めるには、新しい中身を一時ファイルと書きかけの記録に 1 回ずつ書く空きが要る。</summary>
    private void EnsureRoomToCompact(long used)
    {
        var temp = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
        var data = Path.GetPathRoot(database.DatabasePath)!;
        foreach (var drive in new[] { temp, data }.GroupBy(d => d, StringComparer.OrdinalIgnoreCase))
        {
            var need = used * drive.Count() + (200L << 20);
            long free;
            try
            {
                free = new DriveInfo(drive.Key).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
            {
                continue; // 空きの分からない場所（ネットワークなど）は、SQLite に任せる
            }
            if (free < need)
                throw new IOException($"{drive.Key} の空きが足りません（詰めるのに {need / (double)(1L << 30):0.0} GB 要り、今は {free / (double)(1L << 30):0.0} GB です）");
        }
    }
}
