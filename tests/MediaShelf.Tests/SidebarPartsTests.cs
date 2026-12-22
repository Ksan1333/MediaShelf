using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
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

    /// <summary>閉じたまとまり（画面の中のツリーのお気に入り）は、次に起動しても閉じたまま。</summary>
    [Fact]
    public async Task ClosedGroups_StayClosedAfterARestart()
    {
        _pins.Folders = [new(_temp.Combine("a"), "架空の棚 A")];
        var shell = CreateShell();
        await shell.RefreshPinnedAsync(force: true);
        Assert.True(shell.DiskTree[0].IsExpanded);
        shell.DiskTree[0].IsExpanded = false;

        var again = CreateShell();
        await again.RefreshPinnedAsync(force: true);
        Assert.False(again.DiskTree[0].IsExpanded);
    }

    /// <summary>
    /// 2026-12-17 ユーザー希望「サイドバーを完全に固定にしよう。お気に入り、ライブラリ、集める、作る、ツール、PCという順で」。
    /// どの画面に移っても見出しの並びが変わらず、その画面だけの一覧は画面の中の左に出る（コミケモード・新着の整理には出さない）。
    /// </summary>
    [Fact]
    public void Sidebar_IsTheSameOnEveryPage() => UiThread.Run(async () =>
    {
        _pins.Folders = [new(_temp.Combine("a"), "架空の棚 A")];
        var shell = CreateShell();
        shell.ChooseFeaturesCommand.Execute("all"); // 設定ファイルのない始まりなので、使う機能を選ぶ（2026-12-19）
        await shell.RefreshPinnedAsync(force: true);
        var view = new ShellView { DataContext = shell };
        var side = (FrameworkElement)view.FindPart("SideScroll")!;
        List<string> Headings() => [.. Inside(side).OfType<TextBlock>().Where(t => Shown(t) && t.FontWeight == FontWeights.SemiBold && t.DataContext is SideSection or CollectionViewGroup && t.Text.Length > 0)
            .OrderBy(t => t.TranslatePoint(default, side).Y).Select(t => t.Text)];

        foreach (var label in new[] { "ホーム", "フォルダー", "メディア別", "新着の整理", "重複", "バックアップ", "コミケモード", "設定", "タグの一覧" })
        {
            shell.SelectedNav = shell.NavItems.Single(n => n.Label == label);
            UiThread.Layout(view, 1400, 1400);
            Assert.Equal(["お気に入り", "ライブラリ", "集める", "作る", "ツール", "PC"], Headings());
            Assert.Equal(label is "重複" or "バックアップ" or "設定" or "タグの一覧", shell.ShowInnerTree);
        }
        Assert.Equal("架空の棚 A", Assert.Single(shell.PinnedFolders).Header);

        // 見出しを押しても閉じない（2026-12-22）。前の版で閉じたものも出す
        foreach (var group in shell.DiskTree)
            group.IsExpanded = false;
        foreach (var heading in Inside(side).OfType<TextBlock>().Where(t => t.DataContext is SideSection or CollectionViewGroup).ToList())
            heading.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        UiThread.Layout(view, 1400, 1400);
        Assert.True(Shown((UIElement)view.FindPart("PinnedTreeView")!));
        Assert.True(Shown((UIElement)view.FindPart("DiskTreeView")!));
        Assert.Contains(Inside(side).OfType<TextBlock>(), t => t.Text == "生成" && Shown(t));

        // 閉じている間はアイコンだけ。フォルダーが見えないので、一覧の画面の左にツリーを出す
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "メディア別");
        shell.IsSidebarCollapsed = true;
        UiThread.Layout(view, 1400, 1400);
        Assert.True(Shown((UIElement)view.FindPart("InnerDiskTree")!));
    });

    private static IEnumerable<DependencyObject> Inside(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root)).Select(i => VisualTreeHelper.GetChild(root, i)).SelectMany(c => Inside(c).Prepend(c));

    private static bool Shown(DependencyObject element)
    {
        for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: not Visibility.Visible })
                return false;
        return true;
    }

    /// <summary>タブの並びは 1 つだけで、ふだんは窓のいちばん上に横、設定で選ぶとサイドバーに縦。</summary>
    [Fact]
    public void TabList_LivesInTheSidebar_OrOnTop() => UiThread.Run(() =>
    {
        var shell = CreateShell();
        Assert.True(shell.TabsOnTop);
        shell.TabsInSidebar = true;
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
