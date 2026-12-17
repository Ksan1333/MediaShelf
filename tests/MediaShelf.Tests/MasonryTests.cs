using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>段組みの表示（2026-12-15）: 絵の縦横比のまま詰めて並べる。ファイル名はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class MasonryTests : IDisposable
{
    private const int Count = 600;
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public MasonryTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        var root = _temp.Combine("E", "Library", "架空の棚");
        Directory.CreateDirectory(root);
        for (var i = 0; i < Count; i++)
            File.WriteAllBytes(Path.Combine(root, $"架空の動画{i:D4}.mp4"), [1, 2, 3]);
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: settings);
        if (settings is null)
            TestShell.Flat(shell).GroupBy = GroupBy.None;
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    private static BitmapSource Picture(int width, int height) =>
        BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, new byte[width * height], width);

    private static (MasonryPanel Panel, ScrollViewer Scroller, Action Layout) Show(ShellViewModel shell)
    {
        var view = new ShellView { DataContext = shell };
        void Layout() => UiThread.Layout(view, 1280, 800);
        Layout();
        var list = (ItemsControl)view.FindPart("MasonryList")!;
        Assert.Equal(Visibility.Visible, list.Visibility);
        return (Find<MasonryPanel>(list)!, Find<ScrollViewer>(list)!, Layout);
    }

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        body();
    });

    private static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as T ?? Find<T>(child)) is { } found)
                return found;
        }
        return null;
    }

    private static double TopOnScreen(MasonryPanel panel, int index) => panel.PlaceOf(index).Y - panel.VerticalOffset;

    [Fact]
    public void Tiles_KeepTheShapeOfTheImage_AndDoNotOverlap() => OnUi(() =>
    {
        var shell = Shell();
        shell.ShowMasonryCommand.Execute(null);
        // 縦長・横長・正方形を混ぜる
        for (var i = 0; i < shell.Works.Count; i++)
            shell.ImageShapes.Remember(shell.Works[i], (i % 3) switch { 0 => Picture(100, 150), 1 => Picture(160, 90), _ => Picture(80, 80) });
        var (panel, _, _) = Show(shell);

        Assert.True(panel.Columns > 2);
        Assert.Equal(Count, shell.MasonryItems.Count);
        var places = Enumerable.Range(0, Count).Select(panel.PlaceOf).ToList();
        Assert.Equal(Math.Round(panel.ColumnWidth * 1.5), places[0].Height);
        Assert.Equal(Math.Round(panel.ColumnWidth * 90 / 160), places[1].Height);
        foreach (var column in places.GroupBy(p => p.X))
        {
            var down = column.ToList();
            for (var i = 1; i < down.Count; i++)
                Assert.Equal(down[i - 1].Bottom + ShellViewModel.MasonryGap, down[i].Top, 3); // すき間なく、重ならない
        }
        // 列の下端がほぼそろう（いちばん背の高い絵 1 枚分より離れない）
        var bottoms = places.GroupBy(p => p.X).Select(c => c.Max(p => p.Bottom)).ToList();
        Assert.Equal(panel.Columns, bottoms.Count);
        Assert.True(bottoms.Max() - bottoms.Min() <= panel.ColumnWidth * 1.5 + ShellViewModel.MasonryGap);
        Assert.True(VisualTreeHelper.GetChildrenCount(panel) < Count / 2, "画面の外まで全部作っている");
    });

    [Fact]
    public void LearningShapes_KeepsWhatIsOnScreen() => OnUi(() =>
    {
        var shell = Shell();
        shell.ShowMasonryCommand.Execute(null);
        var (panel, scroller, layout) = Show(shell);
        scroller.ScrollToVerticalOffset(4000);
        layout();
        Assert.Equal(4000, panel.VerticalOffset);
        var first = Enumerable.Range(0, Count).First(i => panel.PlaceOf(i).Bottom > panel.VerticalOffset);
        var before = TopOnScreen(panel, first);

        for (var i = 0; i < first; i++)
            shell.ImageShapes.Remember(shell.Works[i], Picture(100, 180)); // 上のほうの絵が、見込みより背が高かった
        panel.InvalidateLayout();
        layout();

        Assert.True(panel.VerticalOffset > 4000);
        Assert.Equal(before, TopOnScreen(panel, first), 3);
    });

    [Fact]
    public void SelectingAnItemOffScreen_CanBeRevealed_AndScrollingReusesTiles() => OnUi(() =>
    {
        var shell = Shell();
        shell.ShowMasonryCommand.Execute(null);
        var (panel, scroller, layout) = Show(shell);

        panel.BringIndexIntoViewPublic(500);
        layout();

        Assert.InRange(TopOnScreen(panel, 500), 0, scroller.ViewportHeight - panel.PlaceOf(500).Height);
        for (var offset = 0; offset < panel.ExtentHeight; offset += 700)
        {
            scroller.ScrollToVerticalOffset(offset);
            layout();
            // 見えているところに、その位置の作品が描かれている
            for (var c = 0; c < VisualTreeHelper.GetChildrenCount(panel); c++)
            {
                var tile = (ContentPresenter)VisualTreeHelper.GetChild(panel, c);
                var index = shell.MasonryItems.IndexOf(tile.Content);
                Assert.Equal(TopOnScreen(panel, index), tile.TranslatePoint(default, panel).Y, 1);
            }
        }
    });

    [Fact]
    public void ChangingThePlace_StartsFromTheTop_AndListViewStillWorks() => OnUi(() =>
    {
        var shell = Shell();
        shell.ShowMasonryCommand.Execute(null);
        var (panel, scroller, layout) = Show(shell);
        scroller.ScrollToVerticalOffset(3000);
        layout();

        shell.SelectedNav = shell.NavItems.First(n => n.Media?.Name == "動画");
        shell.GroupBy = GroupBy.None;
        shell.ShowMasonryCommand.Execute(null);
        layout();
        Assert.Equal(0, panel.VerticalOffset);

        shell.ShowListCommand.Execute(null);
        Assert.False(shell.ShowMasonryList);
        Assert.True(shell.ShowDetailList);
        shell.ShowGridCommand.Execute(null);
        Assert.True(shell.ShowCardList);
        Assert.False(shell.IsMasonryShown);
    });

    /// <summary>別の場所を開いたときは、見えている分だけを先に作り、前後の分は画面に出たあとで作る（2026-12-16: 前は 2 倍を一度に作っていて、開くのが遅かった）。</summary>
    [Fact]
    public void OpeningAPlace_MakesOnlyWhatIsVisibleFirst() => OnUi(() =>
    {
        var shell = Shell();
        shell.ShowMasonryCommand.Execute(null);
        var view = new ShellView { DataContext = shell };
        LayoutOnce(); // あとに回した仕事（Background）は、まだ動かない
        var panel = Find<MasonryPanel>((ItemsControl)view.FindPart("MasonryList")!)!;
        var visible = Enumerable.Range(0, Count).Where(i => panel.PlaceOf(i).Top < panel.ViewportHeight).ToList();
        Assert.Equal(visible, Made());

        UiThread.Layout(view, 1280, 800);
        Assert.Equal(Enumerable.Range(0, Count).Where(i => panel.PlaceOf(i).Top < panel.ViewportHeight * 2), Made());

        panel.SetVerticalOffset(2000); // 同じ場所の中で送ったときは、はじめから前後の分も作る
        LayoutOnce();
        Assert.True(panel.PlaceOf(Made()[^1]).Top > 2000 + panel.ViewportHeight * 1.5);
        Assert.True(panel.PlaceOf(Made()[0]).Top < 2000 - panel.ViewportHeight / 4);

        void LayoutOnce()
        {
            view.Measure(new Size(1280, 800));
            view.Arrange(new Rect(0, 0, 1280, 800));
            view.UpdateLayout();
        }

        List<int> Made() => [.. Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(panel)).Select(c => shell.MasonryItems.IndexOf(((ContentPresenter)VisualTreeHelper.GetChild(panel, c)).Content)).Order()];
    });

    [Fact]
    public void Masonry_IsRemembered() => OnUi(() =>
    {
        var store = new ViewSettingsStore(_temp.Combine("data", "view.json"));
        Shell(store).ShowMasonryCommand.Execute(null);

        Assert.True(new ViewSettingsStore(_temp.Combine("data", "view.json")).Load().Masonry);
        var again = Shell(store);
        Assert.True(again.IsMasonryShown);
        again.SetCardSizeCommand.Execute(CardSize.Large); // 大きさを変えても段組みのまま
        Assert.True(again.IsMasonryShown);
        Assert.Equal("段組み（大）", again.ViewModeLabel);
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
