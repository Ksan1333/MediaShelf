using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Creating.Tests;

/// <summary>「作る」のデータを、前の場所（Kiln）から MediaShelf の中（MediaShelf\create）へ移す。</summary>
public sealed class CreateFolderTests : IDisposable
{
    readonly string home = Directory.CreateTempSubdirectory("mediashelf-create-").FullName;
    string Old => Path.Combine(home, "Kiln");
    string New => Path.Combine(home, "MediaShelf", "create");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(home, true);
    }

    static SqliteConnection Open(string folder)
    {
        var db = new SqliteConnection($"Data Source={Path.Combine(folder, "kiln.db")};Pooling=False");
        db.Open();
        return db;
    }

    static void Sql(string folder, string sql, params string[] args)
    {
        using var db = Open(folder);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("@" + (i + 1), args[i]);
        cmd.ExecuteNonQuery();
    }

    static string[] Read(string folder, string sql)
    {
        using var db = Open(folder);
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return [.. list];
    }

    string Settings(string comfy) => JsonSerializer.Serialize(new { comfy_dir = comfy, work_dir = Old, model_archive_dir = @"E:\x\.ksanhub\MediaShelf\ModelArchive" });

    void MakeOld()
    {
        Directory.CreateDirectory(Path.Combine(Old, "images"));
        File.WriteAllText(Path.Combine(Old, "images", "1.png"), "x");
        Sql(Old, "PRAGMA journal_mode=WAL; CREATE TABLE images(id INTEGER PRIMARY KEY, path TEXT NOT NULL, upscaled TEXT, positive TEXT); CREATE TABLE settings(key TEXT, value TEXT)");
        Sql(Old, "INSERT INTO images VALUES(1,@1,NULL,'1girl'),(2,@2,@3,'x'),(3,@4,NULL,'x')",
            Path.Combine(Old, "images", "1.png"), Path.Combine(Old, "images", "2.png").ToUpperInvariant(), Old + @"2\images\2.png", @"D:\ほか\3.png");
        Sql(Old, "INSERT INTO settings VALUES('app',@1)", Settings(Path.Combine(Old, "ComfyUI")));
    }

    [Fact]
    public void Prepare_MovesTheFolderOnceAndFixesThePaths()
    {
        MakeOld();
        Directory.CreateDirectory(Path.Combine(home, "MediaShelf"));
        Assert.Equal(Old, CreateFolder.Current(home));

        Assert.True(CreateFolder.Prepare(home));

        Assert.False(Directory.Exists(Old));
        Assert.Equal(New, CreateFolder.Current(home));
        var paths = Read(New, "SELECT path FROM images ORDER BY id");
        Assert.True(File.Exists(paths[0]));
        Assert.Equal([Path.Combine(New, "images", "1.png"), New + @"\IMAGES\2.PNG", @"D:\ほか\3.png"], paths);
        Assert.Equal([Old + @"2\images\2.png"], Read(New, "SELECT upscaled FROM images WHERE upscaled IS NOT NULL")); // 名前の似た別のフォルダーは変えない
        var settings = JsonDocument.Parse(Read(New, "SELECT value FROM settings")[0]).RootElement;
        Assert.Equal(Path.Combine(New, "ComfyUI"), settings.GetProperty("comfy_dir").GetString());
        Assert.Equal(New, settings.GetProperty("work_dir").GetString());
        Assert.Equal(@"E:\x\.ksanhub\MediaShelf\ModelArchive", settings.GetProperty("model_archive_dir").GetString());

        // 2 回目は何もしない。前の Kiln を開いて空のフォルダーができても、今の場所のまま
        Directory.CreateDirectory(Old);
        Assert.False(CreateFolder.Prepare(home));
        Assert.Equal(New, CreateFolder.Current(home));
        Assert.Equal(0, CreateFolder.RepairPaths(home));
    }

    /// <summary>前の場所のころのバックアップを戻すと、記録に前の場所が入る。次の起動（Prepare）で直す。</summary>
    [Fact]
    public void Prepare_FixesPathsOfARestoredBackup()
    {
        MakeOld();
        Directory.CreateDirectory(Path.Combine(home, "MediaShelf"));
        CreateFolder.Prepare(home);
        Sql(New, "UPDATE images SET path = @1 WHERE id = 1", Path.Combine(Old, "images", "1.png"));
        Assert.False(CreateFolder.Prepare(home));
        Assert.Equal([Path.Combine(New, "images", "1.png")], Read(New, "SELECT path FROM images WHERE id = 1"));
    }

    [Fact]
    public void Prepare_KeepsTheOldFolder_WhileInUse()
    {
        MakeOld();
        Directory.CreateDirectory(Path.Combine(home, "MediaShelf"));
        using (File.Open(Path.Combine(Old, "images", "1.png"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(CreateFolder.Prepare(home));
            Assert.Equal(Old, CreateFolder.Current(home));
        }
        Assert.True(CreateFolder.Prepare(home));
    }

    /// <summary>記録を直せなければ（壊れているなど）、フォルダーを元に戻す。</summary>
    [Fact]
    public void Prepare_PutsTheFolderBack_WhenTheDatabaseIsBroken()
    {
        Directory.CreateDirectory(Old);
        Directory.CreateDirectory(Path.Combine(home, "MediaShelf"));
        File.WriteAllText(Path.Combine(Old, "kiln.db"), new string('壊', 4000));
        Assert.False(CreateFolder.Prepare(home));
        Assert.Equal(Old, CreateFolder.Current(home));
    }

    /// <summary>MediaShelf のデータ自身がまだ前の場所にあるとき・どちらもないときは、フォルダーを作らない。</summary>
    [Fact]
    public void Prepare_DoesNotCreateTheMediaShelfFolder()
    {
        Assert.False(CreateFolder.Prepare(home));
        Assert.Equal(New, CreateFolder.Current(home));
        MakeOld();
        Assert.False(CreateFolder.Prepare(home));
        Assert.Equal(Old, CreateFolder.Current(home));
        Assert.False(Directory.Exists(Path.Combine(home, "MediaShelf")));
    }
}
