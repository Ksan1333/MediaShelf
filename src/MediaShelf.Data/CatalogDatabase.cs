using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>
/// カタログ DB（SQLite, WAL）。スキーマは PRAGMA user_version で管理し、
/// 既存 DB を移行する前にファイルを複製して残す（§5.15）。
/// </summary>
public sealed class CatalogDatabase
{
    private readonly string _connectionString;
    private readonly IReadOnlyList<string> _migrations;

    public CatalogDatabase(string databasePath) : this(databasePath, Schema.Migrations)
    {
    }

    internal CatalogDatabase(string databasePath, IReadOnlyList<string> migrations)
    {
        DatabasePath = Path.GetFullPath(databasePath);
        _migrations = migrations;
        // プールしない（テストや移行時にファイルを確実に解放するため）
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Pooling = false,
            ForeignKeys = true,
        }.ToString();
    }

    public string DatabasePath { get; }

    public int SchemaVersion => _migrations.Count;

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        // 2026-11-12 ユーザー希望「全体的に動作を軽量化」: ファイルをメモリに写して読む（1.7 GB の DB で、索引で引く読み出しが 5〜7 倍速くなった。
        // 読むたびの OS の呼び出しがなくなるため）。DB はいつも C: の作業用の場所にあるので、ドライブが外れて読めなくなることはない
        Execute(connection, "PRAGMA busy_timeout = 5000; PRAGMA mmap_size = 2147418112;");
        return connection;
    }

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
    /// </summary>
    public void Migrate()
    {
        using var mutex = new Mutex(false, MigrationMutexName(DatabasePath));
        try
        {
            mutex.WaitOne();
        }
        catch (AbandonedMutexException)
        {
            // 前のプロセスが移す途中で終わった。移す処理はトランザクションごとなので、そのまま続ける
        }
        try
        {
            MigrateCore();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    /// <summary>DB のパスごとの名前（大文字小文字を区別しない）。テストのように別の DB を同時に移すときは待たない。</summary>
    internal static string MigrationMutexName(string databasePath)
    {
        var key = Path.GetFullPath(databasePath).ToUpperInvariant();
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32];
        return @"Local\MediaShelf.Migrate." + hash;
    }

    private void MigrateCore()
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
                Execute(connection, "PRAGMA wal_checkpoint(TRUNCATE);");
        }

        var backedUp = existed && current > 0 && current < _migrations.Count;
        if (backedUp)
            BackupBeforeMigration(current);

        using (var connection = Open())
        {
            Execute(connection, "PRAGMA journal_mode = WAL;");
            for (var version = current; version < _migrations.Count; version++)
            {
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

    private void BackupBeforeMigration(int version)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        Directory.CreateDirectory(MigrationBackupDirectory);
        var backup = Path.Combine(MigrationBackupDirectory, $"{Path.GetFileName(DatabasePath)}.v{version}.{stamp}.bak");
        File.Copy(DatabasePath, backup, overwrite: false);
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
