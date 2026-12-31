using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>作者別の画面（棚）と作者のページ（見出し・作品の並べ方）を、画面を組み立てて確かめる（2026-12-16）。名前・アカウントはすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class AuthorPageTests : IDisposable
{
    private const string Pixiv = "https://www.pixiv.net/users/900", X = "https://x.com/fic_a", Site = "https://example.invalid/fic-a";

    private readonly CreatorLibrary _library = new();

    public void Dispose() => _library.Dispose();

    /// <summary>登録した A（お気に入り・R-18・アカウント 3 つ）と B、登録していない投稿者。作品はどの人にも少しずつ。</summary>
    private ShellViewModel Shell()
    {
        _library.Put(@"60_picture\作者^架空作家A", 3);
        _library.Put(@"30_manga\作者^架空作家A", 2);
        _library.Put(@"60_picture\作者^架空作家B", 1);
        _library.Save(Sources.Pixiv, "950", _library.Put(@"60_picture\@tmp\架空の投稿者", 4));
        SaveIcons(Pixiv, X, Site);
        _library.Register("架空作家A", "漫画 C109", isFavorite: true, isAdult: true, memo: "新刊は冬だけ", urls: [Pixiv, X, Site]);
        _library.Register("架空作家B", "漫画");
        return _library.Open();
    }

    /// <summary>サイトのアイコンを先に置く（ないと、取りに行く）。</summary>
    private void SaveIcons(params string[] urls)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4)));
        using var png = new MemoryStream();
        encoder.Save(png);
        var icons = new SiteIcons(Path.Combine(CollectView.CollectFolder(_library.Data), "icons"));
        foreach (var url in urls)
            Assert.NotNull(icons.Save(CreatorAccounts.IconKey(CreatorAccounts.Parse(url)!), png.ToArray()));
    }

    /// <summary>
    /// 新しい順は投稿日（名前の日付）の順で、分からないものは更新日で混ぜる。まとめて保存した人は、古い投稿ほどあとに届くので、更新日の順だと逆になる。
    /// 同じ日の中は名前の順のまま。棚のカードの絵も、詳細の日付の列も、同じ日付で決める。
    /// </summary>
    [Fact]
    public void NewestFirst_FollowsThePostDate_NotTheOrderOfSaving()
    {
        const string Folder = @"60_picture\作者^架空作家A";
        var saved = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc);
        _library.Put(Folder, "20260310-架空の雪 1.jpg", saved);
        _library.Put(Folder, "20260310-架空の雪 2.jpg", saved.AddMinutes(1));
        _library.Put(Folder, "20250105-架空の春.jpg", saved.AddMinutes(9));
        _library.Put(Folder, "架空の夏.jpg", new DateTime(2026, 1, 20, 3, 0, 0, DateTimeKind.Utc));
        var shell = _library.Open();
        Assert.Equal(["20260310-架空の雪 1.jpg", "20260310-架空の雪 2.jpg", "架空の夏.jpg"], Names(shell.AuthorItems.Single().Covers));

        shell.OpenAuthorByName("架空作家A");
        Assert.Equal("新しい順", shell.SortShortLabel);
        Assert.Equal(["20260310-架空の雪 1.jpg", "20260310-架空の雪 2.jpg", "架空の夏.jpg", "20250105-架空の春.jpg"], Names(shell.Items));
        Assert.Equal(["2026/03/10", "2026/03/10", "2026/01/20", "2025/01/05"], shell.Items.Select(i => i.ListDateText));
        shell.SortAscendingCommand.Execute(null);
        Assert.Equal("古い順", shell.SortShortLabel);
        Assert.Equal(["20250105-架空の春.jpg", "架空の夏.jpg", "20260310-架空の雪 1.jpg", "20260310-架空の雪 2.jpg"], Names(shell.Items));

        static IEnumerable<string> Names(IEnumerable<GalleryItem> items) => items.Cast<WorkRow>().Select(r => Path.GetFileName(r.Work.SourcePath));
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var inner in Find<T>(child))
                yield return inner;
        }
    }

    /// <summary>見えているか（窓に載せていない画面では IsVisible がいつも false なので、親まで見る）。</summary>
    private static bool IsShown(DependencyObject element)
    {
        for (var at = element; at is not null; at = VisualTreeHelper.GetParent(at))
        {
            if (at is UIElement { Visibility: not Visibility.Visible })
                return false;
        }
        return true;
    }

    private static void Press(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private sealed record Parts(ShellView View, ShellViewModel Shell)
    {
        // 窓に載せずに並べると、見えない一覧の中にも部品ができる
        public AuthorHeader Header => Find<AuthorHeader>(View).Single(IsShown);

        public CreatorDesk Desk => Shell.Creators!;

        public ArtistsPage Page => (ArtistsPage)((ContentControl)View.FindName("ArtistsHost")).Content;

        public T On<T>(string name) where T : class => (T)Header.FindName(name);

        public T At<T>(string name) where T : class => (T)Page.FindName(name);

        public bool Shows(string name) => On<UIElement>(name).Visibility == Visibility.Visible;

        public string Text(string name) => On<TextBlock>(name).Text;

        public List<Chip> Media => [.. On<WrapPanel>("MediaChips").Children.OfType<Chip>()];

        public void Layout(double width = 1280) => UiThread.Layout(View, width, 800);
    }

    private static void OnScreen(ShellViewModel shell, string? author, Action<Parts> body) => StaRunner.Run(() =>
    {
        if (author is not null)
            shell.OpenAuthorByName(author);
        var parts = new Parts(new ShellView { DataContext = shell }, shell);
        parts.Layout();
        body(parts);
        return 0;
    });

    // ───────────── 見出し ─────────────

    /// <summary>登録した人: 顔・名前・星・R-18・タグ・メモと、登録したサイトの全部（2026-11-13 ユーザー希望「もちろん全部見えるようにね」）。</summary>
    [Fact]
    public void Header_ShowsThePersonAndEveryAccount() => OnScreen(Shell(), "架空作家A", p =>
    {
        Assert.Equal(("架空作家A", "R-18", "新刊は冬だけ"), (p.Text("NameText"), p.Text("BadgeText"), p.Text("MemoText")));
        Assert.StartsWith("5作品・15 B・最後に届いたのは ", p.Text("StatsText"));
        Assert.Equal("作者のお気に入りから外す", p.On<Button>("StarButton").ToolTip);
        Assert.Equal(["#C109", "#漫画"], p.On<WrapPanel>("Tags").Children.OfType<Button>().Select(b => ((TextBlock)b.Content).Text));
        var accounts = p.On<WrapPanel>("Accounts").Children.OfType<Button>().ToList();
        Assert.Equal(["pixiv　900", "X　fic_a", $"example.invalid　{Site}", "アカウントを足す・直す"], accounts.Select(b => ((string)b.ToolTip).Split('\n')[0]));
        Assert.All(accounts, b => Assert.True(b.ActualWidth == 38 && IsShown(b)));
        Assert.Equal((true, false, true), (p.Shows("CollectButton"), p.Shows("RegisterButton"), p.Shows("MoreButton")));

        // メディアの札。押すとそのメディアの作品だけになり、「すべて」で戻る
        Assert.True(p.Shows("Bottom"));
        Assert.Equal([("すべて", "5"), ("60_picture", "3"), ("30_manga", "2")], p.Media.Select(c => (c.Text, c.Count)));
        Press(p.Media[2]);
        p.Layout();
        Assert.Equal((2, "30_manga"), (p.Shell.Items.Count, p.Shell.AuthorPage!.OpenMedia));
        Assert.Equal([false, false, true], p.Media.Select(c => c.IsOn));
        Press(p.Media[0]);
        p.Layout();
        Assert.Equal(5, p.Shell.Items.Count);

        // 星を押すと、見出しも棚もすぐ変わる
        Press(p.On<Button>("StarButton"));
        Assert.Equal("作者をお気に入りにする", p.On<Button>("StarButton").ToolTip);
        Assert.False(p.Desk.Book.FindByName("架空作家A")!.IsFavorite);

        // タグを押すと、そのタグの作者の棚へ
        Press(p.On<WrapPanel>("Tags").Children.OfType<Button>().Last());
        Assert.True(p.Shell.IsArtistsPage);
        Assert.Equal(["架空作家A", "架空作家B"], p.Desk.Book.Shown.Select(r => r.Name));
        Assert.Equal("漫画", p.Desk.Book.Filter.Tag);
    });

    /// <summary>登録していない人には「未登録」と「作者に登録」。星・サイトの印・まとめて保存は出さない。メディアが 1 つだけなら札にしない。</summary>
    [Fact]
    public void Header_OffersToRegisterAStranger() => OnScreen(Shell(), "架空の投稿者", p =>
    {
        Assert.Equal(("未登録", true), (p.Text("BadgeText"), p.Shows("Badge")));
        Assert.Equal((true, false, false, false, true), (p.Shows("RegisterButton"), p.Shows("StarButton"), p.Shows("Accounts"), p.Shows("CollectButton"), p.Shows("MoreButton")));
        Assert.Empty(p.Media);
        Assert.Equal("60_picture 4", ((TextBlock)p.On<WrapPanel>("MediaChips").Children[0]).Text);
        Assert.False(p.Shell.StepAuthorCommand.CanExecute("1")); // 棚の今の並びにいない
    });

    /// <summary>集めるを引き継ぐ前でも、名前と作品の数・札は出る。</summary>
    [Fact]
    public void Header_WorksBeforeTheTakeover()
    {
        _library.Put(@"60_picture\作者^架空作家A", 3);
        _library.Put(@"30_manga\作者^架空作家A", 1);
        OnScreen(_library.Open(owned: false), "架空作家A", p =>
        {
            Assert.Null(p.Shell.Creators);
            Assert.Equal("架空作家A", p.Text("NameText"));
            Assert.StartsWith("4作品・", p.Text("StatsText"));
            Assert.Equal(["すべて", "60_picture", "30_manga"], p.Media.Select(c => c.Text));
            Assert.Equal((false, false, false, false), (p.Shows("StarButton"), p.Shows("Accounts"), p.Shows("CollectButton"), p.Shows("MoreButton")));
        });
    }

    /// <summary>幅が足りなければ、サイトの印とボタンを下の段へ移す（名前がつぶれない）。</summary>
    [Fact]
    public void Header_MovesTheAccountsBelow_WhenNarrow() => OnScreen(Shell(), "架空作家A", p =>
    {
        p.Layout(1600); // 画面の左に、ほかの作者の一覧がある
        Assert.Equal((0, 2), Place());
        foreach (var width in new[] { 1280.0, 1000, 800 })
        {
            p.Layout(width);
            Assert.Equal((1, 0), Place());
            var edge = p.Header.ActualWidth;
            foreach (var button in p.On<WrapPanel>("Accounts").Children.OfType<Button>().Concat(p.On<StackPanel>("Actions").Children.OfType<Button>()).Where(IsShown))
                Assert.InRange(button.TranslatePoint(new Point(button.ActualWidth, 0), p.Header).X, button.ActualWidth, edge);
            Assert.True(p.On<TextBlock>("NameText").ActualWidth > 100);
        }
        p.Layout(1600);
        Assert.Equal((0, 2), Place());

        (int Row, int Column) Place() => (Grid.GetRow(p.On<Grid>("Side")), Grid.GetColumn(p.On<Grid>("Side")));
    });

    /// <summary>サイトの印が多くて 1 段に入らなければ、同じくらいの数の段に分ける（「＋」だけが次の段に残らない）。</summary>
    [Theory]
    [InlineData(7, new[] { 8 })]
    [InlineData(8, new[] { 5, 4 })]
    [InlineData(14, new[] { 8, 7 })]
    [InlineData(16, new[] { 6, 6, 5 })]
    public void Header_SplitsManyAccountsIntoEvenRows(int count, int[] rows)
    {
        _library.Put(@"60_picture\作者^架空作家A", 1);
        SaveIcons(Site);
        _library.Register("架空作家A", urls: [.. Enumerable.Range(1, count).Select(i => $"{Site}/{i}")]);
        OnScreen(_library.Open(), "架空作家A", p =>
        {
            p.Layout(1680);
            var accounts = p.On<WrapPanel>("Accounts");
            Assert.Equal(count + 1, accounts.Children.Count);
            Assert.Equal(rows, accounts.Children.OfType<Button>().GroupBy(b => b.TranslatePoint(default, accounts).Y).OrderBy(r => r.Key).Select(r => r.Count()));
        });
    }

    /// <summary>作者のページを開くと、見た日時が残る（棚の「最近の人」「久しぶりの人」に使う）。開いていない人には残らない。</summary>
    [Fact]
    public void OpeningAPage_RecordsWhenThePersonWasSeen() => OnScreen(Shell(), "架空作家A", p =>
    {
        Assert.True(SpinWait.SpinUntil(() => _library.Store.GetCreators().Single(c => c.Name == "架空作家A").ViewedAt is not null, TimeSpan.FromSeconds(10)));
        Assert.NotNull(p.Desk.Book.FindByName("架空作家A")!.SeenAt);
        Assert.Null(_library.Store.GetCreators().Single(c => c.Name == "架空作家B").ViewedAt);
    });

    /// <summary>ほかの画面から開いた人が棚の絞り込みで隠れていたら、絞り込みをやめる（前・次の人とサイドバーの一覧を使えるように）。</summary>
    [Fact]
    public void OpeningAPersonHiddenByTheFilter_ClearsTheFilter() => OnScreen(Shell(), null, p =>
    {
        p.Desk.SetFilter(new CreatorFilter(CreatorScope.Favorite, Sort: CreatorSort.MostSaved));
        p.Shell.OpenAuthorByName("架空作家A");
        Assert.Equal(CreatorScope.Favorite, p.Desk.Book.Filter.Scope); // 今の並びにいる人なら、そのまま

        p.Shell.OpenAuthorByName("架空作家B");

        Assert.Equal(new CreatorFilter(Sort: CreatorSort.MostSaved), p.Desk.Book.Filter);
        Assert.True(p.Shell.StepAuthorCommand.CanExecute("-1"));
    });

    /// <summary>作品がないときの案内。アカウントがあれば、そこから開けることも伝える。</summary>
    [Fact]
    public void EmptyPage_TellsWhereToGo()
    {
        SaveIcons(X);
        _library.Put(@"60_picture\作者^架空作家A", 1);
        _library.Register("架空の新人", urls: X);
        OnScreen(_library.Open(), "架空の新人", p =>
        {
            Assert.Equal("手元の作品はまだありません", p.Text("StatsText"));
            Assert.Equal("手元には、まだ作品がありません。上の丸い印から、その人のページを開けます。", p.Shell.EmptyMessage);
            Assert.True(p.Header.ActualHeight > 100); // 作品がなくても、見出しは出す
            Assert.False(p.Shows("Bottom")); // 札と並べ方は、作品があるときだけ
        });
    }

    /// <summary>サイトの作者のページで「作者に登録」を押したとき、もう登録してある人なら、その人のページを開く。</summary>
    [Fact]
    public void RegisteringAKnownAccount_OpensThatPerson() => OnScreen(Shell(), null, p =>
    {
        p.Desk.RegisterFromPage(Pixiv, "架空の題名");
        Assert.Equal("架空作家A", p.Shell.AuthorPage!.Name);
        Assert.Equal("このアカウントは「架空作家A」に登録済みです。", p.Shell.StatusText);
        p.Desk.RegisterFromPage("見分けられない文字", null);
        Assert.Equal("作者のページを開いてから押してください。", p.Shell.StatusText);
    });

    /// <summary>
    /// 棚から人を開く途中で、窓を並べ直さない（2026-12-16: サイドバーの一覧を今の人まで動かす処理が、作りかけの画面を 1 回余分に並べていて、開くのが遅かった）。
    /// 一覧は、並べ終わってから今の人まで動く。
    /// </summary>
    [Fact]
    public void OpeningAPerson_DoesNotLayOutTheHalfMadeScreen()
    {
        for (var i = 1; i <= 40; i++)
            _library.Register($"架空の人{i:D2}");
        OnScreen(Shell(), "架空作家A", p =>
        {
            p.Shell.ShowNavPage(ShellViewModel.AuthorsLabel);
            p.Layout();
            var passes = 0;
            p.View.LayoutUpdated += (_, _) => passes++;

            p.Desk.Open(p.Desk.Book.FindByName("架空の人40")!);

            Assert.Equal(0, passes);
            p.Layout();
            var list = ((CreatorList)((ContentControl)p.View.FindPart("ArtistsSideHost")!).Content).People;
            Assert.Equal("架空の人40", ((ArtistRow)list.SelectedItem).Name);
            var item = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem));
            Assert.InRange(item.TranslatePoint(default, list).Y, 0, list.ActualHeight - item.ActualHeight);
        });
    }

    // ───────────── 作品の並べ方 ─────────────

    private static BitmapSource Picture(int width, int height) => BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, new byte[width * height], width);

    /// <summary>作者のページの段組みは、段ごとに絵の高さをそろえて幅いっぱいに並べる。見出しは一覧の先頭にあり、一緒にスクロールする。</summary>
    [Fact]
    public void Works_AreLinedUpInRows() => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        _library.Put(@"60_picture\作者^架空作家A", 90);
        var shell = _library.Open();
        await shell.WhenAuthorsBuilt();
        shell.OpenAuthorByName("架空作家A");
        for (var i = 0; i < shell.Works.Count; i++)
            shell.ImageShapes.Remember(shell.Works[i], (i % 3) switch { 0 => Picture(100, 150), 1 => Picture(160, 90), _ => Picture(80, 80) });
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var panel = Find<MasonryPanel>((ItemsControl)view.FindPart("MasonryList")!).Single();
        var width = panel.ViewportWidth;

        Assert.Equal(91, shell.MasonryItems.Count);
        Assert.IsType<AuthorHeaderRow>(shell.MasonryItems[0]);
        Assert.Equal((0.0, 0.0, width), (panel.PlaceOf(0).Left, panel.PlaceOf(0).Top, panel.PlaceOf(0).Width));
        var rows = Enumerable.Range(1, 90).Select(i => (Index: i, Place: panel.PlaceOf(i))).GroupBy(p => p.Place.Top).ToList();
        Assert.True(rows[0].Key >= panel.PlaceOf(0).Bottom);
        Assert.Equal(Enumerable.Range(1, 90), rows.SelectMany(r => r.Select(p => p.Index))); // 左から右、上から下
        foreach (var row in rows.SkipLast(1))
        {
            Assert.Single(row.Select(p => p.Place.Height).Distinct());
            Assert.Equal((0.0, width), (row.First().Place.Left, Math.Round(row.Last().Place.Right)));
            foreach (var (left, right) in row.Zip(row.Skip(1)))
                Assert.InRange(right.Place.Left - left.Place.Right, 8, 14);
        }
        foreach (var (upper, lower) in rows.Zip(rows.Skip(1)))
            Assert.True(lower.Key >= upper.First().Place.Bottom);
        Assert.True(rows.Count > 5);

        // ←→ は前・次の絵、↑↓ は隣の段のいちばん近い絵。続けて押しても、始めの絵の真下を進む
        Assert.Equal(1, panel.Neighbor(-1, Key.Down));
        Assert.Equal((2, 1), (panel.Neighbor(1, Key.Right), panel.Neighbor(1, Key.Left))); // 見出しへは行かない
        Assert.Equal(rows[0].Last().Index + 1, panel.Neighbor(rows[0].Last().Index, Key.Right));
        var at = rows[0].ElementAt(1).Index;
        var center = Center(at);
        for (var line = 1; line < 5; line++)
        {
            at = panel.Neighbor(at, Key.Down);
            Assert.Contains(at, rows[line].Select(p => p.Index));
            Assert.Equal(rows[line].MinBy(p => Math.Abs(Center(p.Index) - center)).Index, at);
        }
        Assert.Equal(90, panel.Neighbor(1, Key.End));
        Assert.Equal(90, panel.Neighbor(90, Key.Down));

        // 窓の幅を変えると、区切り直して幅いっぱいのまま
        UiThread.Layout(view, 1000, 800);
        Assert.NotEqual(width, panel.ViewportWidth);
        var first = Enumerable.Range(1, 90).TakeWhile(i => panel.PlaceOf(i).Top == panel.PlaceOf(1).Top).Last();
        Assert.Equal(panel.ViewportWidth, panel.PlaceOf(first).Right, 1.01);

        // 下まで送っても、見出しは作り直さずに残す
        var header = Find<AuthorHeader>(panel).Single();
        panel.SetVerticalOffset(panel.ExtentHeight);
        UiThread.Layout(view, 1000, 800);
        Assert.Same(header, Find<AuthorHeader>(panel).Single());

        double Center(int index) => panel.PlaceOf(index).Left + panel.PlaceOf(index).Width / 2;
    });

    /// <summary>プロフィールのサイトがほかの作者に登録してあれば、作者のページで知らせ、「別の人」で消える（2026-12-31 ユーザー指摘）。</summary>
    [Fact]
    public void Header_TellsWhenTheProfileBelongsToAnotherAuthor() => OnScreen(TwinShell(), "架空作家B", p =>
    {
        var note = Find<Border>(p.Header).Single(b => b.Name == "SameNote");
        Assert.Equal(Visibility.Visible, note.Visibility);
        Assert.Equal("プロフィールの pixiv は「架空作家A」に登録してあります。同じ人ですか？", Find<TextBlock>(note).Single(t => t.Name == "SameText").Text);
        Press(Find<Button>(note).Single(b => b.Name == "SameNo"));
        p.Desk.LoadAsync().GetAwaiter().GetResult();
        Assert.Equal(Visibility.Collapsed, note.Visibility);
        Assert.Empty(p.Desk.Book.FindByName("架空作家B")!.Data!.Elsewhere);
    });

    private ShellViewModel TwinShell()
    {
        var shell = Shell();
        // 作者の一覧は、画面を作ったときに読む
        _library.Store.NoteElsewhere(_library.Store.GetCreators().Single(c => c.Name == "架空作家B").Id, [CreatorAccounts.Parse(Pixiv)!]);
        return shell;
    }

    // ───────────── 作者別の画面 ─────────────

    /// <summary>札の人数・未登録の人の知らせ。知らせは閉じると、新しい人が増えるまで出ない。</summary>
    [Fact]
    public void Shelf_TellsAboutPeopleNotRegistered_UntilClosed() => OnScreen(Shell(), null, p =>
    {
        var strip = p.At<Border>("Strip");
        Assert.Equal(Visibility.Visible, strip.Visibility);
        Assert.Equal("3回以上保存しているのに、まだ登録していない作者が 1人います", p.At<TextBlock>("StripText").Text);
        Assert.Equal([("すべて", "2"), ("お気に入り", "1"), ("作品がある", "2"), ("まだない", "0"), ("未登録", "1")], Scopes());
        Assert.Equal("2 人", p.Shell.ArtistsCountText);

        Press(Find<Button>(strip).Single(b => b.Content as string == "見て登録する"));
        Assert.Equal(["架空の投稿者"], p.Desk.Book.Shown.Select(r => r.Name));
        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        Assert.Empty(p.At<ChipRow>("Chips").ShownTags); // 未登録の人にはタグがない
        Assert.Equal("未登録 1 人", p.Shell.ArtistsCountText);

        p.Desk.SetFilter(new());
        Assert.Equal(Visibility.Visible, strip.Visibility);
        Press(p.At<Button>("StripCloseButton"));
        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        p.Desk.LoadAsync().GetAwaiter().GetResult();
        Assert.Equal(Visibility.Collapsed, strip.Visibility);
        Assert.Equal(("未登録", "1"), Scopes()[^1]); // 札からは、いつでも見られる

        List<(string, string)> Scopes() => [.. Find<Chip>(p.At<ChipRow>("Chips")).Take(5).Select(c => (c.Text, c.Count))];
    });

    /// <summary>検索・タグ・絞り込みのメニュー。かけた絞り込みは札でも出て、押すと外れる。並べ方と確かめる絞り込みは、次に開いたときも同じ。</summary>
    [Fact]
    public void Shelf_FiltersAreVisible_AndRemembered()
    {
        var shell = Shell();
        OnScreen(shell, null, p =>
        {
            ContextMenu Filters() // 上の段の「フィルター」が出すもの
            {
                var made = new ContextMenu();
                p.Page.FillFilter(made);
                return made;
            }
            Assert.Equal(["#漫画", "#C109"], p.At<ChipRow>("Chips").ShownTags.Select(c => c.Text));
            Press(p.At<ChipRow>("Chips").ShownTags.First());
            Assert.Equal("漫画", p.Desk.Book.Filter.Tag);
            Press(p.At<ChipRow>("Chips").ShownTags.First()); // もう一度押すとやめる
            Assert.Null(p.Desk.Book.Filter.Tag);

            var menu = Filters();
            Assert.Equal(["年齢区分", "すべて", "全年齢だけ", "R-18 だけ", "登録の内容を確かめる", "すべて", "アイコンがない", "アカウントが 1 つ以下", "同じ人かもしれない"],
                menu.Items.OfType<MenuItem>().Select(i => (string)i.Header));
            Choose(menu, "R-18 だけ");
            Choose(Filters(), "アイコンがない");
            Assert.Equal(["架空作家A"], p.Desk.Book.Shown.Select(r => r.Name));
            Assert.True(shell.IsFilterOn); // 上の段のボタンの、絞り込んでいる印
            Press(Find<Chip>(p.At<ChipRow>("Chips")).Single(c => c.Text == "R-18 だけ"));
            Assert.Equal(["架空作家A", "架空作家B"], p.Desk.Book.Shown.Select(r => r.Name));

            p.Desk.SetFilter(p.Desk.Book.Filter with { Sort = CreatorSort.MostSaved, Text = "どこにもない言葉" });
            Assert.Equal(Visibility.Visible, p.At<UIElement>("EmptyState").Visibility);
            Assert.Equal(("「どこにもない言葉」に合う作者はいません", "絞り込みをやめて探す"), (p.At<TextBlock>("EmptyTitle").Text, (string)p.At<Button>("EmptyButton").Content));
            Assert.Equal("どこにもない言葉", p.Page.SearchBox.Text);
            Press(p.At<Button>("EmptyButton")); // ほかの絞り込みだけをやめて、同じ言葉で探す
            Assert.Equal("「どこにもない言葉」を作者に登録", (string)p.At<Button>("EmptyButton").Content);
            p.Desk.SetFilter(p.Desk.Book.Filter with { Text = "", Review = CreatorReviewFilter.NoAvatar });
            Assert.Equal("", p.Page.SearchBox.Text);
            Assert.Equal(Visibility.Collapsed, p.At<UIElement>("EmptyState").Visibility);
        });

        OnScreen(_library.Open(), null, p => Assert.Equal(new CreatorFilter(Review: CreatorReviewFilter.NoAvatar, Sort: CreatorSort.MostSaved), p.Desk.Book.Filter));

        static void Choose(ContextMenu menu, string header) => menu.Items.OfType<MenuItem>().Last(i => (string)i.Header == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    /// <summary>登録したばかりの人は、絞り込みで隠れていても見せる。</summary>
    [Fact]
    public void Shelf_RevealsThePersonJustRegistered() => OnScreen(Shell(), null, p =>
    {
        p.Desk.SetFilter(new CreatorFilter(CreatorScope.Favorite));
        var revealed = (Action<string>)typeof(CreatorDesk).GetField("Revealed", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(p.Desk)!;
        _library.Register("架空の新しい人");

        revealed("架空の新しい人"); // 登録の窓で「登録」を押したとき
        p.Desk.LoadAsync().GetAwaiter().GetResult();
        p.Layout();

        Assert.Equal(CreatorScope.All, p.Desk.Book.Filter.Scope);
        Assert.Equal("架空の新しい人", p.At<CreatorShelf>("Shelf").Current!.Name);
        Assert.True(p.At<CreatorShelf>("Shelf").TileOf(p.At<CreatorShelf>("Shelf").Current!)!.IsCurrent);
    });
}
