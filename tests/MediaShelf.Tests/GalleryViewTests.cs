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
        Assert.Null(shell.ListItems); // カード表示のときは作らない
        shell.ShowListCommand.Execute(null);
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

    private static void OpenFolder(ShellViewModel shell, string title) =>
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == title));

    [Fact]
    public void FolderMode_BrowsesLikeExplorer()
    {
        var shell = Shell();
        var total = shell.Works.Count;
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);

        // 一番上はルートの一覧
        var root = Assert.IsType<FolderItem>(Assert.Single(shell.Items));
        Assert.Equal((DemoLibrary.RootName, total), (root.Title, root.Count));

        OpenFolder(shell, DemoLibrary.RootName);
        Assert.Equal(total, shell.Items.OfType<FolderItem>().Sum(f => f.Count) + shell.Works.Count);
        OpenFolder(shell, "40_voice");

        // フォルダーが先、続いてこの場所の作品だけ
        Assert.Equal(["単体"], shell.Items.OfType<FolderItem>().Select(f => f.Title));
        Assert.IsType<FolderItem>(shell.Items[0]);
        Assert.Equal(["架空のささやき", "架空の音声作品", "架空の動画作品"], shell.Works.Select(w => w.Title).Order());
        Assert.Equal(["ライブラリ", DemoLibrary.RootName, "40_voice"], shell.Breadcrumbs.Select(b => b.Label));
        Assert.Equal("1 フォルダー・3 件", shell.CountText);

        shell.GoUpCommand.Execute(null);
        Assert.Equal("", shell.CurrentLocation.Path);
        shell.GoBackCommand.Execute(null);
        Assert.Equal("40_voice", shell.CurrentLocation.Path);
        shell.GoForwardCommand.Execute(null);
        Assert.Equal("", shell.CurrentLocation.Path);
        Assert.False(shell.CanGoForward);

        shell.GoToBreadcrumbCommand.Execute(shell.Breadcrumbs[0]);
        Assert.Equal(FolderLocation.Top, shell.CurrentLocation);
        Assert.False(shell.CanGoUp);
    }

    [Fact]
    public void FolderMode_OpeningAWorkStillOpensIt_AndSearchFiltersFolders()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        OpenFolder(shell, DemoLibrary.RootName);

        shell.SearchText = "朗読";

        Assert.Equal(["40_voice"], shell.Items.OfType<FolderItem>().Select(f => f.Title));
        Assert.Empty(shell.Works);
    }

    [Fact]
    public void SwitchingScreens_ReusesRowsAndTheirThumbnails()
    {
        var shell = Shell();
        var video = shell.Works.First(w => w.Kind == MediaKind.Video);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "動画");
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "すべて");

        Assert.Same(video, shell.Works.Single(w => w.Work.Id == video.Work.Id));
    }

    [Fact]
    public void SelectingAFolder_ClearsSelectedWork()
    {
        var shell = Shell();
        shell.SelectedWork = shell.Works[0];
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);

        shell.SelectCommand.Execute(shell.Items[0]);

        Assert.Null(shell.SelectedWork);
        Assert.True(shell.Items[0].IsSelected);
    }

    [Fact]
    public void EveryNavItem_SwitchesToItsOwnPage()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        Assert.True(shell.IsGalleryPage);

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "設定");
        Assert.Equal((false, true, false, false), (shell.IsGalleryPage, shell.IsSettingsPage, shell.IsPlaceholderPage, shell.ShowEmpty));

        foreach (var nav in shell.NavItems.Where(n => !n.IsGallery && !n.IsSettings && !n.IsTags))
        {
            shell.SelectedNav = nav;
            Assert.True(shell.IsPlaceholderPage, nav.Label);
            Assert.False(string.IsNullOrEmpty(nav.Description), nav.Label);
        }
    }

    [Fact]
    public void SettingsPage_TogglesPatterns()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "設定");
        shell.LoadPatterns();
        Assert.Equal(22, shell.Patterns.Count);
        Assert.All(shell.Patterns, p => Assert.True(p.IsEnabled));

        shell.Patterns.Single(p => p.Id == "P5").IsEnabled = false;

        // 保存は裏で行うので、反映を待ってから読み直す
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!_library.GetDisabledPatterns().Contains("P5") && DateTime.UtcNow < deadline)
            Thread.Sleep(20);
        shell.LoadPatterns();
        Assert.False(shell.Patterns.Single(p => p.Id == "P5").IsEnabled);
    }

    [Fact]
    public void SortBySize_Descending_AndBackToName()
    {
        var shell = Shell();
        var byName = shell.Works.Select(w => w.Work.Id).ToList();

        shell.SetSortByCommand.Execute(SortBy.Size);
        shell.SortDescendingOrderCommand.Execute(null);

        Assert.Equal(shell.Works.Select(w => w.Work.SizeBytes).OrderDescending(), shell.Works.Select(w => w.Work.SizeBytes));
        Assert.Equal("容量（降順）", shell.SortLabel);

        shell.SetSortByCommand.Execute(SortBy.Name);
        Assert.Equal(byName.AsEnumerable().Reverse(), shell.Works.Select(w => w.Work.Id));
        shell.SortAscendingCommand.Execute(null);
        Assert.Equal(byName, shell.Works.Select(w => w.Work.Id));
    }

    [Fact]
    public void SortByDate_PutsUndatedLast_InBothDirections()
    {
        var shell = Shell();
        foreach (var descending in new[] { false, true })
        {
            shell.SortDescending = descending;
            shell.SortBy = SortBy.Date;
            var dates = shell.Works.Select(w => w.DateText).ToList();
            var dated = dates.TakeWhile(d => d.Length > 0).ToList();
            Assert.All(dates.Skip(dated.Count), d => Assert.Equal("", d));
            Assert.Equal(descending ? dated.OrderDescending(StringComparer.Ordinal) : dated.Order(StringComparer.Ordinal), dated);
            Assert.NotEmpty(dated);
        }
    }

    [Fact]
    public void SortApplies_WithinGroups_AndToFolders()
    {
        var shell = Shell();
        shell.SortBy = SortBy.Size;
        shell.SortDescending = true;
        shell.GroupBy = GroupBy.Kind;
        foreach (var group in shell.Works.GroupBy(w => w.GroupLabel))
            Assert.Equal(group.Select(w => w.Work.SizeBytes).OrderDescending(), group.Select(w => w.Work.SizeBytes));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        OpenFolder(shell, DemoLibrary.RootName);
        var folders = shell.Items.OfType<FolderItem>().ToList();
        Assert.Equal(folders.Select(f => f.SizeBytes).OrderDescending(), folders.Select(f => f.SizeBytes));
        Assert.All(shell.Items.Take(folders.Count), i => Assert.IsType<FolderItem>(i)); // フォルダーが先
    }

    [Fact]
    public void SortSettings_AreRemembered()
    {
        var store = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var first = Shell(store);
        first.SetSortByCommand.Execute(SortBy.Added);
        first.SortDescendingOrderCommand.Execute(null);

        var second = Shell(store);
        Assert.Equal((SortBy.Added, true), (second.SortBy, second.SortDescending));
        Assert.All(_library.ListWorks(), w => Assert.NotEqual(default, w.CreatedAt));
        Assert.All(_library.ListWorks(), w => Assert.NotNull(w.ModifiedAt));
    }

    private sealed class NullOpener : IFileOpener    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
