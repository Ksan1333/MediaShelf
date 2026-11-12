using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

public class DataFolderTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "MediaPickDataFolder", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(root, true); } catch (IOException) { }
    }

    [Fact]
    public void AppBackupsFollowsTheKsanHubBackupFolder()
    {
        var home = Path.Combine(root, ".ksanhub");
        var hub = Path.Combine(home, "KsanHub");
        Directory.CreateDirectory(hub);
        Assert.Equal(Path.Combine(hub, "backups", "mediashelf", "app-backups"), KsanHome.AppBackups(home, "mediashelf"));
        var custom = Path.Combine(root, "KsanBackup");
        File.WriteAllText(Path.Combine(hub, "settings.json"), "\uFEFF" + System.Text.Json.JsonSerializer.Serialize(new { backupDir = custom }));
        Assert.Equal(Path.Combine(custom, "mediashelf", "app-backups"), KsanHome.AppBackups(home, "mediashelf"));
        if (!Directory.Exists(@"Q:\"))
        {
            File.WriteAllText(Path.Combine(hub, "settings.json"), System.Text.Json.JsonSerializer.Serialize(new { backupDir = @"Q:\KsanBackup" }));
            Assert.Null(KsanHome.AppBackups(home, "mediashelf"));
        }
    }

    [Fact]
    public void KsanHomeIgnoresTheEnvironmentForATemporaryHome()
    {
        var home = Path.Combine(root, "home");
        var before = Environment.GetEnvironmentVariable(KsanHome.EnvName);
        Environment.SetEnvironmentVariable(KsanHome.EnvName, Path.Combine(root, "E", ".ksanhub"));
        try
        {
            // 本物のユーザーのフォルダでなければ、KSANHUB_HOME を見ない（テストで本来のデータに触れない）
            Assert.Equal(Path.Combine(home, ".ksanhub"), KsanHome.Of(home));
            Assert.Equal(Path.Combine(home, ".ksanhub", "MediaPick"), DataFolder.NewPath(home));
            // 本物のユーザーのフォルダなら、KSANHUB_HOME の場所（ユーザーの環境変数がなければ、このプロセスのもの）
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(KsanHome.EnvName, EnvironmentVariableTarget.User)))
                Assert.Equal(Path.Combine(root, "E", ".ksanhub"), KsanHome.Of(profile));
        }
        finally { Environment.SetEnvironmentVariable(KsanHome.EnvName, before); }
    }

    [Fact]
    public void MovesTheOldFolderOnce()
    {
        var legacy = Path.Combine(root, "local", "MediaDesk");
        Directory.CreateDirectory(Path.Combine(legacy, "tools"));
        File.WriteAllText(Path.Combine(legacy, "mediadesk.db"), "db");
        var home = Path.Combine(root, "home");

        var (folder, movedFrom) = DataFolder.Resolve(home, legacy);
        Assert.Equal(legacy, movedFrom);
        Assert.Equal(Path.Combine(home, ".ksanhub", "MediaPick"), folder);
        Assert.True(File.Exists(Path.Combine(folder, "mediadesk.db")));
        Assert.False(Directory.Exists(legacy));

        // 2 回目は何もしない
        Assert.Equal((folder, (string?)null), DataFolder.Resolve(home, legacy));
    }

    [Fact]
    public void MovesTheGleanFolderBeforeTheOldestOne()
    {
        var home = Path.Combine(root, "home");
        var glean = Path.Combine(home, ".ksanhub", "Glean");
        Directory.CreateDirectory(glean);
        File.WriteAllText(Path.Combine(glean, "mediadesk.db"), "glean");
        var legacy = Path.Combine(root, "local", "MediaDesk");
        Directory.CreateDirectory(legacy);

        var (folder, movedFrom) = DataFolder.Resolve(home, legacy);
        Assert.Equal(Path.Combine(home, ".ksanhub", "MediaPick"), folder);
        Assert.Equal(glean, movedFrom);
        Assert.Equal("glean", File.ReadAllText(Path.Combine(folder, "mediadesk.db")));
        Assert.False(Directory.Exists(glean));
        Assert.True(Directory.Exists(legacy));   // 古いほうには触れない
    }

    [Fact]
    public void MovesTheHiroiFolderBeforeOlderOnes()
    {
        var home = Path.Combine(root, "home");
        var hiroi = Path.Combine(home, ".ksanhub", "Hiroi");
        Directory.CreateDirectory(hiroi);
        File.WriteAllText(Path.Combine(hiroi, "mediadesk.db"), "hiroi");
        var glean = Path.Combine(home, ".ksanhub", "Glean");
        Directory.CreateDirectory(glean);

        var (folder, movedFrom) = DataFolder.Resolve(home, Path.Combine(root, "none"));
        Assert.Equal(Path.Combine(home, ".ksanhub", "MediaPick"), folder);
        Assert.Equal(hiroi, movedFrom);
        Assert.Equal("hiroi", File.ReadAllText(Path.Combine(folder, "mediadesk.db")));
        Assert.False(Directory.Exists(hiroi));
        Assert.True(Directory.Exists(glean));   // 古いほうには触れない
    }

    [Fact]
    public void KeepsTheGleanFolderWhileInUse()
    {
        if (!OperatingSystem.IsWindows()) return;
        var home = Path.Combine(root, "home");
        var glean = Path.Combine(home, ".ksanhub", "Glean");
        Directory.CreateDirectory(glean);
        using (new FileStream(Path.Combine(glean, "mediadesk.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal((glean, (string?)null), DataFolder.Resolve(home, Path.Combine(root, "none")));
        }
    }

    [Fact]
    public void NewInstallUsesTheNewPlace()
    {
        var home = Path.Combine(root, "home");
        Assert.Equal((Path.Combine(home, ".ksanhub", "MediaPick"), (string?)null), DataFolder.Resolve(home, Path.Combine(root, "none")));
    }

    [Fact]
    public void KeepsTheOldFolderWhileInUse()
    {
        if (!OperatingSystem.IsWindows()) return;   // 開いているファイルがあるとフォルダーを移せないのは Windows
        var legacy = Path.Combine(root, "local", "MediaDesk");
        Directory.CreateDirectory(legacy);
        using (new FileStream(Path.Combine(legacy, "mediadesk.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal((legacy, (string?)null), DataFolder.Resolve(Path.Combine(root, "home"), legacy));
        }
    }

    [Fact]
    public void RebasesToolPathsInSettings()
    {
        using var db = new TestDb();
        var old = P.Of("old", "MediaDesk");
        var now = P.Of("home", ".ksanhub", "MediaPick");
        db.Store.SetSetting(SettingKeys.YtDlpPath, Path.Combine(old, "tools", "yt-dlp.exe"));
        db.Store.SetSetting(SettingKeys.SaveFolder, P.Of("videos"));

        Assert.Equal(1, db.Store.RebaseSettingPaths(old, now));
        Assert.Equal(Path.Combine(now, "tools", "yt-dlp.exe"), db.Store.GetSetting(SettingKeys.YtDlpPath));
        Assert.Equal(P.Of("videos"), db.Store.GetSetting(SettingKeys.SaveFolder));
    }
}
