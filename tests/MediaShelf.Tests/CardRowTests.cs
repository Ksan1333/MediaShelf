using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// カード表示の行（2026-12-15）: スクロールで行が使い回されたとき、カードの部品は作り直さずに中身だけを差し替える。
/// 差し替えたあとに、前の作品の名前・選んだ印・カードの数が残らないことを確かめる。ファイル名はすべて架空。
/// </summary>
public sealed class CardRowTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public CardRowTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var root = _temp.Combine("E", "Library", "架空の棚");
        Directory.CreateDirectory(root);
        for (var i = 0; i < 600; i++)
            File.WriteAllBytes(Path.Combine(root, $"架空の動画{i:D4}.mp4"), [1, 2, 3]);
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private (ShellViewModel Shell, ItemsControl List, Action Layout) Show()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        TestShell.Flat(shell).GroupBy = GroupBy.None;
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var view = new ShellView { DataContext = shell };
        void Layout()
        {
            view.Measure(new Size(1280, 800));
            view.Arrange(new Rect(0, 0, 1280, 800));
            view.UpdateLayout();
        }
        Layout();
        Assert.True(shell.ShowCardList);
        return (shell, (ItemsControl)view.FindName("CardList"), Layout);
    }

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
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

    /// <summary>行に見えているカード（隠した残りは除く）。</summary>
    private static List<ContentPresenter> Cards(CardRowPanel row) =>
        [.. row.Children.Cast<ContentPresenter>().Where(c => c.Visibility == Visibility.Visible)];

    private static FrameworkElement Part(ContentPresenter card, string name) => All<FrameworkElement>(card).Single(e => e.Name == name);

    /// <summary>カードに出ている名前（名前の欄の文字）。</summary>
    private static string Title(ContentPresenter card) =>
        All<TextBlock>(card).Single(t => t.FontWeight == FontWeights.SemiBold && t.ToolTip is string).Text;

    [Fact]
    public void Scrolling_ReusesTheParts_AndShowsTheRightWorks() => OnUi(() =>
    {
        var (shell, list, layout) = Show();
        var scroller = All<ScrollViewer>(list).First();
        var made = All<CardRowPanel>(list).SelectMany(Cards).Select(c => VisualTreeHelper.GetChild(c, 0)).ToHashSet();
        Assert.NotEmpty(made);

        var reused = 0;
        for (var page = 0; page < 8; page++)
        {
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset + 600);
            layout();
            foreach (var row in All<CardRowPanel>(list))
            {
                var items = ((CardRow)row.DataContext).Items;
                var cards = Cards(row);
                Assert.Equal(items, cards.Select(c => c.Content)); // 行の作品が、左から順に
                foreach (var (card, item) in cards.Zip(items))
                {
                    Assert.Equal(((WorkRow)item).DisplayName, Title(card)); // 前の作品の名前が残らない
                    if (made.Contains(VisualTreeHelper.GetChild(card, 0)))
                        reused++;
                }
            }
        }
        Assert.True(scroller.VerticalOffset > 3000);
        Assert.True(reused > 50, $"使い回した部品 {reused}"); // 前はスクロールのたびに全部作り直していた（0 になる）
    });

    [Fact]
    public void AShorterRow_HidesTheRest_AndTheSelectionMarkDoesNotStay() => OnUi(() =>
    {
        var (shell, list, layout) = Show();
        var row = All<CardRowPanel>(list).First();
        var full = row.Items!;
        Assert.True(full.Count > 3);
        var works = shell.Works;
        works[1].IsSelected = true;
        layout();
        Assert.Equal(Visibility.Visible, Part(Cards(row)[1], "SelectionMark").Visibility);

        row.Items = [works[300], works[301]]; // グループの最後の短い行
        layout();
        Assert.Equal([works[300], works[301]], Cards(row).Select(c => c.Content));
        Assert.Equal([works[300].DisplayName, works[301].DisplayName], Cards(row).Select(Title));
        Assert.All(Cards(row), c => Assert.Equal(Visibility.Collapsed, Part(c, "SelectionMark").Visibility));
        Assert.Equal(Cards(row).Sum(c => c.DesiredSize.Width), row.DesiredSize.Width); // 隠したカードは場所を取らない

        row.Items = full;
        layout();
        Assert.Equal(full, Cards(row).Select(c => c.Content));
        Assert.Equal(Visibility.Visible, Part(Cards(row)[1], "SelectionMark").Visibility);
    });

    [Fact]
    public void FoldersAndWorks_InTheSamePlace_UseTheirOwnLook() => OnUi(() =>
    {
        var (shell, list, layout) = Show();
        var row = All<CardRowPanel>(list).First();
        var folder = new FolderItem(FolderLocation.OnDisk(_temp.Combine("E", "Library", "架空の棚")), "架空の棚", 600, 0);
        row.Items = [folder, shell.Works[0]];
        layout();
        Assert.Equal(["架空の棚", shell.Works[0].DisplayName], Cards(row).Select(Title));
        row.Items = [shell.Works[0], folder]; // 同じ場所が、フォルダーから作品に変わる
        layout();
        Assert.Equal([shell.Works[0].DisplayName, "架空の棚"], Cards(row).Select(Title));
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
