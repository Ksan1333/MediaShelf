using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 上の操作のアイコン（絞り込み〜再走査。2026-12-15）: 1 つも使えない画面では出さない。出すときは、どの画面でも同じ位置
/// （2026-11-27 ユーザー「再走査ボタンが消えたりあったりする画面があって並びの位置が変わるの嫌」）。ファイル名はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class PageToolsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public PageToolsTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        Directory.CreateDirectory(_temp.Combine("E", "Library", "架空の棚"));
        File.WriteAllText(_temp.Combine("E", "Library", "架空の棚", "架空の動画.mp4"), "video");
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs()));
        shell.Reload();
        return TestShell.ShowAllMedia(shell);
    }

    private static NavItem Nav(ShellViewModel shell, string label) => shell.NavItems.First(n => n.Label == label);

    private static bool IsShown(DependencyObject element)
    {
        for (DependencyObject? at = element; at is not null; at = VisualTreeHelper.GetParent(at))
            if (at is UIElement { Visibility: not Visibility.Visible })
                return false;
        return true;
    }

    private static IEnumerable<T> All<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                yield return found;
            foreach (var below in All<T>(child))
                yield return below;
        }
    }

    /// <summary>2026-12-17 ユーザー希望「できれば全ての画面で統一してほしい」: どの画面でも同じボタンが同じ場所に出て、使えないものは淡色。</summary>
    [Fact]
    public void Bar_IsTheSameOnEveryPage() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        while (shell.IsScanning) // 隠していたメディアを出すと走査する（その間、再走査の場所は「中止」になる）
            await Task.Delay(10);
        var view = new ShellView { DataContext = shell };
        string[] buttons = ["NewButton", "SortMenuButton", "GroupMenuButton", "ViewMenuButton", "FilterToggle", "MoreButton", "RescanButton", "DetailsButton"];
        string[] fixedParts = ["SidebarToggleButton", "AddressBar", "GallerySearchBox", .. buttons];
        FrameworkElement Part(string name) => (FrameworkElement)view.FindPart(name)!;
        Dictionary<string, double> Look(string page)
        {
            shell.SelectedNav = Nav(shell, page);
            UiThread.Layout(view, 1280, 800);
            return fixedParts.Where(name => IsShown(Part(name))).ToDictionary(name => name, name => Math.Round(Part(name).TranslatePoint(new Point(), view).X, 1));
        }
        string[] Usable() => [.. buttons.Where(name => Part(name).IsEnabled)];

        var all = Look("動画");
        Assert.Equal(fixedParts, all.Keys);
        Assert.Equal(fixedParts.Except(["AddressBar", "GallerySearchBox", "SidebarToggleButton"]), buttons.OrderBy(n => all[n]));
        foreach (var page in new[] { "ホーム", "フォルダー", "メディア別", "作者別", "サイト", "新着の整理", "バックアップ", "重複", "スマホから見る", "即売会", "撮影会", "データの救出", "設定", ShellViewModel.TagsLabel })
        {
            var parts = Look(page);
            Assert.Equal((page, 0), (page, buttons.Except(parts.Keys).Count()));
            Assert.All(parts, p => Assert.Equal((page, p.Key, all[p.Key]), (page, p.Key, p.Value)));
        }
        Assert.Equal(["NewButton", "ViewMenuButton", "FilterToggle", "MoreButton"], Usable()); // タグの一覧で使えるのは、大きさと絞り込みだけ
        Look("新着の整理");
        string[] tools = ["SortMenuButton", "GroupMenuButton", "ViewMenuButton", "FilterToggle"];
        Assert.Equal(tools, Usable().Intersect(tools)); // 2026-12-23: 新着の整理でも、並べ替え・グループ・表示・フィルターを使える

        // 条件の段は、絞り込んでいる間だけ出す（一覧とタグの一覧で同じ段）。フォルダー画面では絞り込めない
        bool HasFilterRow() => All<Button>(view).Any(b => ReferenceEquals(b.Command, shell.ToggleFavoritesOnlyCommand) && IsShown(b));
        foreach (var page in new[] { "動画", ShellViewModel.TagsLabel })
        {
            Look(page);
            Assert.False(HasFilterRow());
            shell.FavoritesOnly = true;
            Look(page);
            Assert.True(HasFilterRow());
            shell.FavoritesOnly = false;
        }
        Look("フォルダー");
        Assert.DoesNotContain("FilterToggle", Usable());
    });

    /// <summary>2026-12-16: タグの一覧は、設定の「タグ」のボタンから開く。選ばれて見えているサイドバーの「設定」を押すと、設定の「タグ」に戻る。</summary>
    [Fact]
    public void TagList_OpensFromTheSettings_AndTheSettingsRowGoesBack() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        var view = new ShellView { DataContext = shell };
        shell.SelectedNav = Nav(shell, "設定");
        shell.SettingsSection = "ライブラリ"; // はじめの節は「機能」（2026-12-19）
        UiThread.Layout(view, 1280, 800);
        var open = (Button)view.FindPart("OpenTagListButton")!;
        Assert.True(IsShown(open));
        open.Command.Execute(open.CommandParameter);
        UiThread.Layout(view, 1280, 800);

        Assert.True(shell.IsTagsPage);
        var bar = Assert.Single(All<Border>(view), b => b.Name == "AddressBar");
        Assert.Equal(["設定", "タグの一覧", "すべて"], All<Button>(bar).Where(b => IsShown(b) && ReferenceEquals(b.Style, view.Nav.FindResource("CrumbButton"))).Select(b => b.Content as string));
        var row = (ListBoxItem)((ListBox)view.FindPart("FooterNavList")!).ItemContainerGenerator.ContainerFromIndex(0);
        Assert.True(row.IsSelected);
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Assert.Equal((true, "ライブラリ"), (shell.IsSettingsPage, shell.SettingsSection));
    });

    /// <summary>切り取り・名前の変更・ごみ箱へのボタンは、選ぶと使えるようになる（キーと同じ操作）。</summary>
    [Fact]
    public void FileButtons_FollowTheSelection() => UiThread.Run(async () =>
    {
        var shell = Shell();
        while (shell.IsScanning) // 走査中は、名前の変更・削除ができない
            await Task.Delay(10);
        (bool Copy, bool Rename, bool Delete) State() => (shell.CanCopySelection, shell.CanRenameSelection, shell.CanDeleteSelection);
        shell.SelectedNav = Nav(shell, "ホーム");
        Assert.Equal((false, false, false), State());

        shell.SelectedNav = Nav(shell, "動画");
        shell.SetGroupByCommand.Execute(GroupBy.None);
        shell.SelectedItem = null;
        Assert.Equal((false, false, false), State());
        var changed = new List<string?>();
        shell.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        shell.SelectedItem = shell.Items.OfType<WorkRow>().First();
        Assert.Equal((true, true, true), State());
        Assert.Contains(nameof(ShellViewModel.CanDeleteSelection), changed);
        Assert.Same(shell.RenameCommand, shell.RenameSelectionAction);
        Assert.Same(shell.DeleteCommand, shell.DeleteSelectionAction);
    });

    [Fact]
    public void CollectPages_HaveNoFilterRow()
    {
        var shell = Shell();
        foreach (var page in new[] { "サイト", "スマホから見る", "即売会", "撮影会", "データの救出" })
        {
            shell.SelectedNav = Nav(shell, page);
            Assert.Equal((page, false), (page, shell.CanShowFilters));
        }
    }

    /// <summary>2026-12-17 ユーザー希望「プルダウンでメニューが出るように」: フィルターのボタンはメニューを出し、選んだ条件は札になる。札を押すと外れる。</summary>
    [Fact]
    public void FilterMenu_SetsTheConditions_AndTheChipsRemoveThem() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        shell.SelectedNav = Nav(shell, "動画");
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var menu = (ContextMenu)view.Nav.FindResource("FilterMenu");
        menu.DataContext = shell;
        MenuItem Item(string header) => menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, header));
        string[] Chips()
        {
            UiThread.Layout(view, 1280, 800);
            return [.. All<Button>(view).Where(b => Equals(b.ToolTip, "この条件を外す") && b.Content is string && IsShown(b)).Select(b => (string)b.Content)];
        }

        Assert.Empty(Chips());
        Item("お気に入りのみ").IsChecked = true;
        Item("R18").IsChecked = false;
        shell.MediaFilters[0].IsChecked = true;
        Assert.Equal((true, false, true), (shell.FavoritesOnly, shell.ShowR18, shell.ShowFilterRow));
        Assert.Equal(["お気に入りのみ", "年齢区分: 未分類・一般・R15", "メディア: " + shell.MediaFilters[0].Name], Chips());

        shell.ClearAgeFilterCommand.Execute(null);
        shell.ClearMediaFilterCommand.Execute(null);
        Assert.Equal(["お気に入りのみ"], Chips());
        shell.ClearFiltersCommand.Execute(null);
        Assert.Empty(Chips());
        Assert.False(shell.ShowFilterRow);
    });

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;
        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
