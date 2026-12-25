using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Data;

/// <summary>
/// DB を開き、読める所まで確かめて返す。
/// 止まった画面のスタックを読む間（<c>UiStackSampler</c>。長くて 0.2 秒ほど）は、自分のプロセスの写しが、開いてある DB の -shm もつかんでいる。
/// その間に、最後の 1 本を閉じる処理と、次に開く処理が重なると、SQLite が残っていた -shm を空にできずに「disk I/O error」になる
/// （2026-12-25 に測った。写しを取り続けながら、6 本のスレッドで 4,806 回開くうちの 682 回）。
/// 写しがなくなれば開けるので、少し待って開き直す。
/// </summary>
internal static class SqliteOpening
{
    private const int DiskError = 10;

    /// <summary>本当に読めないディスクなら、ここであきらめる。</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    /// <param name="setup">開いたらすぐ動かす PRAGMA。</param>
    public static SqliteConnection Open(string connectionString, string? setup = null)
    {
        var started = Stopwatch.GetTimestamp();
        for (var wait = 5; ; wait = Math.Min(wait * 2, 100))
        {
            var connection = new SqliteConnection(connectionString);
            try
            {
                connection.Open();
                if (setup is not null)
                    Run(connection, setup);
                Run(connection, "SELECT 1 FROM sqlite_master LIMIT 1;"); // -shm を使うのは、はじめて読むとき。setup と 1 つにつなぐと、2 つ目の文の失敗は知らされない
                return connection;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == DiskError && Stopwatch.GetElapsedTime(started) < Limit)
            {
                connection.Dispose();
                Thread.Sleep(wait);
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }
    }

    private static void Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
