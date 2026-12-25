using System.IO;
using System.IO.MemoryMappedFiles;
using MediaShelf.Data;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Tests;

/// <summary>
/// 止まった画面のスタックを読む間は、自分のプロセスの写しが DB の -shm をつかむ。その間でも、待って開ける（2026-12-25。全部のテストを同時に回すと、ときどき「disk I/O error」で落ちていた）。
/// ここでは、閉じる処理と開く処理が重なって残った -shm を、写しの代わりにこのテストがつかんでおく。
/// </summary>
public sealed class SqliteOpeningTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileTheShmIsHeld_OpeningWaits(bool isLibrary)
    {
        var path = _temp.Combine("x.db");
        Action use;
        if (isLibrary)
        {
            var database = new CatalogDatabase(path);
            database.Migrate();
            use = () => new CatalogStore(database).GetRoots();
        }
        else
        {
            var index = new IndexStore(path);
            use = () => index.GetVideoProbes();
        }

        var release = HoldShm(path);
        // 待たずに開くと、はじめて読む所で失敗する（この直しが要る理由）
        using (var plain = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            plain.Open();
            using var read = plain.CreateCommand();
            read.CommandText = "SELECT COUNT(*) FROM sqlite_master;";
            Assert.Equal(10, Assert.Throws<SqliteException>(() => read.ExecuteScalar()).SqliteErrorCode);
        }
        var opening = Task.Run(use);
        await Task.Delay(200);
        Assert.False(opening.IsCompleted);
        release();
        await opening;
    }

    /// <summary>残った -shm を作って、つかむ。返すものを呼ぶと放す。</summary>
    private static Action HoldShm(string path)
    {
        File.WriteAllBytes(path + "-shm", new byte[32768]);
        var file = MemoryMappedFile.CreateFromFile(new FileStream(path + "-shm", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete),
            null, 0, MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: false);
        var view = file.CreateViewAccessor();
        return () =>
        {
            view.Dispose();
            file.Dispose();
        };
    }
}
