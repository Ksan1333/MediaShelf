using System.IO;
using MediaShelf.App.Services;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Tests;

/// <summary>
/// データを SSD と HDD の両方に置く（2026-11-12）。.ksanhub 側（HDD）を作業用（SSD）へ写して使い、終わるたびに書き戻す。
/// </summary>
public sealed class DataMirrorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private string Hdd => _temp.Combine("hdd", "MediaShelf");
    private string Ssd => _temp.Combine("ssd", "MediaShelf");

    // 入れてある MediaShelf の書き戻し（本物のミューテックス）に左右されないように、テストだけの名前にする
    public DataMirrorTests() => DataMirror.MutexName = @"Local\MediaShelf.DataMirror.Tests." + Guid.NewGuid().ToString("N");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static SqliteConnection Open(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Execute(string db, string sql)
    {
        using var connection = Open(db);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Count(string db)
    {
        using var connection = Open(db);
        using var command = connection.CreateCommand();
        command.CommandText = "select count(*) from works";
        return (long)command.ExecuteScalar()!;
    }

    private void CreateHdd()
    {
        Directory.CreateDirectory(Hdd);
        Execute(Path.Combine(Hdd, "library.db"), "create table works(id integer primary key, title text); insert into works(title) values ('作品A');");
        _temp.WriteFile(Path.Combine("hdd", "MediaShelf", "thumbs", "a.jpg"), "a");
        _temp.WriteFile(Path.Combine("hdd", "MediaShelf", "settings.json"), "{}");
        _temp.WriteFile(Path.Combine("hdd", "MediaShelf", "webview", "collect", "EBWebView", "Default", "Cache", "data_0"), "cache");
        _temp.WriteFile(Path.Combine("hdd", "MediaShelf", "webview", "collect", "EBWebView", "Default", "Cookies"), "login");
    }

    [Fact]
    public void FastDirectory_OnlyWhenTheDataIsOnAnotherDrive()
    {
        Assert.Null(DataMirror.FastDirectory(@"C:\Users\x\.ksanhub\MediaShelf", @"C:\Users\x\AppData\Local"));
        Assert.Equal(@"C:\Users\x\AppData\Local\ksanhub-ssd\MediaShelf",
            DataMirror.FastDirectory(@"Z:\.ksanhub\MediaShelf", @"C:\Users\x\AppData\Local"));
    }

    [Fact]
    public void RealPath_FollowsAJunction()
    {
        // .ksanhub を移すと、%USERPROFILE%\.ksanhub は移した先へのジャンクションになる
        var target = Directory.CreateDirectory(_temp.Combine("moved", ".ksanhub")).FullName;
        var link = _temp.Combine(".ksanhub");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            mklink.WaitForExit();

        try
        {
            Assert.Equal(Path.Combine(target, "MediaShelf"), DataMirror.RealPath(Path.Combine(link, "MediaShelf")));
        }
        finally
        {
            Directory.Delete(link); // ジャンクションだけを消す（一時フォルダーを消すときに中をたどらないように）
        }
    }

    [Fact]
    public void Prepare_CopiesOnce_ThenUsesTheSsdCopy()
    {
        CreateHdd();
        var reports = new List<(long, long)>();

        var first = DataMirror.Prepare(Hdd, Ssd, progress: new SyncProgress(reports.Add));

        Assert.Equal(new DataPlacement(Ssd, Hdd, Seeded: true), first);
        Assert.Equal(1, Count(Path.Combine(Ssd, "library.db")));
        Assert.True(File.Exists(Path.Combine(Ssd, "thumbs", "a.jpg")));
        Assert.True(File.Exists(Path.Combine(Ssd, "webview", "collect", "EBWebView", "Default", "Cookies")));
        Assert.False(Directory.Exists(Path.Combine(Ssd, "webview", "collect", "EBWebView", "Default", "Cache"))); // キャッシュは写さない
        Assert.Equal(reports[^1].Item2, reports[^1].Item1);

        var second = DataMirror.Prepare(Hdd, Ssd);
        Assert.Equal(new DataPlacement(Ssd, Hdd), second);
    }

    /// <summary>「作る」のデータ（ComfyUI とモデルで数十 GB）は、写しも書き戻しもしない。ほかの階層の同じ名前は写す。</summary>
    [Fact]
    public void CreateFolder_IsNeverCopied()
    {
        CreateHdd();
        _temp.WriteFile(Path.Combine("hdd", "MediaShelf", "create", "kiln.db"), "x");
        _temp.WriteFile(Path.Combine("hdd", "MediaShelf", "thumbs", "create", "c.jpg"), "c");

        DataMirror.Prepare(Hdd, Ssd);

        Assert.False(Directory.Exists(Path.Combine(Ssd, "create")));
        Assert.True(File.Exists(Path.Combine(Ssd, "thumbs", "create", "c.jpg")));
    }

    [Fact]
    public void Mirror_WritesBackChanges_AndTheNextStartKeepsTheSsdCopy()
    {
        CreateHdd();
        DataMirror.Prepare(Hdd, Ssd);
        Execute(Path.Combine(Ssd, "library.db"), "insert into works(title) values ('作品B')");
        _temp.WriteFile(Path.Combine("ssd", "MediaShelf", "thumbs", "b.jpg"), "b");

        Assert.True(DataMirror.Mirror(Ssd, Hdd));

        Assert.Equal(2, Count(Path.Combine(Hdd, "library.db")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(Hdd, "thumbs", "b.jpg")));
        Assert.True(DataMirror.StampMatches(Hdd, Ssd));
        Assert.Equal(new DataPlacement(Ssd, Hdd), DataMirror.Prepare(Hdd, Ssd));
    }

    [Fact]
    public void Prepare_CopiesAgain_WhenTheHddCopyWasReplaced()
    {
        CreateHdd();
        DataMirror.Prepare(Hdd, Ssd);
        // KsanHub のバックアップから戻したなど、.ksanhub 側の library.db が書き戻した時のものと違う
        Execute(Path.Combine(Hdd, "library.db"), "insert into works(title) values ('戻した作品'); insert into works(title) values ('戻した作品2');");

        var placement = DataMirror.Prepare(Hdd, Ssd);

        Assert.True(placement.Seeded);
        Assert.Equal(3, Count(Path.Combine(Ssd, "library.db")));
        Assert.True(File.Exists(Path.Combine(Ssd + ".old", "library.db"))); // 前の作業用は退けておく
    }

    [Fact]
    public void Prepare_UsesTheHddDirectly_WhenCopyingIsNotAllowed()
    {
        CreateHdd();

        Assert.Equal(new DataPlacement(Hdd, null), DataMirror.Prepare(Hdd, Ssd, allowSeed: false));
        Assert.False(Directory.Exists(Ssd));
    }

    [Fact]
    public void Mirror_DoesNothing_WhenTheHddIsDisconnected()
    {
        CreateHdd();
        DataMirror.Prepare(Hdd, Ssd);

        Assert.False(DataMirror.Mirror(Ssd, @"Q:\no-such-drive\MediaShelf"));
    }

    private sealed class SyncProgress(Action<(long, long)> report) : IProgress<(long Done, long Total)>
    {
        public void Report((long Done, long Total) value) => report(value);
    }
}
