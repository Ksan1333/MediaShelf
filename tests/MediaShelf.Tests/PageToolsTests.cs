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

    [Fact]
    public void Tools_KeepTheirPlaces_AndAreGoneWhereNothingWorks() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        while (shell.IsScanning) // 隠していたメディアを出すと走査する（その間、再走査の場所は「中止」になる）
            await Task.Delay(10);
        var view = new ShellView { DataContext = shell };
        string[] buttons = ["FilterToggle", "SortMenuButton", "GroupMenuButton", "ViewMenuButton", "RescanButton"];
        (Dictionary<string, double> Tools, double CrumbRight) Look(string page)
        {
            shell.SelectedNav = Nav(shell, page);
            UiThread.Layout(view, 1280, 800);
            var bar = Assert.Single(All<Border>(view), b => ReferenceEquals(b.Style, view.Bar.FindResource("CrumbBar")) && IsShown(b));
            return (buttons.Select(name => (Name: name, Button: (FrameworkElement)view.FindPart(name)!)).Where(b => IsShown(b.Button))
                    .ToDictionary(b => b.Name, b => Math.Round(b.Button.TranslatePoint(new Point(), view).X, 1)),
                Math.Round(bar.TranslatePoint(new Point(bar.ActualWidth, 0), view).X, 1));
        }

        var (all, crumb) = Look("動画");
        Assert.Equal(buttons, all.Keys);
        var right = all["RescanButton"] + ((FrameworkElement)view.FindPart("RescanButton")!).ActualWidth;
        Assert.True(crumb < all["FilterToggle"]);

        void Check(string page, double crumbRight, params string[] shown)
        {
            var (tools, end) = Look(page);
            Assert.Equal((page, string.Join(" ", shown)), (page, string.Join(" ", tools.Keys)));
            Assert.All(tools, t => Assert.Equal((page, t.Key, all[t.Key]), (page, t.Key, t.Value)));
            Assert.Equal((page, crumbRight), (page, end));
        }
        Check("メディア別", crumb, buttons);
        Check("フォルダー", crumb, buttons); // 再走査は、使えないフォルダーでも薄く出しておく
        string[] Faint() => [.. buttons.Where(name => !((FrameworkElement)view.FindPart(name)!).IsEnabled)];
        Check("新着の整理", crumb, buttons); // 使えないものは、淡色で同じ場所に残す
        Assert.Contains("FilterToggle", Faint());
        Assert.DoesNotContain("SortMenuButton", Faint());
        Check(ShellViewModel.TagsLabel, crumb, buttons);
        Assert.Equal(buttons.Skip(1), Faint()); // タグの一覧で使えるのは、絞り込みだけ
        Check("ホーム", Math.Round(all["RescanButton"] - 10, 1), "RescanButton");
        Check("作者別", Math.Round(all["RescanButton"] - 10, 1), "RescanButton");
        foreach (var page in new[] { "バックアップ", "重複", "設定" })
            Check(page, Math.Round(right, 1));

        // 絞り込みの段は、絞り込みのボタンで出し入れする（一覧とタグの一覧は別の段）
        bool HasFilterRow() => All<Button>(view).Any(b => ReferenceEquals(b.Command, shell.ToggleFavoritesOnlyCommand) && IsShown(b));
        foreach (var page in new[] { "動画", ShellViewModel.TagsLabel })
        {
            Look(page);
            Assert.False(HasFilterRow());
            shell.ToggleFilterBarCommand.Execute(null);
            Look(page);
            Assert.True(HasFilterRow());
            shell.ToggleFilterBarCommand.Execute(null);
            Look(page);
            Assert.False(HasFilterRow());
        }
    });

    /// <summary>2026-12-16: タグの一覧は、設定の「タグ」のボタンから開く。選ばれて見えているサイドバーの「設定」を押すと、設定の「タグ」に戻る。</summary>
    [Fact]
    public void TagList_OpensFromTheSettings_AndTheSettingsRowGoesBack() => UiThread.Run(async () =>
    {
        await Task.Yield();
        var shell = Shell();
        var view = new ShellView { DataContext = shell };
        shell.SelectedNav = Nav(shell, "設定");
        UiThread.Layout(view, 1280, 800);
        var open = (Button)view.FindPart("OpenTagListButton")!;
        Assert.True(IsShown(open));
        open.Command.Execute(open.CommandParameter);
        UiThread.Layout(view, 1280, 800);

        Assert.True(shell.IsTagsPage);
        var bar = Assert.Single(All<Border>(view), b => ReferenceEquals(b.Style, view.Bar.FindResource("CrumbBar")) && IsShown(b));
        Assert.Equal(["設定", "タグの一覧", "すべて"], All<Button>(bar).Where(b => ReferenceEquals(b.Style, view.Bar.FindResource("CrumbButton"))).Select(b => b.Content as string));
        var row = (ListBoxItem)((ListBox)view.FindPart("FooterNavList")!).ItemContainerGenerator.ContainerFromIndex(0);
        Assert.True(row.IsSelected);
        row.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonUpEvent });
        Assert.Equal((true, "メディア"), (shell.IsSettingsPage, shell.SettingsSection));
    });

    [Fact]
    public void CollectPages_HaveNoTools()
    {
        var shell = Shell();
        foreach (var page in new[] { "サイト", "ダウンロード", "スマホから見る", "コミケモード" })
        {
            shell.SelectedNav = Nav(shell, page);
            Assert.Equal((page, false, false), (page, shell.HasPageTools, shell.CanShowFilters));
        }
    }

    /// <summary>絞り込みのボタンは、絞り込んでいる間も段を隠せる（前は、押しても何も変わらなかった）。印は残り、絞り込みを変えるとまた出る。</summary>
    [Fact]
    public void FilterButton_HidesTheRow_EvenWhileFiltering()
    {
        var shell = Shell();
        shell.SelectedNav = Nav(shell, "動画");
        (bool Row, bool Lit) State() => (shell.ShowGalleryFilterRow, shell.IsFilterLit);
        void Press() => shell.ToggleFilterBarCommand.Execute(null);

        Assert.Equal((false, false), State());
        Press();
        Assert.Equal((true, true), State());
        Press();
        Assert.Equal((false, false), State());

        shell.FavoritesOnly = true; // 開いていなくても、絞り込むと出る
        Assert.Equal((true, true), State());
        Press();
        Assert.Equal((false, true), State());
        Press();
        Assert.Equal((true, true), State());
        Press();
        shell.ShowR18 = false; // 隠したあとで絞り込みを変えた
        Assert.Equal((true, true), State());

        Press();
        shell.ClearFiltersCommand.Execute(null);
        Assert.Equal((false, false), State());
        shell.FavoritesOnly = true; // 前に隠したことは引きずらない
        Assert.Equal((true, true), State());

        shell.SelectedNav = Nav(shell, "設定");
        Assert.Equal((false, false), State());
    }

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
