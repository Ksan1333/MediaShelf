using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>カード表示・段組みのキー操作（2026-12-15）: 矢印・Home / End・PageUp / PageDown・Shift・Enter。ファイル名はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class GalleryKeysTests : IDisposable
{
    private const int Invisible = unchecked((int)0x80000000); // WS_POPUP（WS_VISIBLE なし）
    private const int Count = 300;
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly RecordingOpener _opener = new();

    public GalleryKeysTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        for (var i = 0; i < Count; i++)
        {
            var folder = _temp.Combine("E", "Library", $"架空の棚{i % 7}");
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"架空の動画{i:D4}.mp4"), [1, 2, 3]);
        }
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    // ---- 行の動き方（部品なし） ----

    private static FolderItem Item(string name) => new(FolderLocation.OnDisk(@"C:\架空\" + name), name, 1, 0);

    /// <summary>見出し A（4 枚・4 枚・2 枚）と見出し B（1 枚）。</summary>
    private static (List<GalleryRow> Rows, GalleryItem[] Items) Sample()
    {
        var items = Enumerable.Range(0, 11).Select(i => (GalleryItem)Item($"項目{i}")).ToArray();
        return ([
            new GroupHeaderRow("A", 10, false, null), new CardRow(items[..4]), new CardRow(items[4..8]), new CardRow(items[8..10]),
            new GroupHeaderRow("閉じたグループ", 5, true, null),
            new GroupHeaderRow("B", 1, false, null), new CardRow(items[10..]),
        ], items);
    }

    private static int[] Walk(int from, params Key[] keys)
    {
        var (rows, items) = Sample();
        var column = -1;
        var now = items[from];
        return [.. keys.Select(key =>
        {
            now = GalleryMove.InRows(rows, now, key, page: 2, ref column)!;
            return Array.IndexOf(items, now);
        })];
    }

    [Fact]
    public void Arrows_GoThroughTheRows()
    {
        Assert.Equal([1, 2, 3, 4], Walk(0, Key.Right, Key.Right, Key.Right, Key.Right)); // 行の端で次の行へ
        Assert.Equal([3, 2], Walk(4, Key.Left, Key.Left));
        Assert.Equal([10, 10], Walk(9, Key.Right, Key.Right)); // 見出しを飛ばす。最後で止まる
        Assert.Equal([9], Walk(10, Key.Left));
        Assert.Equal([0, 0], Walk(0, Key.Left, Key.Up)); // 先頭で止まる
    }

    [Fact]
    public void UpAndDown_KeepTheColumn_ThroughShortRows()
    {
        // 4 列目から下へ: 2 枚の行・1 枚の行では右端。上へ戻ると元の列
        Assert.Equal([7, 9, 10, 10, 9, 7, 3], Walk(3, Key.Down, Key.Down, Key.Down, Key.Down, Key.Up, Key.Up, Key.Up));
        // 途中で ←→ を押したら、その列から
        Assert.Equal([7, 9, 8, 4], Walk(3, Key.Down, Key.Down, Key.Left, Key.Up));
    }

    [Fact]
    public void HomeEndAndPages()
    {
        Assert.Equal([10, 0], Walk(5, Key.End, Key.Home));
        Assert.Equal([8, 10, 10, 4], Walk(0, Key.PageDown, Key.PageDown, Key.PageDown, Key.PageUp)); // 2 行ずつ。足りなければ端まで
        var (rows, items) = Sample();
        var column = -1;
        Assert.Null(GalleryMove.InRows(rows, null, Key.Down, 1, ref column)); // 何も選んでいない
        Assert.Null(GalleryMove.InRows(rows, Item("ほかの場所"), Key.Down, 1, ref column));
        Assert.Null(GalleryMove.InRows([new GroupHeaderRow("空", 0, false, null)], items[0], Key.End, 1, ref column));
    }

    [Fact]
    public void Typing_FindsTheName()
    {
        GalleryItem[] items = [Item("Apple.zip"), Item("avocado.zip"), Item("Banana.zip"), Item("さくら.zip"), Item("サクランボ.zip"), Item("２巻 Apple.zip")];
        var find = new GalleryFind();
        GalleryItem? now = null;
        int Type(string text, long at) => Array.IndexOf(items, now = find.Type(text, at, items, now) ?? now);

        Assert.Equal(0, Type("a", 0));
        Assert.Equal(1, Type("a", 500)); // 同じ 1 文字は次の項目へ
        Assert.Equal(0, Type("a", 900)); // 終わりまで来たら先頭へ
        Assert.Equal(1, Type("a", 5000)); // 間があいたら打ち始め。今の項目の次から
        Assert.Equal(1, Type("v", 5500)); // 続き（av）
        Assert.Equal(2, Type("b", 9000));
        Assert.Equal(3, Type("サク", 12000)); // ひらがな・カタカナを区別しない
        Assert.Equal(4, Type("ラン", 12500));
        Assert.Equal(5, Type("2", 20000)); // 全角も
        Assert.Equal(2, Type("nan", 30000)); // 始まるものがなければ、途中に含むもの
        Assert.Null(find.Type("ない名前", 40000, items, now));
        Assert.Null(find.Type("a", 50000, [], null));
    }

    // ---- 画面 ----

    [Fact]
    public void Typing_SelectsTheItem_AndScrollsToIt() => OnUi(() =>
    {
        foreach (var masonry in new[] { false, true })
        {
            var (shell, view, layout) = Show(masonry);
            Assert.False(view.List.FindTyped(shell, " ", null)); // 打ち始めの Space は「大きく見る」のまま
            Assert.False(view.List.FindTyped(shell, "架", new TextBox())); // 入力欄の文字は取らない
            Assert.Null(shell.SelectedItem);
            Assert.True(view.List.FindTyped(shell, "架空の動画0250", null));
            layout();
            Assert.Equal("架空の動画0250.mp4", shell.SelectedItem!.DisplayName);
            if (!masonry)
                AssertOnScreen((ItemsControl)view.FindPart("CardList")!, shell.SelectedItem);
            Assert.True(view.List.IsFinding);
            Assert.True(view.List.FindTyped(shell, "ありません", null));
            Assert.Equal("架空の動画0250.mp4", shell.SelectedItem!.DisplayName); // 見つからなければ動かさない
            Assert.Contains("この一覧にありません", shell.StatusText);
        }
    });

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        body();
    });

    private (ShellViewModel Shell, ShellView View, Action Layout) Show(bool masonry = false, GroupBy groupBy = GroupBy.None)
    {
        var shell = new ShellViewModel(_library, _opener, new Dialogs());
        TestShell.Flat(shell).GroupBy = groupBy;
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        if (masonry)
            shell.ShowMasonryCommand.Execute(null);
        var view = new ShellView { DataContext = shell };
        void Layout() => UiThread.Layout(view, 1280, 800);
        Layout();
        return (shell, view, Layout);
    }

    private static T Find<T>(DependencyObject parent) where T : DependencyObject => All<T>(parent).First();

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

    private static bool Press(ShellViewModel shell, ShellView view, Action layout, Key key, ModifierKeys modifiers = ModifierKeys.None)
    {
        var used = view.List.OnGalleryKey(shell, key, modifiers, isRepeat: false);
        layout();
        return used;
    }

    /// <summary>選んだカードが、一覧の見えているところに全部入っている。</summary>
    private static void AssertOnScreen(ItemsControl list, GalleryItem item)
    {
        var scroller = Find<ScrollViewer>(list);
        var card = All<ContentPresenter>(list).First(c => ReferenceEquals(c.Content, item) && c.Visibility == Visibility.Visible);
        var top = card.TranslatePoint(new Point(), scroller).Y;
        Assert.InRange(top, -1, scroller.ViewportHeight);
        Assert.InRange(top + card.ActualHeight, 0, scroller.ViewportHeight + 1);
    }

    [Fact]
    public void Cards_FollowTheKeys_AndStayOnScreen() => OnUi(() =>
    {
        var (shell, view, layout) = Show();
        var list = (ItemsControl)view.FindPart("CardList")!;
        var columns = shell.ColumnCount;
        Assert.True(columns > 3);

        Assert.True(Press(shell, view, layout, Key.Right)); // 何も選んでいない: 見えている最初のカード
        Assert.Same(shell.Works[0], shell.SelectedItem);
        Press(shell, view, layout, Key.Right);
        Press(shell, view, layout, Key.Down);
        Assert.Same(shell.Works[columns + 1], shell.SelectedItem);
        Assert.Single(shell.SelectedWorks); // 前の選択は外れる
        for (var i = 0; i < 12; i++)
            Press(shell, view, layout, Key.Down);
        Assert.Same(shell.Works[13 * columns + 1], shell.SelectedItem);
        AssertOnScreen(list, shell.SelectedItem!);

        var scroller = Find<ScrollViewer>(list);
        var before = scroller.VerticalOffset;
        Press(shell, view, layout, Key.PageDown);
        Assert.True(scroller.VerticalOffset > before);
        AssertOnScreen(list, shell.SelectedItem!);
        Press(shell, view, layout, Key.End);
        Assert.Same(shell.Works[^1], shell.SelectedItem);
        AssertOnScreen(list, shell.SelectedItem!);
        Press(shell, view, layout, Key.Home);
        Assert.Same(shell.Works[0], shell.SelectedItem);
        Assert.Equal(0, scroller.VerticalOffset);
    });

    [Fact]
    public void AfterScrolling_TheFirstKeyPicksWhatIsOnScreen() => OnUi(() =>
    {
        var (shell, view, layout) = Show();
        var list = (ItemsControl)view.FindPart("CardList")!;
        var scroller = Find<ScrollViewer>(list);
        scroller.ScrollToVerticalOffset(1500);
        layout();
        Press(shell, view, layout, Key.Down);
        Assert.NotNull(shell.SelectedItem);
        Assert.NotSame(shell.Works[0], shell.SelectedItem);
        AssertOnScreen(list, shell.SelectedItem!);
        Assert.InRange(scroller.VerticalOffset, 1300, 1700); // いま見ているところから離れない
    });

    [Fact]
    public void Shift_SelectsARange_ThatGrowsAndShrinks() => OnUi(() =>
    {
        var (shell, view, layout) = Show();
        shell.SelectCommand.Execute(shell.Works[2]);
        Press(shell, view, layout, Key.Right, ModifierKeys.Shift);
        Press(shell, view, layout, Key.Right, ModifierKeys.Shift);
        Assert.Equal(shell.Works.Skip(2).Take(3), shell.SelectedWorks);
        Assert.Same(shell.Works[2], shell.SelectedItem); // 起点
        Assert.Same(shell.Works[4], shell.SelectionEnd); // 動かしている側
        Press(shell, view, layout, Key.Left, ModifierKeys.Shift);
        Assert.Equal(shell.Works.Skip(2).Take(2), shell.SelectedWorks);
        Press(shell, view, layout, Key.End, ModifierKeys.Shift);
        Assert.Equal(Count - 2, shell.SelectionCount);

        // Shift なしで押すと、動かしていた側から 1 つ動いて、1 つだけ選ぶ
        shell.SelectCommand.Execute(shell.Works[2]);
        shell.SelectRangeCommand.Execute(shell.Works[5]); // Shift+クリック
        Press(shell, view, layout, Key.Right);
        Assert.Equal([shell.Works[6]], shell.SelectedWorks);
        // Ctrl+クリックで足したあとは、そこから
        shell.ToggleSelectCommand.Execute(shell.Works[20]);
        Press(shell, view, layout, Key.Right);
        Assert.Equal([shell.Works[21]], shell.SelectedWorks);
    });

    [Fact]
    public void Enter_OpensTheSelectedCard() => OnUi(() =>
    {
        var (shell, view, layout) = Show();
        Assert.False(Press(shell, view, layout, Key.Enter)); // 何も選んでいない
        Press(shell, view, layout, Key.Right);
        Press(shell, view, layout, Key.Right);
        Assert.True(Press(shell, view, layout, Key.Enter));
        Assert.Equal(shell.Works[1].DisplayName, Path.GetFileName(Assert.Single(_opener.Opened)));
        Assert.True(view.List.OnGalleryKey(shell, Key.Enter, ModifierKeys.None, isRepeat: true)); // 押したままで何度も開かない
        Assert.Single(_opener.Opened);
        Assert.False(Press(shell, view, layout, Key.Enter, ModifierKeys.Control));
    });

    [Fact]
    public void Headers_AreSkipped() => OnUi(() =>
    {
        var (shell, view, layout) = Show(groupBy: GroupBy.Folder);
        Assert.Equal(7, shell.Rows!.Count(r => r is GroupHeaderRow));
        for (var i = 0; i < 30; i++)
        {
            Assert.True(Press(shell, view, layout, Key.Down));
            Assert.IsType<WorkRow>(shell.SelectedItem);
            AssertOnScreen((ItemsControl)view.FindPart("CardList")!, shell.SelectedItem!);
        }
    });

    [Fact]
    public void Masonry_MovesByPlace() => OnUi(() =>
    {
        var (shell, view, layout) = Show(masonry: true);
        var list = (ItemsControl)view.FindPart("MasonryList")!;
        var panel = Find<MasonryPanel>(list);
        // 縦長・横長・正方形を混ぜる
        for (var i = 0; i < shell.Works.Count; i++)
            shell.ImageShapes.Remember(shell.Works[i], (i * 7 % 5) switch { 0 => Picture(100, 170), 1 or 2 => Picture(160, 90), _ => Picture(80, 80) });
        panel.InvalidateLayout();
        layout();
        Assert.True(panel.Columns > 2);
        Rect Now() => panel.PlaceOf(shell.MasonryItems.IndexOf(shell.SelectedItem!));

        Assert.True(Press(shell, view, layout, Key.Down));
        Assert.Same(shell.Works[0], shell.SelectedItem);
        for (var i = 0; i < 25; i++)
        {
            var before = Now();
            Press(shell, view, layout, Key.Down); // 同じ列の、すぐ下
            Assert.Equal(before.X, Now().X);
            Assert.Equal(before.Bottom + ShellViewModel.MasonryGap, Now().Top, 3);
            Assert.InRange(Now().Top - panel.VerticalOffset, -1, 800);
        }
        var start = Now();
        Press(shell, view, layout, Key.Right); // 隣の列の、同じ高さの絵
        Assert.True(Now().X > start.X);
        var middle = start.Top + start.Height / 2;
        Assert.InRange(middle, Now().Top - ShellViewModel.MasonryGap, Now().Bottom + ShellViewModel.MasonryGap);
        Press(shell, view, layout, Key.Left);
        Assert.Equal(start.X, Now().X);

        Press(shell, view, layout, Key.PageDown);
        Assert.True(Now().Top > start.Bottom);
        Press(shell, view, layout, Key.End);
        Assert.Same(shell.Works[^1], shell.SelectedItem);
        Press(shell, view, layout, Key.Home);
        Assert.Same(shell.Works[0], shell.SelectedItem);
        Assert.Equal(0, panel.VerticalOffset);

        // → を押し続けると、右端から下の段へ続く（高さがばらばらでも、同じところを回らない）。← で同じだけ戻る
        var reached = 0.0;
        for (var i = 0; i < 8; i++)
        {
            for (var c = 1; c < panel.Columns; c++)
            {
                var left = Now().X;
                Press(shell, view, layout, Key.Right);
                Assert.True(Now().X > left);
            }
            Press(shell, view, layout, Key.Right);
            Assert.Equal(0, Now().X);
            Assert.True(Now().Top > reached);
            reached = Now().Top;
        }
        for (var i = 0; i < 8 * panel.Columns; i++)
            Press(shell, view, layout, Key.Left);
        Assert.Same(shell.Works[0], shell.SelectedItem);
    });

    /// <summary>窓が受けたキー（ShellView.OnPreviewKeyDown）から一覧まで届く。</summary>
    [Fact]
    public void Keys_ReachTheList_FromTheWindow() => OnUi(() =>
    {
        var (shell, view, _) = Show();
        using var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 300, Height = 200, WindowStyle = Invisible });
        bool Down(Key key)
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, window, 0, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            view.OnPreviewKeyDown(view, e);
            return e.Handled;
        }
        Assert.False(Down(Key.Enter));
        Assert.True(Down(Key.Right));
        Assert.True(Down(Key.Right));
        Assert.Same(shell.Works[1], shell.SelectedItem);
        Assert.False(Down(Key.Tab)); // 使わないキーは、ふだんどおり
        Assert.False(Down(Key.Q));
        Assert.True(Down(Key.Enter));
        Assert.Single(_opener.Opened);
    });

    [Fact]
    public void Keys_AreLeftToTextBoxesAndLists() => OnUi(() =>
    {
        var (shell, view, _) = Show();
        Assert.True(view.List.IsForGallery(null, enter: true));
        Assert.True(view.List.IsForGallery((IInputElement)view.FindPart("Gallery")!, enter: true));
        Assert.False(view.List.IsForGallery((IInputElement)view.FindPart("GallerySearchBox")!, enter: false)); // 検索欄
        Assert.False(view.List.IsForGallery((IInputElement)view.FindPart("SideNavList")!, enter: false)); // 左の一覧
        Assert.False(view.List.IsForGallery((IInputElement)view.FindPart("DiskTreeView")!, enter: true)); // 左のツリー
        // 上のボタンを押したあと: 矢印は一覧へ、Enter はそのボタンへ
        var button = All<Button>((DependencyObject)view.FindName("MainContent")).First();
        Assert.True(view.List.IsForGallery(button, enter: false));
        Assert.False(view.List.IsForGallery(button, enter: true));

        // 詳細の一覧は、ListView が自分で動かす
        shell.ShowListCommand.Execute(null);
        Assert.False(view.List.OnGalleryKey(shell, Key.Down, ModifierKeys.None, isRepeat: false));
        Assert.Same(view.FindPart("GallerySearchBox")!, view.SearchBoxOf(shell));
    });

    private static BitmapSource Picture(int width, int height) =>
        BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, new byte[width * height], width);

    private sealed class RecordingOpener : IFileOpener
    {
        public List<string> Opened { get; } = [];

        public OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
