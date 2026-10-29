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
        Execute(connection, "PRAGMA busy_timeout = 5000;");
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

    public void Migrate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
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

        if (existed && current > 0)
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
    }

    private void BackupBeforeMigration(int version)
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        var backup = $"{DatabasePath}.v{version}.{stamp}.bak";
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
