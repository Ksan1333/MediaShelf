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

    /// <summary>ピン留めはツリーのいちばん上に、エクスプローラーの順で縦に並ぶ。エクスプローラーで変えたら、読み直しで合わせる。</summary>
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

    /// <summary>閉じたまとまり（画面の中のツリーのピン留め）は、次に起動しても閉じたまま。</summary>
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

        foreach (var label in new[] { "ホーム", "フォルダー", "メディア別", "新着の整理", "重複", "バックアップ", "即売会", "設定", "タグの一覧" })
        {
            shell.SelectedNav = shell.NavItems.Single(n => n.Label == label);
            UiThread.Layout(view, 1400, 1400);
            Assert.Equal(["ピン留め", "ライブラリ", "イベント", "作る", "集める", "ツール", "PC"], Headings());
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

    /// <summary>
    /// 2026-12-23 ユーザー希望「すべてのフォルダやメディア別、作者別などを登録できるようにしてほしい」:
    /// メディア・作者・タグ・コレクションを右クリックで留めると、フォルダーの続きに並び、押すとその画面が開く。次に起動しても残る。
    /// </summary>
    [Fact]
    public async Task Pins_OpenMediaAuthorsTagsAndCollections_AndAreRemembered()
    {
        _pins.Folders = [new(_temp.Combine("a"), "架空の棚 A")];
        var shell = CreateShell();
        shell.ChooseFeaturesCommand.Execute("all");
        await shell.RefreshPinnedAsync(force: true);
        var media = shell.NavItems.First(n => n.Media is { Hidden: false });
        var id = _library.CreateCollection("架空の旅");
        void Toggle(object card)
        {
            shell.PrepareCardMenu(card);
            Assert.True(shell.CardCanPin);
            shell.CardActionCommand.Execute("pin");
        }
        Toggle(new GroupCard(media.Label, 0, 0, null, null) { MediaId = media.Media!.Id });
        Toggle(new AuthorItem("架空の作者", "架空の作者", 1, []));
        Toggle(new TagItem(new("t1", "星空", 1, [])));
        shell.TogglePlace(shell.PlaceOf(new CollectionCard(id, "架空の旅", null, "", "", false, false, false))!);
        await shell.PlaceNamesLoading;
        string[] names = ["架空の棚 A", media.Label, "架空の作者", "星空", "架空の旅"];
        Assert.Equal(names, shell.PinnedFolders.Select(n => n.Header));

        shell.OpenSideNode(shell.PinnedFolders[1]);
        Assert.Equal(("メディア別", media.Media.Id), (shell.SelectedNav.Label, shell.PlaceNow().OpenMedia));
        shell.OpenSideNode(shell.PinnedFolders[2]);
        Assert.Equal("架空の作者", shell.AuthorViewName);
        shell.OpenSideNode(shell.PinnedFolders[3]);
        Assert.True(shell.IsTagView);
        shell.OpenSideNode(shell.PinnedFolders[4]);
        await Until(() => shell.IsCollectionView);
        Assert.Equal(4, shell.ActiveTab.PagesBack.Count); // 戻るで、来る前の画面へ

        var again = CreateShell();
        await again.RefreshPinnedAsync(force: true);
        again.ReadPlaceNames();
        await again.PlaceNamesLoading;
        Assert.Equal(names, again.PinnedFolders.Select(n => n.Header));
        again.SetFeature(MediaShelf.Core.Features.Feature.Collections, false); // 切った機能の画面は、出さない
        Assert.DoesNotContain(again.PinnedFolders, n => n.Header == "架空の旅");

        shell.PrepareCardMenu(new AuthorItem("架空の作者", "架空の作者", 1, []));
        Assert.Equal("ピン留めを外す", shell.CardPinText);
        shell.RemovePin(shell.PinnedFolders[2]);
        Assert.DoesNotContain(shell.PinnedFolders, n => n.Header == "架空の作者");
        Assert.Equal("サイドバーにピン留め", shell.CardPinText);
    }

    private static async Task Until(Func<bool> ready)
    {
        for (var i = 0; i < 200 && !ready(); i++)
            await Task.Delay(20);
        Assert.True(ready());
    }

    private static IEnumerable<DependencyObject> Inside(DependencyObject root) =>
        Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root)).Select(i => VisualTreeHelper.GetChild(root, i)).SelectMany(c => Inside(c).Prepend(c));

    private static bool Shown(DependencyObject element)
    {
        for (var node = element; node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is UIElement { Visibility: not Visibility.Visible })
                return false;
        return true;
    }

    /// <summary>メディアの名前を変えても、その画面を開いていたタブ・戻るの場所・中のフォルダーのピン留めは、同じメディアのまま（残すとホームになり、ピン留めは消える）。</summary>
    [Fact]
    public void ARenamedMedia_IsFollowedByOpenTabsAndPins() => UiThread.Run(async () =>
    {
        var shell = CreateShell();
        shell.ChooseFeaturesCommand.Execute("all");
        await shell.RefreshPinnedAsync(force: true);
        Assert.DoesNotContain(shell.DiskTree, n => n.Key == ShellViewModel.PinnedGroup);
        var video = shell.NavItems.First(n => n.Media is { Hidden: false });
        var old = video.Label;
        shell.SelectedNav = video;
        var tab = shell.ActiveTab;
        shell.TogglePlace(new PinnedPlace(old, Group: "登録|架空の棚1", Name: "架空の棚1"));
        Assert.Contains(shell.PinnedFolders, p => p.Header == "架空の棚1");
        shell.TogglePlace(shell.PlaceOf(new AuthorMediaCard("架空の作者", old))!);
        Assert.Contains(shell.PinnedFolders, p => p.Header == $"架空の作者（{old}）");
        shell.SelectedNav = shell.NavItems.First(n => n.IsSettings);
        shell.NewTabCommand.Execute(null);

        shell.RenameMedia(video.Media!.Id, "架空のメディア", video.Media.Icon);
        Assert.Contains(shell.PinnedFolders, p => p.Header == "架空の棚1");
        Assert.Contains(shell.PinnedFolders, p => p.Header == "架空の作者（架空のメディア）");
        shell.ActiveTab = tab;
        shell.PageBackCommand.Execute(null);
        Assert.Equal("架空のメディア", shell.SelectedNav!.Label);
        Assert.Equal(video.Media.Id, shell.SelectedNav.Media?.Id);

        // 戻るを使わず、その画面のままのタブ
        shell.NewTabCommand.Execute(null);
        shell.RenameMedia(video.Media.Id, old, video.Media.Icon);
        Assert.Equal(old, tab.Title);
        shell.ActiveTab = tab;
        Assert.Equal(old, shell.SelectedNav!.Label);
        Assert.Contains(shell.PinnedFolders, p => p.Header == "架空の棚1");
    });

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
