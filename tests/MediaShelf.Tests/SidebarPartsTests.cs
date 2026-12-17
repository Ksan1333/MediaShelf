using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-12-16 ユーザー希望: サイドバーにお気に入り（エクスプローラーのピン留め）・PC・タブを縦に並べる。</summary>
[Collection(ViewCollection.Name)]
public sealed class SidebarPartsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly Pins _pins = new();

    public SidebarPartsTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel CreateShell() =>
        new(_library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))) { PinnedSource = _pins };

    private static SideTreeNode? Group(ShellViewModel shell, string key) => shell.DiskTree.FirstOrDefault(n => n.Key == key);

    /// <summary>お気に入りはツリーのいちばん上に、エクスプローラーの順で縦に並ぶ。エクスプローラーで変えたら、読み直しで合わせる。</summary>
    [Fact]
    public async Task PinnedFolders_ComeFirstInTheTree_AndFollowExplorer()
    {
        var shell = CreateShell();
        Assert.Null(Group(shell, ShellViewModel.PinnedGroup));

        _pins.Folders = [new(_temp.Combine("b"), "架空の棚 B"), new(_temp.Combine("a"), "架空の棚 A")];
        await shell.RefreshPinnedAsync(force: true);
        Assert.Equal(ShellViewModel.PinnedGroup, shell.DiskTree[0].Key);
        Assert.Equal(["架空の棚 B", "架空の棚 A"], shell.DiskTree[0].Children.Select(c => c.Header));

        _pins.Folders = [new(_temp.Combine("a"), "架空の棚 A")];
        await shell.RefreshPinnedAsync(force: true);
        Assert.Equal(["架空の棚 A"], shell.DiskTree[0].Children.Select(c => c.Header));

        // 読めなかったとき（null）は、前のものを残す
        _pins.Folders = null;
        await shell.RefreshPinnedAsync(force: true);
        Assert.Single(shell.DiskTree[0].Children);
    }

    /// <summary>閉じたまとまり（ツリーのお気に入り・左の一覧のツール）は、次に起動しても閉じたまま。</summary>
    [Fact]
    public async Task ClosedGroups_StayClosedAfterARestart()
    {
        _pins.Folders = [new(_temp.Combine("a"), "架空の棚 A")];
        var shell = CreateShell();
        await shell.RefreshPinnedAsync(force: true);
        Assert.True(shell.DiskTree[0].IsExpanded);
        shell.DiskTree[0].IsExpanded = false;
        shell.ToggleNavSection("ツール");

        var again = CreateShell();
        await again.RefreshPinnedAsync(force: true);
        Assert.False(again.DiskTree[0].IsExpanded);
        Assert.Contains("ツール", again.ClosedNavSections);
        again.ToggleNavSection("ツール");
        Assert.DoesNotContain("ツール", CreateShell().ClosedNavSections);
    }

    /// <summary>タブの並びは 1 つだけで、ふだんはサイドバーに縦、設定で切ると窓のいちばん上に横。</summary>
    [Fact]
    public void TabList_LivesInTheSidebar_OrOnTop() => UiThread.Run(() =>
    {
        var shell = CreateShell();
        shell.NewTabCommand.Execute(null);
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 720);
        var host = (Decorator)view.FindPart("SideTabHost")!;
        var top = (Decorator)view.FindPart("TopTabHost")!;
        var box = (ListBox)view.FindPart("ScreenTabBox")!;
        Assert.Same(box, host.Child);
        Assert.Equal(Orientation.Vertical, TabWindows.PanelOf(box)!.Orientation);
        var first = (FrameworkElement)box.ItemContainerGenerator.ContainerFromIndex(0);
        var second = (FrameworkElement)box.ItemContainerGenerator.ContainerFromIndex(1);
        Assert.Equal(34, second.TranslatePoint(default, box).Y - first.TranslatePoint(default, box).Y);

        shell.TabsInSidebar = false;
        UiThread.Layout(view, 1280, 720);
        Assert.Same(box, top.Child);
        Assert.Null(host.Child);
        Assert.Equal(Orientation.Horizontal, TabWindows.PanelOf(box)!.Orientation);
        Assert.False(CreateShell().TabsInSidebar);
        return Task.CompletedTask;
    });

    private sealed class Pins : IPinnedFolders
    {
        public IReadOnlyList<PinnedFolder>? Folders { get; set; } = [];

        public IReadOnlyList<PinnedFolder>? Read() => Folders;

        public bool Set(string path, bool pinned) => true;
    }
}
