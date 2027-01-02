using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 広い窓でカードを列に分ける部品と、それを使う画面
/// （2026-12-15 ユーザー「画面を最大にすると、重複、スマホから見る、バックアップで画面が横にびよーんと伸びるのが気になる」）。
/// 最大化では列に分けて画面の全体を使い（前に「左に寄ってる」と言われているので、幅を止めて余らせない）、ふつうの幅では今までどおり 1 列。
/// 名前はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class PageColumnsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    // このクラスだけを実行しても pack: の URI（Theme.xaml）が読めるように、先に WPF の Application の初期化を走らせる
    static PageColumnsTests() => System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

    public PageColumnsTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        volumes.Set("vol-f", _temp.Combine("F"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    // ---- 部品 ----

    private static Border Card(double height, int? column = null, int span = 1)
    {
        var card = new Border { MinHeight = height };
        PageColumns.SetColumn(card, column);
        PageColumns.SetSpan(card, span);
        return card;
    }

    private static PageColumns With(PageColumns panel, params UIElement[] cards)
    {
        foreach (var card in cards)
            panel.Children.Add(card);
        return panel;
    }

    private static Rect Place(UIElement child) => new((Point)VisualTreeHelper.GetOffset(child), child.RenderSize);

    /// <summary>その幅で並べて、見えているカードの場所を返す。</summary>
    private static Rect[] Arrange(PageColumns panel, double width)
    {
        panel.Measure(new Size(width, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
        return Places(panel);
    }

    private static Rect[] Places(PageColumns panel) =>
        [.. panel.Children.Cast<UIElement>().Where(c => c.Visibility == Visibility.Visible && c.RenderSize.Height > 0).Select(Place)];

    [Theory]
    [InlineData(300, 1, 300)] // 足りなくても 1 列
    [InlineData(994, 1, 994)] // 窓が 1280 のとき
    [InlineData(1251, 1, 1251)]
    [InlineData(1252, 2, 620)]
    [InlineData(1650, 2, 819)] // 1920 で最大化したとき
    [InlineData(2290, 3, 755.33)] // 2560 で最大化したとき
    [InlineData(5000, 3, 1658.67)]
    public void Columns_GrowWithTheWidth(double width, int count, double column)
    {
        var actual = PageColumns.Columns(width, min: 620, max: double.PositiveInfinity, gap: 12, maxColumns: 3);
        Assert.Equal(count, actual.Count);
        Assert.Equal(column, actual.Width, 2);
    }

    /// <summary>決めなければ前から同じ数ずつ。どのカードがどの列かは、中身の高さで変わらない（開いた・閉じたで、ほかの列へ移らない）。</summary>
    [Fact]
    public void Even_KeepsTheColumnWhenACardGrows() => OnUi(() =>
    {
        var cards = Enumerable.Range(0, 5).Select(_ => Card(100)).ToArray();
        var panel = With(new PageColumns(), [.. cards]);
        var places = Arrange(panel, 1252);
        Assert.Equal([0, 0, 0, 632, 632], places.Select(p => p.X));
        Assert.Equal([0, 112, 224, 0, 112], places.Select(p => p.Y));
        Assert.Equal(324, panel.DesiredSize.Height); // 最後のカードの下に、すき間を残さない

        cards[0].MinHeight = 900;
        Assert.Equal([0, 0, 0, 632, 632], Arrange(panel, 1252).Select(p => p.X));

        Assert.All(Arrange(panel, 994), p => Assert.Equal((0, 994), (p.X, p.Width))); // 狭ければ 1 列
    });

    [Fact]
    public void Shortest_FillsTheShortestColumn() => OnUi(() =>
    {
        var places = Arrange(With(new PageColumns { Fill = ColumnFill.Shortest }, Card(100), Card(20), Card(20), Card(50)), 1252);
        Assert.Equal([0, 632, 632, 632], places.Select(p => p.X));
        Assert.Equal([0, 0, 32, 64], places.Select(p => p.Y));
    });

    /// <summary>覚えた列は、高さが変わっても変えない。カードが減るか、列の数が変わったら決め直す。</summary>
    [Fact]
    public void Shortest_CanKeepTheColumns() => OnUi(() =>
    {
        var cards = new[] { Card(50), Card(50), Card(50), Card(50) };
        var panel = With(new PageColumns { Fill = ColumnFill.Shortest, KeepPlaces = true }, cards);
        Assert.Equal([0, 632, 0, 632], Arrange(panel, 1252).Select(p => p.X));
        cards[0].MinHeight = 51;
        panel.InvalidateMeasure();
        var places = Arrange(panel, 1252);
        Assert.Equal([0, 632, 0, 632], places.Select(p => p.X));
        Assert.Equal([0, 0, 63, 62], places.Select(p => p.Y));
        panel.Children.RemoveAt(3);
        Assert.Equal([0, 632, 632], Arrange(panel, 1252).Select(p => p.X));
        Assert.All(Arrange(panel, 994), p => Assert.Equal(0, p.X));
        Assert.Equal([0, 632, 632], Arrange(panel, 1252).Select(p => p.X));
    });

    [Fact]
    public void Rows_AlignTheHeightOfEachRow() => OnUi(() =>
    {
        var places = Arrange(With(new PageColumns { Fill = ColumnFill.Rows }, Card(10), Card(30), Card(20)), 1252);
        Assert.Equal([new Rect(0, 0, 620, 30), new Rect(632, 0, 620, 30), new Rect(0, 42, 620, 20)], places);
    });

    /// <summary>重複の上の段・バックアップ: 左に大きい 1 枚（右端の列のほか全部）、右端の列に残り。列が減れば、またがる数も減る。</summary>
    [Fact]
    public void ColumnAndSpan_FollowTheNumberOfColumns() => OnUi(() =>
    {
        var panel = With(new PageColumns { StretchLast = true }, Card(100, column: 0, span: -1), Card(40, column: -1));
        Assert.Equal([new Rect(0, 0, 1252, 100), new Rect(1264, 0, 620, 100)], Arrange(panel, 1884)); // 下端をそろえる
        Assert.Equal([new Rect(0, 0, 620, 100), new Rect(632, 0, 620, 100)], Arrange(panel, 1252));
        Assert.Equal([new Rect(0, 0, 994, 100), new Rect(0, 112, 994, 40)], Arrange(panel, 994));

        // 左に大きい 1 枚の右の列へは、上から順に積む
        panel = With(new PageColumns(), Card(40, column: 0), Card(300, column: 1, span: -1), Card(60, column: 0));
        Assert.Equal([new Rect(0, 0, 620, 40), new Rect(632, 0, 1252, 300), new Rect(0, 52, 620, 60)], Arrange(panel, 1884));
    });

    /// <summary>画像・動画の組のカード: 枚数が少ないときは 1 枚を広く（上限まで）。隠れているものは数えない。</summary>
    [Fact]
    public void FitToCount_WidensAFewCards() => OnUi(() =>
    {
        var hidden = Card(10);
        hidden.Visibility = Visibility.Collapsed;
        var panel = With(new PageColumns { Fill = ColumnFill.Rows, FitToCount = true, MinColumnWidth = 232, MaxColumnWidth = 360, MaxColumns = 12, Gap = 8 }, hidden, Card(10), Card(10));
        Assert.Equal([(0, 360), (368, 360)], Arrange(panel, 2000).Select(p => (p.X, p.Width)));
        Assert.Equal([(0, 296), (304, 296)], Arrange(panel, 600).Select(p => (p.X, p.Width)));
    });

    /// <summary>中の部品が形を変えるための印: 列に分けているか・1 列が狭いか（中へ伝わる）・その列のいちばん上か。</summary>
    [Fact]
    public void Marks_TellTheCardsHowTheyArePlaced() => OnUi(() =>
    {
        var inner = new TextBlock();
        var cards = Enumerable.Range(0, 4).Select(_ => Card(10)).ToArray();
        cards[0].Child = inner;
        var panel = With(new PageColumns { NarrowBelow = 800 }, [.. cards]);

        Arrange(panel, 1252);
        Assert.Equal((true, true), (PageColumns.GetIsWide(inner), PageColumns.GetIsNarrow(inner)));
        Assert.Equal([true, false, true, false], cards.Select(PageColumns.GetIsTop));

        Arrange(panel, 994);
        Assert.Equal((false, false), (PageColumns.GetIsWide(inner), PageColumns.GetIsNarrow(inner)));
        Assert.Equal([true, false, false, false], cards.Select(PageColumns.GetIsTop));

        cards[0].Visibility = Visibility.Collapsed; // 上が隠れたら、次がいちばん上
        Arrange(panel, 700);
        Assert.Equal((false, true), (PageColumns.GetIsWide(inner), PageColumns.GetIsNarrow(inner)));
        Assert.Equal([true, false, false], cards.Skip(1).Select(PageColumns.GetIsTop));
    });

    // ---- 画面 ----

    private const double Maximized = 2560;
    private const double Ordinary = 1280;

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

    private (ShellView View, ShellViewModel Shell) Open(string page)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        var view = new ShellView { DataContext = shell };
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == page);
        return (view, shell);
    }

    /// <summary>1 枚が伸びすぎず（前は 1 枚が 2,290 まで伸びていた）、左に寄って右が余ることもない。</summary>
    private static void AssertFillsWithoutStretching(PageColumns panel, int columns)
    {
        var places = Places(panel);
        Assert.Equal(columns, places.Select(p => p.X).Distinct().Count());
        Assert.All(places, p => Assert.InRange(p.Width, 600, 1000));
        Assert.Equal(panel.ActualWidth, places.Max(p => p.Right), 0);
    }

    private static void AssertOneColumn(PageColumns panel) =>
        Assert.All(Places(panel), p => Assert.Equal((0, panel.ActualWidth), (p.X, p.Width)));

    [Fact]
    public void Backup_SplitsOnlyWhenMaximized() => OnUi(() =>
    {
        foreach (var name in new[] { "架空の写真", "架空の動画", "架空の音声" })
            Assert.Null(_library.AddMirrorPair(
                Directory.CreateDirectory(_temp.Combine("E", name)).FullName,
                Directory.CreateDirectory(_temp.Combine("F", "控え", name)).FullName));
        var (view, _) = Open("バックアップ");

        UiThread.Layout(view, Maximized, 1392);
        var page = (PageColumns)view.FindPart("BackupColumn")!;
        var (status, mirrors) = (Place((UIElement)view.FindPart("BackupStatusCard")!), Place((UIElement)view.FindPart("MirrorSection")!));
        Assert.Equal((0, 0), (status.X, status.Y));
        Assert.InRange(status.Width, 600, 1000);
        Assert.True(mirrors.X > status.Right); // 今の状態の右に、組の一覧
        Assert.Equal(page.ActualWidth, mirrors.Right, 0);
        AssertFillsWithoutStretching(All<PageColumns>((DependencyObject)view.FindPart("MirrorList")!).Single(), columns: 2);

        UiThread.Layout(view, Ordinary, 800);
        AssertOneColumn(page);
        AssertOneColumn(All<PageColumns>((DependencyObject)view.FindPart("MirrorList")!).Single());
    });

    [Fact]
    public void Duplicates_SplitOnlyWhenMaximized() => OnUi(() =>
    {
        var root = _temp.Combine("E", "架空の音声");
        for (var i = 1; i <= 4; i++)
            foreach (var folder in new[] { "元", "写し" })
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllBytes(Path.Combine(root, folder, $"架空の曲{i}.mp3"), [.. Enumerable.Repeat((byte)i, 1000 + i)]);
            }
        var (view, shell) = Open("重複");
        shell.AddDuplicateFolderPath(root);
        shell.FindDuplicates();
        Assert.Equal(4, shell.DuplicateGroups.Count);

        UiThread.Layout(view, Maximized, 1392);
        var head = (PageColumns)view.FindPart("DuplicateHead")!;
        var (status, tools) = (Place((UIElement)view.FindPart("DuplicateStatusCard")!), Place((UIElement)view.FindPart("DuplicateToolbar")!));
        Assert.True(tools.X > status.Right); // 今の状態の右に、絞り込みと自動で選ぶ
        Assert.Equal((head.ActualWidth, status.Bottom), (tools.Right, tools.Bottom)); // 右端まで使い、下端がそろう
        var groups = All<PageColumns>((DependencyObject)view.FindPart("DuplicateGroupList")!).First();
        AssertFillsWithoutStretching(groups, columns: 3);

        UiThread.Layout(view, Ordinary, 800);
        AssertOneColumn(head);
        AssertOneColumn(groups);
    });

    /// <summary>選んで札が付いても、組のカードは動かない（2026-12-22 ユーザー指摘「重複をタップしたとき、並びが変わってしまうのやめてほしい」）。</summary>
    [Theory]
    [InlineData("mp3")] // 1 行ずつの組
    [InlineData("jpg")] // 絵のカードの組
    public void Duplicates_StayInPlaceWhenPicked(string type) => OnUi(() =>
    {
        var root = _temp.Combine("E", "架空の重複");
        for (var i = 1; i <= 9; i++)
            foreach (var folder in new[] { "元", "写し", "控え" }.Take(i % 3 == 0 ? 3 : 2))
            {
                Directory.CreateDirectory(Path.Combine(root, folder));
                File.WriteAllBytes(Path.Combine(root, folder, $"架空{i}.{type}"), [.. Enumerable.Repeat((byte)i, 1000 + i)]);
            }
        var (view, shell) = Open("重複");
        shell.AddDuplicateFolderPath(root);
        shell.FindDuplicates();
        Assert.Equal(9, shell.DuplicateGroups.Count);
        foreach (var width in new double[] { Maximized, 1600, Ordinary })
        {
            UiThread.Layout(view, width, 1392);
            var groups = All<PageColumns>((DependencyObject)view.FindPart("DuplicateGroupList")!).First();
            var before = Places(groups);
            // 覚えた列は、その場で決め直したときと同じ（かたよったまま覚えていない）
            groups.KeepPlaces = false;
            UiThread.Layout(view, width, 1392);
            Assert.Equal(before, Places(groups));
            groups.KeepPlaces = true;
            UiThread.Layout(view, width, 1392);
            foreach (var group in shell.DuplicateGroups)
            {
                var file = group.Files[^1];
                var files = group.Files.ToList();
                file.IsChecked = true;
                UiThread.Layout(view, width, 1392);
                Assert.Equal(before, Places(groups));
                Assert.Equal(files, group.Files);
                file.IsChecked = false;
                UiThread.Layout(view, width, 1392);
                Assert.Equal(before, Places(groups));
            }
        }
    });

    [Fact]
    public void Remote_SplitsOnlyWhenMaximized() => OnUi(() =>
    {
        var page = new RemotePage(() => null);
        page.ShowSample();
        UiThread.Layout(page, Maximized - 240, 1300);
        var body = All<PageColumns>(page).Single();
        AssertFillsWithoutStretching(body, columns: 3);

        UiThread.Layout(page, Ordinary - 240, 700);
        AssertOneColumn(body);
    });

    /// <summary>設定も、同じように伸びていた（名前から右のボタンまで 1,600px）ので、同じ形にそろえた。選んだ節のまとまりを列に分ける。</summary>
    [Fact]
    public void Settings_SplitOnlyWhenMaximized() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        shell.SelectSettingsSectionCommand.Execute("表示");
        UiThread.Layout(view, Maximized, 1392);
        var page = All<PageColumns>((DependencyObject)view.FindPart("SettingsSectionView")!).Single();
        AssertFillsWithoutStretching(page, columns: 3);

        UiThread.Layout(view, Ordinary, 800);
        AssertOneColumn(page);
    });

    private static readonly string[] SettingsParts =
        ["SettingsSectionFeatures", "SettingsSectionLibrary", "SettingsSectionView", "SettingsSectionKeyboard", "SettingsSectionCollect", "SettingsSectionCreate", "SettingsSectionWindows", "SettingsSectionData"];

    private static string[] ShownSettings(ShellView view) =>
        [.. SettingsParts.Where(name => ((UIElement)view.FindPart(name)!).Visibility == Visibility.Visible)];

    /// <summary>2026-12-16 ユーザー「設定画面が見にくいように思うがどうか？」「設定は直して」: 選んだ節だけを出す。</summary>
    [Fact]
    public void Settings_ShowOnlyTheChosenSection() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        for (var i = 0; i < SettingsParts.Length; i++)
        {
            shell.SelectSettingsSectionCommand.Execute(ShellViewModel.SettingsSections[i]);
            UiThread.Layout(view, Ordinary, 800);
            Assert.Equal([SettingsParts[i]], ShownSettings(view));
        }
    });

    /// <summary>
    /// 2026-12-23 ユーザー指摘「設定画面の機能の並びがサイドバーの並びとかと一致してない」「お手入れの中にあると分かるようにしてほしい」:
    /// 機能のスイッチは、サイドバーの見出しと項目の順。お手入れの中の画面のスイッチは、お手入れのまとまりに入れる。
    /// </summary>
    [Fact]
    public void FeatureSwitches_FollowTheSidebar() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        UiThread.Layout(view, Ordinary, 800);
        var section = (DependencyObject)view.FindPart("SettingsSectionFeatures")!;
        var places = new List<int>();
        var navs = shell.NavItems.ToList();
        foreach (var group in All<SettingsGroup>(section))
            foreach (var name in All<SettingsSwitch>(group).Select(s => (string)s.Content))
            {
                if (shell.NavItems.FirstOrDefault(n => n.Label == name) is not { } nav)
                    continue;
                var inCare = nav.Host == ShellViewModel.CareLabel;
                Assert.Equal(inCare, ((string)group.Header).Contains(ShellViewModel.CareLabel, StringComparison.Ordinal));
                places.Add(navs.IndexOf(inCare ? navs.First(n => n.IsCare) : nav));
            }
        Assert.True(places.Count >= 8);
        Assert.Equal(places.Order(), places);
    });

    /// <summary>前の節の名前（新着の整理・タグ・削除）で開くと、入っている節を出して、そのまとまりまで送る。</summary>
    [Fact]
    public void Settings_GoToAGroupInsideASection() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        shell.SelectSettingsSectionCommand.Execute("タグ");
        UiThread.Layout(view, Ordinary, 500);
        UiThread.Layout(view, Ordinary, 500);
        Assert.Equal("ライブラリ", shell.SettingsSection);
        var scroll = (ScrollViewer)view.FindPart("SettingsScroll")!;
        var group = (FrameworkElement)view.FindPart("SettingsGroupTag")!;
        Assert.True(scroll.VerticalOffset > 0);
        Assert.InRange(group.TranslatePoint(default, scroll).Y, 0, scroll.ViewportHeight - 40);

        shell.SelectSettingsSectionCommand.Execute("表示");
        UiThread.Layout(view, Ordinary, 500);
        Assert.Equal(0, scroll.VerticalOffset);
    });

    /// <summary>上の検索欄: どの節からも、当たった項目だけを出す。消す・節を選ぶと元に戻る。</summary>
    [Fact]
    public void Settings_AreSearchedAcrossSections() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        UiThread.Layout(view, Ordinary, 800);
        Assert.Same(view.FindPart("SettingsSearchBox")!, view.SearchBoxOf(shell)); // Ctrl+F
        shell.SettingsSearch = "ぼかし 強さ";
        UiThread.Layout(view, Ordinary, 800);
        Assert.Equal(["SettingsSectionView"], ShownSettings(view));
        var rows = All<SettingsRow>((DependencyObject)view.FindPart("SettingsSectionView")!).ToList();
        Assert.Equal(["ぼかしの強さ"], rows.Where(r => r.Visibility == Visibility.Visible && ((FrameworkElement)r).ActualHeight > 0).Select(r => r.Header));
        Assert.All(shell.SettingsTree, n => Assert.False(n.IsSelected));
        Assert.Equal((true, "「ぼかし 強さ」の検索"), (shell.CanPageUp, shell.SettingsCrumbText));

        shell.SettingsSearch = "Ctrl+B"; // キー
        UiThread.Layout(view, Ordinary, 800);
        Assert.Equal(["SettingsSectionKeyboard"], ShownSettings(view));
        Assert.Single(shell.ShortcutRows);

        shell.SettingsSearch = "ごみ箱"; // 説明・言い換えの言葉でも当たる
        UiThread.Layout(view, Ordinary, 800);
        Assert.Contains("SettingsSectionData", ShownSettings(view));

        shell.SettingsSearch = "架空の設定";
        UiThread.Layout(view, Ordinary, 800);
        Assert.Empty(ShownSettings(view));
        Assert.Equal(Visibility.Visible, ((UIElement)view.FindPart("SettingsNotFound")!).Visibility);

        shell.PageUpCommand.Execute(null);
        UiThread.Layout(view, Ordinary, 800);
        Assert.Equal(("", "機能"), (shell.SettingsSearch, shell.SettingsSection));
        Assert.Equal(["SettingsSectionFeatures"], ShownSettings(view));
        Assert.Equal("", shell.ShortcutSearch);
        shell.SelectSettingsSectionCommand.Execute("表示");
        UiThread.Layout(view, Ordinary, 800);
        Assert.All(rows.Where(r => (string)r.Header is "テーマ" or "色の組" or "背景の画像"), r => Assert.Equal(Visibility.Visible, r.Visibility));
        Assert.Equal(Visibility.Collapsed, rows.Single(r => (string)r.Header == "ぼかしの強さ").Visibility); // 検索をやめたら、詳しい設定はまた畳む
    });

    /// <summary>2027-01-02 ユーザー「設定が複雑になってるのを簡略化したい」: 初めのままで使えるものは、節の下の「詳しい設定を出す」を押すまで出さない。</summary>
    [Fact]
    public void Settings_KeepTheFinerOptionsFolded() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        void Lay()
        {
            UiThread.Layout(view, Ordinary, 800);
            UiThread.Layout(view, Ordinary, 800);
        }
        Lay();
        var library = (StackPanel)view.FindPart("SettingsSectionLibrary")!;
        string[] Groups() => [.. All<SettingsGroup>(library).Where(g => g.Visibility == Visibility.Visible).Select(g => (string)g.Header)];
        shell.SelectSettingsSectionCommand.Execute("ライブラリ");
        Lay();
        Assert.Equal(["フォルダー", "作品の情報を自動で調べる", "タグ"], Groups());
        var more = (Button)library.Children[^1];
        Assert.StartsWith("詳しい設定を出す（", (string)more.Content);

        more.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Lay();
        Assert.Contains("メディアの一覧", Groups()); // 残すが、ふだんは畳んでおく
        Assert.Equal("詳しい設定をしまう", more.Content);
        more.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Lay();
        Assert.DoesNotContain("メディアの一覧", Groups());

        shell.SettingsSearch = "メディアの一覧"; // 畳んだままでも、検索では当たる
        Lay();
        Assert.Contains("メディアの一覧", Groups());
        Assert.Equal(Visibility.Collapsed, more.Visibility);
    });

    /// <summary>スイッチを入れると、その下の行がその場で出る（見ている位置は動かさない）。行の残らないまとまりは、枠ごと出さない。</summary>
    [Fact]
    public void Settings_ShowTheRowsOfASwitchAsSoonAsItIsOn() => OnUi(() =>
    {
        var (view, shell) = Open("設定");
        void Lay()
        {
            UiThread.Layout(view, Ordinary, 500);
            UiThread.Layout(view, Ordinary, 500);
        }
        Lay();
        var section = (DependencyObject)view.FindPart("SettingsSectionFeatures")!;
        SettingsRow Model() => All<SettingsRow>(section).Single(r => (string)r.Header == "意味で探すモデル");
        shell.SetFeature(MediaShelf.Core.Features.Feature.SemanticSearch, false);
        Lay();
        Assert.Equal(Visibility.Collapsed, Model().Visibility);
        var scroll = (ScrollViewer)view.FindPart("SettingsScroll")!;
        scroll.ScrollToVerticalOffset(120);
        Lay();
        shell.SetFeature(MediaShelf.Core.Features.Feature.SemanticSearch, true);
        Lay();
        Assert.Equal((Visibility.Visible, 120.0), (Model().Visibility, scroll.VerticalOffset));

        shell.SetFeature(MediaShelf.Core.Features.Feature.Phone, false);
        shell.SelectSettingsSectionCommand.Execute("Windows との連携");
        Lay();
        Assert.Equal(Visibility.Collapsed, All<SettingsGroup>((DependencyObject)view.FindPart("SettingsSectionWindows")!).Single(g => (string)g.Header == "スマホ").Visibility);
    });

    /// <summary>設定では、使えない検索欄の代わりに「設定を探す」を出す（2026-12-16）。ほかの検索を使えない画面では、淡色のまま残す
    /// （ホームは、ライブラリ全体を探せるようにした。HomeSearchTests）。</summary>
    [Fact]
    public void Settings_HaveTheirOwnSearchBox() => OnUi(() =>
    {
        var (_, shell) = Open("ホーム");
        Assert.False(shell.ShowPlaceholderSearch);
        foreach (var page in new[] { "サイト", "バックアップ", "スマホから見る", "重複" })
        {
            shell.SelectedNav = shell.NavItems.Single(n => n.Label == page);
            Assert.True(shell.ShowPlaceholderSearch, page);
        }
        var changed = new List<string?>();
        shell.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "設定");
        Assert.False(shell.ShowPlaceholderSearch);
        Assert.Contains(nameof(shell.ShowPlaceholderSearch), changed);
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
