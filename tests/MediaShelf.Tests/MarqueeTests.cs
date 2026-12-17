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

/// <summary>ドラッグで囲んで選ぶ（2026-12-17）: カード・段組み・詳細。ファイル名はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class MarqueeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public MarqueeTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        Directory.CreateDirectory(_temp.Combine("E", "Library", "架空の棚"));
        for (var i = 0; i < 200; i++)
            File.WriteAllBytes(_temp.Combine("E", "Library", "架空の棚", $"架空の動画{i:D4}.mp4"), [1, 2, 3]);
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private (ShellViewModel Shell, WorkListPane List, ItemsControl Items, Action Layout) Show(string part, Action<ShellViewModel>? arrange = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs());
        TestShell.Flat(shell).GroupBy = GroupBy.None;
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        arrange?.Invoke(shell);
        var view = new ShellView { DataContext = shell };
        void Layout() => UiThread.Layout(view, 1280, 800);
        Layout();
        return (shell, view.List, (ItemsControl)view.FindPart(part)!, Layout);
    }

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield();
        body();
    });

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

    private static Rect PlaceOf(ItemsControl list, GalleryItem item)
    {
        var part = All<FrameworkElement>(list).First(e => ReferenceEquals(e.DataContext, item) && (e is ListViewItem || e.Name == "Card"));
        return part.TransformToAncestor(All<ScrollViewer>(list).First()).TransformBounds(new Rect(part.RenderSize));
    }

    private static bool Press(WorkListPane pane, ItemsControl list, DependencyObject source, Point at) =>
        pane.ArmMarquee(source, to => All<ScrollViewer>(list).First().TranslatePoint(at, (UIElement)to));

    [Fact]
    public void Cards_InsideTheBox_AreChosen() => OnUi(() =>
    {
        var (shell, pane, list, _) = Show("CardList");
        var viewer = All<ScrollViewer>(list).First();
        var first = PlaceOf(list, shell.Works[0]);
        var start = new Point(first.Left - 6, first.Top + 4); // 一覧の左の余白

        Assert.True(Press(pane, list, viewer, start));
        Assert.False(pane.MoveMarquee(start + new Vector(1, 1), ModifierKeys.None)); // 手の震えでは始めない
        var third = PlaceOf(list, shell.Works[2]);
        Assert.True(pane.MoveMarquee(new Point(third.Left + 5, third.Top + 20), ModifierKeys.None));
        Assert.Equal([shell.Works[0], shell.Works[1], shell.Works[2]], shell.Works.Where(w => w.IsSelected));
        Assert.True(pane.MoveMarquee(new Point(third.Left - 30, third.Top + 20), ModifierKeys.None)); // 戻すと外れる
        Assert.True(pane.EndMarquee(cancel: false));
        Assert.Equal(2, shell.SelectionCount);
        Assert.Same(shell.Works[0], shell.SelectedItem);
        Assert.Equal([shell.Works[0], shell.Works[1]], shell.SelectedWorks);

        // Ctrl は逆に、Shift は足す
        var second = PlaceOf(list, shell.Works[1]);
        Press(pane, list, viewer, new Point(second.Left - 6, second.Top + 4));
        pane.MoveMarquee(new Point(third.Left + 5, third.Top + 20), ModifierKeys.Control);
        pane.EndMarquee(cancel: false);
        Assert.Equal([shell.Works[0], shell.Works[2]], shell.SelectedWorks);
        Press(pane, list, viewer, new Point(second.Left - 6, second.Top + 4));
        pane.MoveMarquee(new Point(second.Left + 5, second.Top + 20), ModifierKeys.Shift);
        pane.EndMarquee(cancel: false);
        Assert.Equal([shell.Works[0], shell.Works[1], shell.Works[2]], shell.SelectedWorks);

        // Esc で元に戻る
        Press(pane, list, viewer, start);
        pane.MoveMarquee(new Point(first.Left + 5, first.Top + 20), ModifierKeys.None);
        Assert.Equal(1, shell.SelectionCount);
        Assert.True(pane.EndMarquee(cancel: true));
        Assert.Equal(3, shell.SelectionCount);
    });

    [Fact]
    public void PressingACard_IsStillAFileDrag() => OnUi(() =>
    {
        var (shell, pane, list, _) = Show("CardList");
        var card = All<Border>(list).First(b => b.Name == "Card");
        var at = PlaceOf(list, shell.Works[0]);
        Assert.False(Press(pane, list, All<Image>(card).First(), new Point(at.Left + 20, at.Top + 20)));
        Assert.False(pane.IsMarqueeArmed);
    });

    [Theory]
    [InlineData("CardList")]
    [InlineData("MasonryList")]
    [InlineData("WorkListView")]
    public void ScrollingWhileDragging_MissesNothing(string part) => OnUi(() =>
    {
        var (shell, pane, list, _) = Show(part, s =>
        {
            if (part == "MasonryList")
                s.ShowMasonryCommand.Execute(null);
            else if (part == "WorkListView")
                s.ShowListCommand.Execute(null);
        });
        var viewer = All<ScrollViewer>(list).First();
        var first = PlaceOf(list, shell.Works[0]);
        var start = part == "WorkListView" ? new Point(first.Right - 40, first.Top + 3) : new Point(first.Left - 6, first.Top + 4);
        Assert.True(Press(pane, list, part == "WorkListView" ? All<ListViewItem>(list).First() : viewer, start));
        var bottom = new Point(viewer.ViewportWidth - 4, viewer.ViewportHeight + 60);
        Assert.True(pane.MoveMarquee(bottom, ModifierKeys.None));
        var seen = shell.SelectionCount;
        for (var i = 0; i < 40; i++)
            pane.ScrollMarquee();
        Assert.True(shell.SelectionCount > seen + 10, $"{seen} → {shell.SelectionCount}");
        // いちばん上から、途切れずに選ばれている
        var order = part == "MasonryList" ? shell.MasonryItems.OfType<WorkRow>().ToList() : [.. shell.Works];
        Assert.Equal(shell.SelectionCount, order.TakeWhile(w => w.IsSelected).Count());
        pane.EndMarquee(cancel: false);
        Assert.Equal(shell.SelectionCount, shell.SelectedWorks.Count);
        Assert.True(shell.SelectionCount > seen + 10);
    });

    [Fact]
    public void Rows_StartFromBesideTheName_NotFromTheName() => OnUi(() =>
    {
        var (shell, pane, list, _) = Show("WorkListView", s => s.ShowListCommand.Execute(null));
        var row = All<ListViewItem>(list).First();
        var name = All<TextBlock>(row).First(t => t.Text == shell.Works[0].DisplayName);
        var viewer = All<ScrollViewer>(list).First();
        var left = name.TranslatePoint(new Point(), viewer);
        Assert.False(Press(pane, list, name, left + new Vector(8, 5)));
        Assert.True(Press(pane, list, row, left + new Vector(name.ActualWidth + 10, 5)));
        pane.EndMarquee(cancel: false);
        shell.SelectedItem = shell.Works[0];
        Assert.False(Press(pane, list, row, left + new Vector(name.ActualWidth + 10, 5))); // 選んである行は、どこからでもファイルのドラッグ
    });

    private sealed class NullOpener : IFileOpener
    {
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
