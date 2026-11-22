using System.Data;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>
/// カタログ DB（SQLite, WAL）。スキーマは PRAGMA user_version で管理し、
/// 既存 DB を移行する前にファイルを複製して残す（§5.15）。
/// </summary>
public sealed class CatalogDatabase
{
    private string? _connectionString;
    private readonly IReadOnlyList<string> _migrations;

    public CatalogDatabase(string databasePath) : this(databasePath, Schema.Migrations)
    {
    }

    internal CatalogDatabase(string databasePath, IReadOnlyList<string> migrations)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _migrations = migrations;
    }

    public string DatabasePath { get; }

    public int SchemaVersion => _migrations.Count;

    /// <summary>
    /// 書き込みが使用中のとき、1 回の書き込みで待つ長さ（秒。既定 30）。テストでは短くする（使用中のまま待ちきれない場合を試す。2026-11-22）。
    /// </summary>
    internal int BusyWaitSeconds { get; init; } = 30;

    // プールしない（テストや移行時にファイルを確実に解放するため）
    private string ConnectionString => _connectionString ??= new SqliteConnectionStringBuilder
    {
        DataSource = DatabasePath,
        Pooling = false,
        ForeignKeys = true,
        DefaultTimeout = BusyWaitSeconds,
    }.ToString();

    /// <param name="caller">開いた処理の名前（「DB が使用中」で書けなかったとき、開いたままの処理として crash.log に出す）。</param>
    public SqliteConnection Open([CallerMemberName] string caller = "")
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        try
        {
            // 2026-11-12 ユーザー希望「全体的に動作を軽量化」: ファイルをメモリに写して読む（1.7 GB の DB で、索引で引く読み出しが 5〜7 倍速くなった。
            // 読むたびの OS の呼び出しがなくなるため）。DB はいつも C: の作業用の場所にあるので、ドライブが外れて読めなくなることはない
            // 2026-11-19: 256MB に抑えることを試したが、自分のライブラリの写しで作品の一覧の読み出しが 1.8 秒 → 6.1 秒と遅くなったのでやめた。
            // 写したページは OS がいつでも捨てられるファイルのキャッシュで、プライベートのメモリは増えない（ワーキングセットに数えられるだけ）
            Execute(connection, $"PRAGMA busy_timeout = {Math.Min(5000, BusyWaitSeconds * 500)}; PRAGMA mmap_size = {MmapSize};");
        }
        catch
        {
            connection.Dispose();
            throw;
        }
        Track(connection, caller);
        return connection;
    }

    /// <summary>
    /// 開いている DB のつなぎ（2026-11-22）。「DB が使用中」で書けなかったとき、このアプリの中でどの処理が開いたままかを crash.log に残すため
    /// （2026-11-21 22:17〜22:46 に、重複のごみ箱の DB の更新が 13 分以上ずっと使用中で失敗していたが、何が使っていたかは分からなかった）。
    /// </summary>
    /// 弱い参照で持つ（閉じ忘れたつなぎを、この記録のせいで残し続けない）。
    private readonly ConditionalWeakTable<SqliteConnection, OpenedConnection> _opened = new();

    private sealed record OpenedConnection(string Caller, int ThreadId, long Timestamp);

    private void Track(SqliteConnection connection, string caller)
    {
        _opened.AddOrUpdate(connection, new OpenedConnection(caller, Environment.CurrentManagedThreadId, Stopwatch.GetTimestamp()));
        connection.StateChange += (_, e) =>
        {
            if (e.CurrentState == ConnectionState.Closed)
                _opened.Remove(connection);
        };
    }

    /// <summary>
    /// minAge より長く開いているつなぎ（長く開いている順。「ApplyAiTags（スレッド 12・35.2 秒）」）。呼んだスレッドで開いたものには「この処理」と添える
    /// （使用中で待っている側のつなぎと、握っている側を見分けるため）。
    /// </summary>
    public IReadOnlyList<string> DescribeOpenConnections(TimeSpan minAge)
    {
        var now = Stopwatch.GetTimestamp();
        var thread = Environment.CurrentManagedThreadId;
        return _opened.Select(pair => pair.Value)
            .Select(o => (o.Caller, o.ThreadId, Age: Stopwatch.GetElapsedTime(o.Timestamp, now)))
            .Where(o => o.Age >= minAge)
            .OrderByDescending(o => o.Age)
            .Select(o => $"{o.Caller}（スレッド {o.ThreadId}{(o.ThreadId == thread ? "・この処理" : "")}・{o.Age.TotalSeconds:0.0} 秒）")
            .ToList();
    }

    /// <summary>DB をメモリに写す大きさの上限（約 2GB）。</summary>
    internal static long MmapSize { get; set; } = 2147418112; // 変えるのは速さを比べるテストだけ

    /// <summary>
    /// 別の場所の DB を、WAL の中身も含めた一貫した状態で destination に複製する（元は読み取り専用で開き、変えない）。
    /// destination が既にあるか、元がなければ何もせず false。
    /// </summary>
    public static bool CopyDatabase(string source, string destination)
    {
        if (File.Exists(destination) || !File.Exists(source))
            return false;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        var temp = destination + ".copying";
        File.Delete(temp);
        using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
        using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false }.ToString()))
        {
            from.Open();
            to.Open();
            from.BackupDatabase(to);
        }
        File.Move(temp, destination);
        return true;
    }

    /// <summary>
    /// 移す前の複製（library.db.v{版}.{日時}.bak）の置き場。null ならデータベースと同じフォルダー。
    /// アプリでは KsanHub のバックアップの保存先の mediashelf\app-backups にする（データの場所に 600MB 級の複製をためない）。
    /// </summary>
    public string? BackupDirectory { get; init; }

    private string MigrationBackupDirectory => BackupDirectory ?? Path.GetDirectoryName(DatabasePath)!;

    /// <summary>
    /// 2026-11-15 ユーザー指摘「MediaShelf が立ち上がらない」: 版を上げる最初の起動は 1.7GB の複製に時間がかかり、画面が出ないうちにもう一度起動すると、
    /// 2 つ目が移している途中の DB に書こうとして「attempt to write a readonly database」で落ちていた。
    /// 同じ DB を移すのは 1 つずつにする（2 つ目は 1 つ目が終わるのを待ち、版が上がっていればそのまま使う）。
    /// 2026-11-22 ユーザー指摘「なんか起動しないんだけど」: 版を上げる前の複製（2.1GB をバックアップの保存先の E: へ 4 分半）の間、画面に何も出ていなかった。
    /// 進み具合を <paramref name="progress"/> に知らせる（既にある DB の版を上げるときと、ほかの MediaShelf を待つときだけ。呼んだスレッドで知らせる）。
    /// 中止（<paramref name="cancel"/>）は、待っている間と複製を取っている間だけ受け付け、DB は変えずに OperationCanceledException を投げる。
    /// 複製を取り終えたあとは最後まで移す。
    /// </summary>
    public void Migrate(IProgress<MigrationProgress>? progress = null, CancellationToken cancel = default)
    {
        using var mutex = new Mutex(false, MigrationMutexName(DatabasePath));
        if (!TakeMutex(mutex, TimeSpan.Zero, cancel))
        {
            progress?.Report(new MigrationProgress(MigrationStage.Waiting) { ToVersion = _migrations.Count });
            TakeMutex(mutex, Timeout.InfiniteTimeSpan, cancel);
        }
        try
        {
            MigrateCore(progress, cancel);
            EnsureWorksChangeTracking();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>移す処理のミューテックスを wait まで待って取る。取れたら true。待っている間に中止されたら OperationCanceledException。</summary>
    private static bool TakeMutex(Mutex mutex, TimeSpan wait, CancellationToken cancel)
    {
        try
        {
            var taken = cancel.CanBeCanceled
                ? WaitHandle.WaitAny([mutex, cancel.WaitHandle], wait) == 0 // 両方そろったときは 0（ミューテックスを取った）が返る
                : mutex.WaitOne(wait);
            if (!taken)
                cancel.ThrowIfCancellationRequested();
            return taken;
        }
        catch (AbandonedMutexException)
        {
            // 前のプロセスが移す途中で終わった（ミューテックスはこちらが取った）。移す処理はトランザクションごとなので、そのまま続ける
            return true;
        }
    }

    // ---- 作品の一覧が変わったかの印（2026-11-19）----
    // 起動のたびに 28 万件を DB から読み直してキャッシュと比べていた（9 秒・数百 MB）。
    // 作品の一覧（CatalogStore.ListWorks）が読む表に書き込みがあったら、ms_meta の works_token を消す（NULL にする）トリガーを置く。
    // 一覧を DB から読むときに印（ランダムな文字列）を付け、キャッシュにも同じ印を書く。次の起動で印が同じなら、そのあと書き込みはないので読み直さない。
    // トリガーは DB の中にあるので、このアプリのどの書き込みでも、前の版のアプリやほかのツールの書き込みでも消える。
    // 移行（スキーマの版）にしないのは、版を上げると 1.7GB の複製を作るため。開くたびに確かめ、足りなければ作り直して印を消す。

    /// <summary>作品の一覧（ListWorks）が読む表。ListWorks で読む表を増やしたら、ここにも足す（足すと次の起動で印が消え、一度だけ読み直す）。</summary>
    internal static readonly string[] WorksTrackedTables =
        ["works", "work_facts", "tags", "work_tags", "field_locks", "name_history", "play_time", "ai_tags", "library_roots"];

    internal const string WorksChangeTriggerPrefix = "ms_works_changed_v1_";

    private static readonly string[] TriggerEvents = ["insert", "update", "delete"];

    /// <summary>作品の一覧の変更の印を消すトリガーを、なければ作る（作ったときは印を消す）。</summary>
    private void EnsureWorksChangeTracking()
    {
        using var connection = Open();
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var triggers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT type, name FROM sqlite_master WHERE type IN ('table', 'trigger');";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                (reader.GetString(0) == "table" ? tables : triggers).Add(reader.GetString(1));
        }
        var expected = WorksTrackedTables.Where(tables.Contains)
            .SelectMany(table => TriggerEvents.Select(e => (Table: table, Event: e, Name: $"{WorksChangeTriggerPrefix}{table}_{e}")))
            .ToList();
        var existing = triggers.Where(t => t.StartsWith("ms_works_changed_", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (tables.Contains("ms_meta") && existing.SetEquals(expected.Select(t => t.Name)))
            return;
        using var transaction = connection.BeginTransaction();
        Execute(connection, "CREATE TABLE IF NOT EXISTS ms_meta (key TEXT PRIMARY KEY, value TEXT);", transaction);
        foreach (var name in existing)
            Execute(connection, $"DROP TRIGGER IF EXISTS \"{name}\";", transaction);
        foreach (var (table, e, name) in expected)
        {
            // 最初の 1 行で消したあとは、印を見るだけで書かない（取り込みなどで多くの行を書いても重くならない）
            Execute(connection, $"""
                CREATE TRIGGER "{name}" AFTER {e.ToUpperInvariant()} ON "{table}"
                BEGIN
                    UPDATE ms_meta SET value = NULL WHERE key = 'works_token' AND value IS NOT NULL;
                END;
                """, transaction);
        }
        Execute(connection, "INSERT INTO ms_meta (key, value) VALUES ('works_token', NULL) ON CONFLICT (key) DO UPDATE SET value = NULL;", transaction);
        transaction.Commit();
    }

    /// <summary>今の作品の一覧の印（前に印を付けたあと書き込みがあった・印がなければ null）。</summary>
    public string? GetWorksToken()
    {
        try
        {
            using var connection = Open();
            return Scalar(connection, "SELECT value FROM ms_meta WHERE key = 'works_token';") as string;
        }
        catch (SqliteException)
        {
            return null; // 印の表がない（移行していない DB）
        }
    }

    /// <summary>
    /// 作品の一覧を DB から読む前に呼ぶ: 印を返す（なければ新しく付ける）。このあとの書き込みで印は消えるので、
    /// これを呼んでから読んだ一覧は、同じ印が DB に残っている限り DB と同じ。付けられなければ null（キャッシュを信じない）。
    /// 印がすでにあれば書かない（読むだけの起動で DB を書き換えない）。
    /// </summary>
    public string? BeginWorksSnapshot()
    {
        try
        {
            using var connection = Open();
            if (Scalar(connection, "SELECT value FROM ms_meta WHERE key = 'works_token';") is string token)
                return token;
            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO ms_meta (key, value) VALUES ('works_token', $token)
                ON CONFLICT (key) DO UPDATE SET value = IFNULL(value, excluded.value)
                RETURNING value;
                """;
            command.Parameters.AddWithValue("$token", Guid.NewGuid().ToString("N"));
            var result = command.ExecuteScalar() as string;
            transaction.Commit();
            return result;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>DB のパスごとの名前（大文字小文字を区別しない）。テストのように別の DB を同時に移すときは待たない。</summary>
    internal static string MigrationMutexName(string databasePath)
    {
        var key = Path.GetFullPath(databasePath).ToUpperInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32];
        return @"Local\MediaShelf.Migrate." + hash;
    }

    private void MigrateCore(IProgress<MigrationProgress>? progress, CancellationToken cancel)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        MoveOldMigrationBackups();
        var existed = File.Exists(DatabasePath);

        int current;
        using (var connection = Open())
        {
            current = Convert.ToInt32(Scalar(connection, "PRAGMA user_version;"));
            if (current > _migrations.Count)
                throw new InvalidOperationException($"DB のスキーマ版 {current} はこのアプリ（{_migrations.Count}）より新しい");
            if (current == _migrations.Count)
                return;
            if (existed && current > 0)
            {
                // 既にある DB の版を上げる: ここから進み具合を知らせる（WAL を DB に書き戻すのも、複製を取る準備に数える）
                progress?.Report(new MigrationProgress(MigrationStage.BackingUp)
                    { FromVersion = current, ToVersion = _migrations.Count, BackupDirectory = MigrationBackupDirectory });
                Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
            }
        }

        var backedUp = existed && current > 0 && current < _migrations.Count;
        if (backedUp)
            BackupBeforeMigration(current, progress, cancel);

        using (var connection = Open())
        {
            Execute(connection, "PRAGMA journal_mode = WAL;");
            for (var version = current; version < _migrations.Count; version++)
            {
                if (backedUp)
                    progress?.Report(new MigrationProgress(MigrationStage.Upgrading, version - current, _migrations.Count - current)
                        { FromVersion = current, ToVersion = _migrations.Count });
                using var transaction = connection.BeginTransaction();
                Execute(connection, _migrations[version], transaction);
                Execute(connection, $"PRAGMA user_version = {version + 1};", transaction);
                transaction.Commit();
            }
        }

        if (backedUp)
            PruneMigrationBackups(MigrationBackupDirectory, Path.GetFileName(DatabasePath), KeepMigrationBackups);
    }

    /// <summary>置き場を変えたとき、データベースの横にある前の複製を新しい置き場へ移す（移せないものはそのまま）。</summary>
    private void MoveOldMigrationBackups()
    {
        if (BackupDirectory is null) return;
        var dir = Path.GetDirectoryName(DatabasePath)!;
        if (string.Equals(Path.GetFullPath(BackupDirectory).TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return;
        var prefix = Path.GetFileName(DatabasePath) + ".v";
        string[] olds;
        try { olds = Directory.GetFiles(dir, prefix + "*.bak"); }
        catch (IOException) { return; }
        foreach (var path in olds.Where(p => MigrationBackupKey(Path.GetFileName(p), prefix) is not null))
        {
            try
            {
                Directory.CreateDirectory(BackupDirectory);
                var to = Path.Combine(BackupDirectory, Path.GetFileName(path));
                if (!File.Exists(to)) File.Move(path, to);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>移す前の複製（library.db.v{版}.{日時}.bak）を残す数。移すたびに丸ごと複製するので、古いものは消す（2026-11-10。25 個・4.9GB たまっていた）。</summary>
    public const int KeepMigrationBackups = 2;

    /// <summary>移す前の複製のうち、新しいもの <paramref name="keep"/> 個だけを残して消す。消せないものはそのまま。</summary>
    internal static void PruneMigrationBackups(string dir, string databaseFileName, int keep)
    {
        var prefix = databaseFileName + ".v";
        var backups = Directory.GetFiles(dir, prefix + "*.bak")
            .Select(path => (path, key: MigrationBackupKey(Path.GetFileName(path), prefix)))
            .Where(b => b.key is not null)
            .OrderByDescending(b => b.key!.Value.Stamp, StringComparer.Ordinal)
            .ThenByDescending(b => b.key!.Value.Version)
            .Skip(keep);
        foreach (var (path, _) in backups)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>「library.db.v29.20261110023855.bak」から版と日時を取り出す。形が違えば null（手で置いたものは消さない）。</summary>
    private static (int Version, string Stamp)? MigrationBackupKey(string name, string prefix)
    {
        var parts = name[prefix.Length..^".bak".Length].Split(".");
        return parts.Length == 2 && int.TryParse(parts[0], out var version) && parts[1].Length == 14 && parts[1].All(char.IsAsciiDigit)
            ? (version, parts[1]) : null;
    }

    /// <summary>写している途中の複製の名前の後ろに付ける文字（写し終えたら外す）。</summary>
    internal const string CopyingSuffix = ".copying";

    /// <summary>複製を写すとき 1 回に読み書きする大きさ。</summary>
    private const int BackupChunkBytes = 4 << 20;

    /// <summary>
    /// 移す前に DB を丸ごと複製する（library.db.v{版}.{日時}.bak）。
    /// 2026-11-22: 進み具合を知らせ、途中で中止できるように自分で写す（前は File.Copy で、置き場が USB の HDD だと 2.1GB に 4 分半かかる間、何も分からなかった）。
    /// 一時の名前（.copying）で写し終えてから名前を付けるので、途中で止まっても半端な複製が .bak として残らない
    /// （前の起動が写す途中で終わって残った .copying は、ここで消す。同じ DB を移すのは 1 つずつなので、ほかに写している人はいない）。
    /// </summary>
    private void BackupBeforeMigration(int version, IProgress<MigrationProgress>? progress, CancellationToken cancel)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var directory = MigrationBackupDirectory;
        Directory.CreateDirectory(directory);
        var name = Path.GetFileName(DatabasePath);
        foreach (var stale in Directory.GetFiles(directory, $"{name}.v*.bak{CopyingSuffix}"))
        {
            try { File.Delete(stale); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        var backup = Path.Combine(directory, $"{name}.v{version}.{stamp}.bak");
        var copying = backup + CopyingSuffix;
        try
        {
            using (var from = new FileStream(DatabasePath, FileMode.Open, FileAccess.Read, FileShare.Read, 0, FileOptions.SequentialScan))
            using (var to = new FileStream(copying, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0))
            {
                var total = from.Length;
                var buffer = new byte[BackupChunkBytes];
                long done = 0;
                Report();
                int read;
                while ((read = from.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    to.Write(buffer, 0, read);
                    done += read;
                    Report();
                }

                void Report() => progress?.Report(new MigrationProgress(MigrationStage.BackingUp, done, total)
                    { FromVersion = version, ToVersion = _migrations.Count, BackupDirectory = directory });
            }
            cancel.ThrowIfCancellationRequested();
            File.Move(copying, backup);
        }
        catch
        {
            // 中止した・写せなかった: 半端な複製を残さない（DB はまだ変えていない）
            try { File.Delete(copying); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal static void Execute(SqliteConnection connection, string sql, SqliteTransaction? transaction = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal static object? Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }
}
