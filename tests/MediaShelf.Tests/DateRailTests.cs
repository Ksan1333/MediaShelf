using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-12-16 ユーザー希望「スクロールバーをダウンロードのように日別で分けるタイプと、スクロールバーで分けるタイプにしてほしい。全ての画面で」。
/// ファイル名はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class DateRailTests : IDisposable
{
    private static readonly DateOnly Today = new(2026, 12, 16);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static IReadOnlyList<RailMark> Build(params (string Part, int Day)[] items) =>
        RailMark.Build(items.Select((x, i) => (x.Part, x.Day, (object)i)), Today);

    // ───────────── 行の作り方 ─────────────

    [Fact]
    public void Marks_AreOnePerDay_WithMonthHeadings()
    {
        var marks = Build(("", 20261216), ("", 20261216), ("", 20261203), ("", 20261130), ("", 20250105), ("", 20250100), ("", 20240000), ("", 0));
        Assert.Equal(["今日", "3", "30", "5", "1月", "2024", "日付なし"], marks.Select(m => m.Label));
        Assert.Equal([0, 2, 3, 4, 5, 6, 7], marks.Select(m => m.Start));
        Assert.Equal(2, marks[0].Count);
        Assert.Equal(["", "", "11月", "2025年1月", "", "", ""], marks.Select(m => string.Join('/', m.Headings)));
        Assert.Equal("12月16日 水曜日　2件", marks[0].Tip);
        Assert.Equal("2025年1月5日 日曜日　1件", marks[3].Tip);
        Assert.Equal([false, false, false, false, false, false, true], marks.Select(m => m.IsText));
        Assert.Same(marks[0], RailMark.At(marks, 1));
        Assert.Same(marks[6], RailMark.At(marks, 99));
    }

    /// <summary>フォルダーとファイルは、それぞれで日付の順。日付の順でないまとまりは 1 行にまとめる。</summary>
    [Fact]
    public void Marks_KeepFoldersAndFilesApart()
    {
        var marks = Build(("フォルダー", 20261201), ("フォルダー", 20261205), ("ファイル", 20261201), ("ファイル", 20261204));
        Assert.Equal(["1", "5", "1", "4"], marks.Select(m => m.Label));
        Assert.Equal(["フォルダー", "", "ファイル", ""], marks.Select(m => string.Join('/', m.Headings)));
        Assert.Equal(4, marks.Select(m => m.Key).Distinct().Count());

        marks = Build(("フォルダー", 20261205), ("フォルダー", 20261201), ("フォルダー", 20261203), ("ファイル", 20261201), ("ファイル", 20261204));
        Assert.Equal(["フォルダー", "1", "4"], marks.Select(m => m.Label));
        Assert.Equal(3, marks[0].Count);
    }

    [Fact]
    public void Marks_AreEmpty_WhenThereIsNothingToChoose()
    {
        Assert.Empty(Build());
        Assert.Empty(Build(("", 20261201), ("", 20261201), ("", 0)));
        Assert.Empty(Build(("", 20261201), ("", 20261203), ("", 20261202))); // 日付の順でない
    }

    /// <summary>何年分もあるときは月ごと、それでも多ければ年ごと。</summary>
    [Fact]
    public void Marks_AreMergedIntoMonthsAndYears_WhenThereAreTooMany()
    {
        IReadOnlyList<RailMark> Days(int count, int step) =>
            RailMark.Build(Enumerable.Range(0, count).Select(i => ("", RailMark.DayOf(Today.AddDays(-i * step).ToDateTime(default)), (object)i)), Today);

        Assert.Equal(100, Days(100, 1).Count);
        var months = Days(400, 1);
        Assert.Equal(14, months.Count);
        Assert.Equal(("12月", 16, ""), (months[0].Label, months[0].Count, string.Join('/', months[0].Headings)));
        Assert.Equal(("12月", "2025年"), (months[12].Label, string.Join('/', months[12].Headings)));
        Assert.Equal(400, months.Sum(m => m.Count));
        var years = Days(400, 30);
        Assert.Equal("2026", years[0].Label);
        Assert.InRange(years.Count, 30, 40);
    }

    // ───────────── 一覧 ─────────────

    /// <summary>1 日に 12 件ずつ、30 日分の動画。</summary>
    private ShellViewModel Shell()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var folder = Directory.CreateDirectory(_temp.Combine("E", "Library", "架空の棚")).FullName;
        for (var day = 0; day < 30; day++)
        {
            for (var i = 0; i < 12; i++)
            {
                var path = Path.Combine(folder, $"架空の動画 {day * 7 % 30:D2}-{i:D2}.mp4");
                File.WriteAllBytes(path, [1, 2, 3]);
                File.SetLastWriteTime(path, new DateTime(2024, 11, 30, 12, i, 0).AddDays(-day));
            }
        }
        library.AddRoot(_temp.Combine("E", "Library"));
        library.ScanRoot(library.GetRoots().Single());
        var shell = new ShellViewModel(library, new NullOpener(), new Dialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        (shell.SortBy, shell.SortDescending) = (SortBy.Modified, true);
        return shell;
    }

    /// <summary>画面を並べ、日付の列を作り直す。</summary>
    private static void Settle(ShellView view)
    {
        for (var i = 0; i < 3; i++)
        {
            UiThread.Layout(view, 1440, 900);
            view.List.UpdateDateRail();
        }
        UiThread.Layout(view, 1440, 900);
    }

    /// <summary>見た目を確かめるとき、環境変数の場所に描いておく。</summary>
    private static void Draw(ShellView view, string name)
    {
        if (Environment.GetEnvironmentVariable("MEDIASHELF_TEST_SHOTS") is not { Length: > 0 } folder)
            return;
        var encoder = new PngBitmapEncoder { Frames = { BitmapFrame.Create(SnapshotRenderer.Render(view, 1440, 900, 1)) } };
        using var file = File.Create(Path.Combine(folder, name + ".png"));
        encoder.Save(file);
    }

    public enum Look { Cards, Masonry, List, GroupedCards, GroupedMasonry, GroupedList }

    /// <summary>どの並べ方でも、押した日のものがいちばん上に出て、その日が青くなる。スクロールすれば、見えている日が青くなる。</summary>
    [Theory]
    [InlineData(Look.Cards)]
    [InlineData(Look.Masonry)]
    [InlineData(Look.List)]
    [InlineData(Look.GroupedCards)]
    [InlineData(Look.GroupedMasonry)]
    [InlineData(Look.GroupedList)]
    public void Rail_MovesTheList_ToTheDay(Look look) => UiThread.Run(async () =>
    {
        var shell = Shell();
        shell.GroupBy = look >= Look.GroupedCards ? GroupBy.Day : GroupBy.None;
        shell.IsGridView = look is not (Look.List or Look.GroupedList);
        shell.IsMasonry = look is Look.Masonry or Look.GroupedMasonry;
        var view = new ShellView { DataContext = shell };
        Settle(view);

        var rail = (DayRail)view.FindPart("GalleryRail")!;
        var marks = shell.RailOfItems().Marks;
        Assert.Equal(30, marks.Count);
        Assert.Equal(Visibility.Visible, rail.Visibility);
        Assert.Equal(marks[0].Key, rail.Current);
        Draw(view, $"rail-{look}-top");

        var list = (ItemsControl)view.FindPart(shell.ShowDetailList ? "WorkListView" : shell.ShowMasonryList ? "MasonryList" : "CardList")!;
        Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetVerticalScrollBarVisibility(list));
        var scroller = RailScroll.Find<ScrollViewer>(list)!;
        foreach (var day in (int[])[17, 4, 11])
        {
            view.List.PickRail(marks[day]);
            Assert.Equal(day, DayAtTop(list, marks, shell));
            UiThread.Layout(view, 1440, 900);
            await Dispatcher.Yield(DispatcherPriority.SystemIdle); // 近くの行を作り終えて、合わせ直すまで
            UiThread.Layout(view, 1440, 900);
            Assert.Equal(marks[day].Key, rail.Current);
            Assert.True(day == DayAtTop(list, marks, shell), $"{day}: {DayAtTop(list, marks, shell)} {scroller.VerticalOffset}/{scroller.ExtentHeight} {RailScroll.TopRow(list)}");
        }
        Draw(view, $"rail-{look}-11");

        scroller.ScrollToEnd();
        UiThread.Layout(view, 1440, 900);
        Assert.InRange(marks.ToList().FindIndex(m => m.Key == rail.Current), 22, 29);
        scroller.ScrollToTop();
        UiThread.Layout(view, 1440, 900);
        Assert.Equal(marks[0].Key, rail.Current);

        // スクロールバーにする・名前の順にする
        shell.DateRail = false;
        Settle(view);
        Assert.Equal(Visibility.Collapsed, rail.Visibility);
        Assert.NotEqual(ScrollBarVisibility.Hidden, ScrollViewer.GetVerticalScrollBarVisibility(list));
        shell.DateRail = true;
        Settle(view);
        Assert.Equal(Visibility.Visible, rail.Visibility);
        (shell.GroupBy, shell.SortBy) = (GroupBy.None, SortBy.Name);
        Settle(view);
        Assert.Equal(Visibility.Collapsed, rail.Visibility);
    });

    /// <summary>いちばん上に見えているものの日（1 段に 2 日分が並ぶときは、新しいほう）。</summary>
    private static int DayAtTop(ItemsControl list, IReadOnlyList<RailMark> marks, ShellViewModel shell)
    {
        var items = shell.RailOfItems().Items;
        if (list is ListView rows)
            return Day((GalleryItem)RailScroll.TopItem(rows)!);
        if (shell.ShowMasonryList)
        {
            var panel = RailScroll.Find<MasonryPanel>(list)!;
            var y = panel.PlaceOf(shell.MasonryItems.IndexOf(panel.TopItem!)).Top;
            return Day(shell.MasonryItems.Where((x, i) => x is GalleryItem && Math.Abs(panel.PlaceOf(i).Top - y) < 1).Cast<GalleryItem>().Last());
        }
        var row = RailScroll.TopRow(list);
        while (shell.Rows[row] is not CardRow)
            row++;
        return Day(((CardRow)shell.Rows[row]).Items[^1]); // 始まりの日のものが入っている段

        int Day(GalleryItem item) => marks.ToList().IndexOf(RailMark.At(marks, items.ToList().IndexOf(item))!);
    }

    /// <summary>畳んだ見出しの日は、列に出さない。</summary>
    [Fact]
    public void Rail_SkipsCollapsedDays()
    {
        var shell = Shell();
        shell.GroupBy = GroupBy.Day;
        shell.ToggleGroupLabelCommand.Execute(((WorkRow)shell.Items[0]).GroupLabel);
        var marks = shell.RailOfItems().Marks;
        Assert.Equal((29, "29"), (marks.Count, marks[0].Label));
        shell.CollapseAllGroupsCommand.Execute(null);
        Assert.Empty(shell.RailOfItems().Marks);
    }

    [Fact]
    public void Choice_IsRemembered()
    {
        var path = _temp.Combine("settings.json");
        var store = new ViewSettingsStore(path);
        Assert.True(store.Load().DateRail);
        store.Save(store.Load() with { DateRail = false });
        Assert.False(new ViewSettingsStore(path).Load().DateRail);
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
