using System.IO;
using System.Windows.Data;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>右クリックメニューの「表示」「グループで表示」と、その設定の保存。</summary>
public sealed class GalleryViewTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public GalleryViewTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs(), settings: settings);
        shell.Reload();
        return shell;
    }

    [Fact]
    public void GroupByKind_AddsHeadersInNavigationOrder()
    {
        var shell = Shell();
        shell.ColumnCount = 4;

        shell.GroupBy = GroupBy.Kind;

        var headers = shell.Rows.OfType<GroupHeaderRow>().ToList();
        Assert.Equal(["動画", "マンガ", "音声", "ゲーム", "写真", "混在"], headers.Select(h => h.Label));
        Assert.Equal(shell.Works.Count, headers.Sum(h => h.Count));
        Assert.All(headers, h => Assert.NotNull(h.Kind));
        // 各グループのカードは見出しの直後に、そのグループの作品だけが並ぶ
        string? current = null;
        foreach (var row in shell.Rows)
        {
            if (row is GroupHeaderRow header)
                current = header.Label;
            else
                Assert.All(((CardRow)row).Items, w => Assert.Equal(current, w.KindLabel));
        }
    }

    [Fact]
    public void GroupHeader_TogglesCollapse()
    {
        var shell = Shell();
        shell.GroupBy = GroupBy.Kind;
        var before = shell.Rows.Count;
        var video = shell.Rows.OfType<GroupHeaderRow>().First();

        shell.ToggleGroupCommand.Execute(video);

        Assert.True(shell.Rows.OfType<GroupHeaderRow>().First().IsCollapsed);
        Assert.True(shell.Rows.Count < before);
        Assert.IsType<GroupHeaderRow>(shell.Rows[1]);

        shell.ToggleGroupCommand.Execute(shell.Rows.OfType<GroupHeaderRow>().First());
        Assert.Equal(before, shell.Rows.Count);
    }

    [Fact]
    public void GroupByFolder_UsesRootAndParentFolder()
    {
        var shell = Shell();
        shell.GroupBy = GroupBy.Folder;

        var labels = shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Label).ToList();
        Assert.Contains($"{DemoLibrary.RootName} › 40_voice", labels);
        Assert.All(labels, l => Assert.StartsWith(DemoLibrary.RootName, l));
        Assert.Equal(labels.Count, labels.Distinct().Count());
    }

    [Fact]
    public void ListView_IsGroupedOnlyWhenGrouping()
    {
        var shell = Shell();
        Assert.Empty(((ListCollectionView)shell.ListItems!).GroupDescriptions);

        shell.GroupBy = GroupBy.Root;

        var list = (ListCollectionView)shell.ListItems!;
        Assert.Equal(shell.Works.Count, list.Count);
        Assert.Single(list.Groups!);
    }

    [Fact]
    public void GroupingNone_RestoresTitleOrder()
    {
        var shell = Shell();
        var original = shell.Works.Select(w => w.Work.Id).ToList();

        shell.GroupBy = GroupBy.Kind;
        shell.GroupBy = GroupBy.None;

        Assert.Equal(original, shell.Works.Select(w => w.Work.Id));
        Assert.All(shell.Rows, r => Assert.IsType<CardRow>(r));
    }

    [Fact]
    public void ChoosingCardSize_ReturnsToGridView()
    {
        var shell = Shell();
        shell.ShowListCommand.Execute(null);
        Assert.Equal("Details", shell.ViewMode);

        shell.SetCardSizeCommand.Execute(CardSize.Small);

        Assert.Equal((true, "Small"), (shell.IsGridView, shell.ViewMode));
    }

    [Fact]
    public void ViewSettings_AreRememberedAcrossRestarts()
    {
        var store = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var first = Shell(store);
        first.SetCardSizeCommand.Execute(CardSize.Large);
        first.SetGroupByCommand.Execute(GroupBy.Folder);

        var second = Shell(store);

        Assert.Equal((CardSize.Large, GroupBy.Folder, true), (second.CardSize, second.GroupBy, second.IsGridView));
        Assert.Contains(second.Rows, r => r is GroupHeaderRow);
    }

    [Fact]
    public void LoadingSettings_DoesNotWriteTheFile()
    {
        var path = _temp.Combine("data", "settings.json");
        Shell(new ViewSettingsStore(path));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void BrokenSettingsFile_FallsBackToDefaults()
    {
        var path = _temp.WriteFile(@"data\settings.json", "{ not json");
        Assert.Equal(new ViewSettings(), new ViewSettingsStore(path).Load());
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;
    }
}
