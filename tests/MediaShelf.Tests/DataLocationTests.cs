using System.IO;
using System.Security.Cryptography;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// データ領域の引き継ぎ。v0.4.0 まではインストール先と同じ %LOCALAPPDATA%\MediaShelf に置いていて、
/// インストールのたびに消えていたため、別の場所へ複製して引き継ぐ。
/// </summary>
public sealed class DataLocationTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private int CreateLegacyLibrary(string legacy)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(Path.Combine(legacy, "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        library.ScanRoot(library.GetRoots().Single());
        library.SetWorkTags(library.ListWorks()[0], ["引き継ぎ"]);
        File.WriteAllText(Path.Combine(legacy, "settings.json"), "{\"CardSize\":\"Large\"}");
        Directory.CreateDirectory(Path.Combine(legacy, "journal"));
        File.WriteAllText(Path.Combine(legacy, "journal", "operations.jsonl"), "{}\n");
        return library.ListWorks().Count;
    }

    [Fact]
    public void LegacyData_IsCopied_WithoutChangingTheOriginal()
    {
        var legacy = _temp.Combine("old");
        var data = _temp.Combine("new");
        var works = CreateLegacyLibrary(legacy);
        var before = Hash(Path.Combine(legacy, "library.db"));

        Assert.True(AppComposition.CopyLegacyData(legacy, data));

        Assert.Equal(before, Hash(Path.Combine(legacy, "library.db")));
        Assert.Equal("{\"CardSize\":\"Large\"}", File.ReadAllText(Path.Combine(data, "settings.json")));
        Assert.True(File.Exists(Path.Combine(data, "journal", "operations.jsonl")));
        var copied = new CatalogDatabase(Path.Combine(data, "library.db"));
        copied.Migrate();
        var store = new CatalogStore(copied);
        Assert.Equal(works, store.ListWorks().Count);
        Assert.Single(store.GetRoots());
        Assert.Equal("引き継ぎ", Assert.Single(store.GetTags()).Name);
    }

    [Fact]
    public void ExistingData_IsNeverOverwritten()
    {
        var legacy = _temp.Combine("old");
        var data = _temp.Combine("new");
        CreateLegacyLibrary(legacy);
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "library.db"), "mine");
        File.WriteAllText(Path.Combine(data, "settings.json"), "mine");

        Assert.False(AppComposition.CopyLegacyData(legacy, data));

        Assert.Equal("mine", File.ReadAllText(Path.Combine(data, "library.db")));
        Assert.Equal("mine", File.ReadAllText(Path.Combine(data, "settings.json")));
    }

    [Fact]
    public void NoLegacyData_DoesNothing()
    {
        Assert.False(AppComposition.CopyLegacyData(_temp.Combine("old"), _temp.Combine("new")));
        Assert.False(Directory.Exists(_temp.Combine("new")));
    }

    [Fact]
    public void PreviousDataDirectory_IsMovedOnce_WithEverythingInIt()
    {
        var previous = _temp.Combine("MediaShelfData");
        var data = _temp.Combine("home", ".ksanhub", "MediaShelf");
        var works = CreateLegacyLibrary(previous);
        Directory.CreateDirectory(Path.Combine(previous, "thumbs"));
        File.WriteAllText(Path.Combine(previous, "thumbs", "a.jpg"), "thumb");

        Assert.Equal((data, true), AppComposition.ResolveDataDirectory(previous, data));

        Assert.False(Directory.Exists(previous));
        Assert.True(File.Exists(Path.Combine(data, "thumbs", "a.jpg")));
        var moved = new CatalogDatabase(Path.Combine(data, "library.db"));
        moved.Migrate();
        Assert.Equal(works, new CatalogStore(moved).ListWorks().Count);
        // 2 回目は何もしない
        Assert.Equal((data, false), AppComposition.ResolveDataDirectory(previous, data));
    }

    [Fact]
    public void PreviousDataDirectory_IsKept_WhileInUse()
    {
        var previous = _temp.Combine("MediaShelfData");
        Directory.CreateDirectory(previous);
        using (new FileStream(Path.Combine(previous, "library.db"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal((previous, false), AppComposition.ResolveDataDirectory(previous, _temp.Combine("home", ".ksanhub", "MediaShelf")));
        }
    }

    [Fact]
    public void NewInstall_UsesTheNewPlace()
    {
        var data = _temp.Combine("home", ".ksanhub", "MediaShelf");
        Assert.Equal((data, false), AppComposition.ResolveDataDirectory(_temp.Combine("none"), data));
    }

    [Fact]
    public void DataDirectory_IsNotTheInstallFolder()
    {
        // Velopack は %LOCALAPPDATA%\{packId}（MediaShelf）にインストールし、入れ直しで中身を消す
        var install = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelf");
        Assert.False(AppComposition.DefaultDataDirectory.StartsWith(install + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
        Assert.NotEqual(install, AppComposition.DefaultDataDirectory, StringComparer.OrdinalIgnoreCase);
    }
}
