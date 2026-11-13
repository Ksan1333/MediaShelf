using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-11-13 ユーザー希望「フォルダの名前を変えれるようにしたい」: フォルダーの名前の変更（中の作品とフォルダーの設定を引き継ぐ）。</summary>
public sealed class FolderRenameTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootId;
    private readonly string _rootPath;

    public FolderRenameTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), journal);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>作品のある一番上のフォルダー（例: 30_manga）。</summary>
    private string TopFolder() => _library.ListWorks().Select(w => w.SourcePath.Split('\\')[0]).First(f => Directory.Exists(Path.Combine(_rootPath, f)));

    [Fact]
    public void RenameFolder_KeepsTheWorksAndSettings()
    {
        var folder = TopFolder();
        var inside = _library.ListWorks().Where(w => w.SourcePath.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.NotEmpty(inside);
        _library.SetFavorite(inside, true);
        _library.SetWorkTags(inside[0], ["屋外"]);
        _library.SetFolderSetting(new FolderSetting(_rootId, folder, null, AgeRating.R15));

        var error = _library.RenameFolder(_rootId, folder, folder + "_新", _library.GetRoots());

        Assert.Null(error);
        Assert.False(Directory.Exists(Path.Combine(_rootPath, folder)));
        Assert.True(Directory.Exists(Path.Combine(_rootPath, folder + "_新")));
        var after = _library.ListWorks().Where(w => inside.Any(i => i.Id == w.Id)).ToList();
        Assert.Equal(inside.Count, after.Count); // 同じ作品（ID）のまま
        Assert.All(after, w => Assert.StartsWith(folder + "_新\\", w.SourcePath));
        Assert.All(after, w => Assert.True(w.IsFavorite));
        Assert.Contains("屋外", after.Single(w => w.Id == inside[0].Id).Tags);
        Assert.Equal(AgeRating.R15, _library.GetFolderPolicies().Resolve(_rootId, folder + "_新").AgeRating);

        // 走査し直しても、同じ作品のまま（新しい作品として増えない）
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Equal(inside.Count, _library.ListWorks().Count(w => w.SourcePath.StartsWith(folder + "_新\\", StringComparison.OrdinalIgnoreCase)));
        Assert.All(_library.ListWorks().Where(w => inside.Any(i => i.Id == w.Id)), w => Assert.True(w.IsFavorite));
    }

    [Fact]
    public void RenameFolder_RefusesKeptFoldersAndTheRoot()
    {
        var folder = TopFolder();
        Assert.Contains("使えない", _library.PlanFolderRename(_rootId, folder, "a:b", _library.GetRoots()).Error);
        _library.SetFolderSetting(new FolderSetting(_rootId, folder, FolderHandling.Keep, null));

        Assert.Contains("保管", _library.RenameFolder(_rootId, folder, folder + "_新", _library.GetRoots()));
        Assert.True(Directory.Exists(Path.Combine(_rootPath, folder)));
        Assert.NotNull(_library.PlanFolderRename(_rootId, "", "x", _library.GetRoots()).Error);
    }
}
