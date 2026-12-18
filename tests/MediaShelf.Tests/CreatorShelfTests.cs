using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>作者の棚の部品（2026-12-16）: 上の札の段・カードの並び・カード 1 枚。名前はすべて架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class CreatorShelfTests
{
    private const string Theme = "pack://application:,,,/MediaShelf;component/Themes/Theme.xaml";

    // このクラスだけを実行しても pack: の URI（Theme.xaml）が読めるように、先に WPF の Application の初期化を走らせる
    static CreatorShelfTests() => System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        body();
    });

    // ───────────── 上の札の段 ─────────────

    private sealed record Chips(Grid Window, ChipRow Row, IReadOnlyList<Chip> Always, IReadOnlyList<Chip> Tags, Chip More, Button Action)
    {
        public void Layout(double width) => UiThread.Layout(Window, width, 400);

        public Rect PlaceOf(UIElement child) => new(child.TranslatePoint(default, Row), child.RenderSize);

        public List<string> Shown => [.. Row.ShownTags.Select(t => t.Text)];

        /// <summary>札の段が使う高さ。</summary>
        public double Height => Row.DesiredSize.Height;
    }

    private static Chips MakeChips(int tags, int others, int? chosen = null)
    {
        var window = new Grid();
        window.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(Theme) });
        var row = new ChipRow { VerticalAlignment = VerticalAlignment.Top };
        window.Children.Add(row);
        Chip[] always = [new("すべて", "432") { IsOn = true }, new("お気に入り", "213"), new("作品がある", "219"), new("まだない", "213"), new("未登録", "42")];
        Chip[] chips = [.. Enumerable.Range(1, tags).Select(i => new Chip($"#架空のタグ{i:00}", $"{100 - i}") { IsOn = i == chosen })];
        var more = new Chip(ChipRow.OtherTags, "");
        var action = new Button { Content = "作者を登録", Width = 118, Height = 34 };
        row.Fill(always, chips, others, more, action);
        return new(window, row, always, chips, more, action);
    }

    /// <summary>タグの札は、先頭から入るだけを 1 段に出し、残りの数を「ほかのタグ」に出す。ボタンはいつも右端。</summary>
    [Theory]
    [InlineData(1380)]
    [InlineData(1150)]
    [InlineData(940)]
    public void ChipRow_ShowsAsManyTagsAsFit_InOneLine(double width) => OnUi(() =>
    {
        var chips = MakeChips(tags: 16, others: 72);

        chips.Layout(width);

        var shown = chips.Shown.Count;
        Assert.InRange(shown, 1, 15);
        Assert.Equal(chips.Tags.Take(shown).Select(t => t.Text), chips.Shown);
        Assert.Equal((ChipRow.OtherTags, $"{88 - shown}"), (chips.More.Text, chips.More.Count));
        Assert.Equal(34, chips.Height); // 1 段
        var placed = chips.Always.Concat(chips.Tags.Take(shown)).Append(chips.More).Select(chips.PlaceOf).ToList();
        for (var i = 1; i < placed.Count; i++)
            Assert.True(placed[i].Left >= placed[i - 1].Right, "札が重なっている");
        Assert.True(chips.PlaceOf(chips.Action).Left - placed[^1].Right >= 20);
        Assert.Equal(width, chips.PlaceOf(chips.Action).Right);
        // 次の札を出すだけの幅は、残っていない
        Assert.True(placed[^1].Right + chips.Tags[shown].DesiredSize.Width + 8 > chips.PlaceOf(chips.Action).Left - 24);
    });

    /// <summary>広ければタグを全部出し、「ほかのタグ」はなくす。窓の幅を変えると、入る数と残りの数も変わる（札の文字が切れない）。</summary>
    [Fact]
    public void ChipRow_FollowsTheWidthOfTheWindow() => OnUi(() =>
    {
        var chips = MakeChips(tags: 12, others: 0);
        chips.Layout(2600);
        Assert.Equal(12, chips.Shown.Count);
        Assert.Equal(Visibility.Hidden, chips.More.Visibility);

        var before = 13;
        foreach (var width in new[] { 1400.0, 1200, 1000, 1400 })
        {
            chips.Layout(width);
            var rest = 12 - chips.Shown.Count;
            Assert.Equal($"{rest}", chips.More.Count);
            Assert.Equal(Visibility.Visible, chips.More.Visibility);
            Assert.NotEqual(before, rest);
            before = rest;
            // 数字の桁が変わっても、札の中の文字が収まっている
            var label = (TextBlock)chips.More.Content;
            var whole = new TextBlock { Text = string.Concat(label.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)), FontFamily = label.FontFamily, FontSize = label.FontSize };
            whole.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(label.ActualWidth >= whole.DesiredSize.Width - 0.5, $"「{whole.Text}」の幅 {label.ActualWidth:0} が {whole.DesiredSize.Width:0} より狭い");
        }
    });

    /// <summary>選んでいるタグは、入らない所にあっても出す。決まった札だけで幅を使い切る狭い窓では折り返し、タグは「タグ」の札のメニューから選ぶ。</summary>
    [Fact]
    public void ChipRow_AlwaysShowsTheChosenTag_AndWrapsWhenNarrow() => OnUi(() =>
    {
        var chips = MakeChips(tags: 16, others: 4, chosen: 16);
        chips.Layout(1000);
        Assert.Contains("#架空のタグ16", chips.Shown);
        Assert.Equal(34, chips.Height);
        Assert.Equal($"{20 - chips.Shown.Count}", chips.More.Count);

        var narrow = MakeChips(tags: 16, others: 4);
        narrow.Layout(560);
        Assert.Empty(narrow.Shown);
        Assert.Equal((ChipRow.AllTags, "20"), (narrow.More.Text, narrow.More.Count));
        Assert.InRange(narrow.Height, 60, 80); // 2 段
        Assert.Equal(560, narrow.PlaceOf(narrow.Action).Right);
        Assert.All(narrow.Always.Append(narrow.More).Select(narrow.PlaceOf), p => Assert.True(p.Right <= 560 && (p.Top > 30 || p.Right <= 560 - 118 - 20)));
    });

    // ───────────── 棚 ─────────────

    private static ArtistRow Person(string name, int works = 3, bool isFavorite = false, FoundAccount? found = null, IReadOnlyList<WorkRow>? covers = null, bool isRegistered = true) =>
        new(new Artist(name, name, isRegistered ? new CreatorSummary(name.GetHashCode(), name, null, null, isFavorite, [], [], 0, 0, default) : null, name),
            works == 0 ? null : new AuthorItem(name, name, works, ["画像"]) { Media = [new("画像", works)], Covers = covers ?? [] }, found);

    /// <summary>カードの名前の下の文は、入らなければ「・」のところで 2 行に分ける（2 つ目のメディアの件数が切れて見えないことがないように）。</summary>
    [Fact]
    public void CardText_FoldsBetweenMedia_SoNoCountIsCut()
    {
        var two = Of(("架空の長いメディア", 14), ("もう 1 つのメディア", 3));
        Assert.Equal(["架空の長いメディア 14・もう 1 つのメディア 3"], CreatorTile.SubLines(two, 2, _ => true));
        Assert.Equal(["架空の長いメディア 14", "もう 1 つのメディア 3"], CreatorTile.SubLines(two, 2, Within(14)));
        Assert.Equal(["17作品"], CreatorTile.SubLines(two, 1, Within(14))); // 名前が 2 行で、1 行しか空いていない

        var many = Of(("画像", 1234), ("漫画", 40), ("動画", 3), ("音声", 2));
        Assert.Equal(["画像 1,234・漫画 40・ほか 5"], CreatorTile.SubLines(many, 2, _ => true));
        Assert.Equal(["画像 1,234・漫画 40", "動画 3・音声 2"], CreatorTile.SubLines(many, 2, Within(14)));
        Assert.Equal(["画像 1,234", "ほか 45"], CreatorTile.SubLines(many, 2, Within(9)));

        // 1 つのメディアと、まだ登録していない人（保存した回数・日付）
        Assert.Equal(["架空の長いメディア 14"], CreatorTile.SubLines(Of(("架空の長いメディア", 14)), 2, Within(5)));
        var found = Person("架空の投稿者", found: new FoundAccount(Sources.Pixiv, "1", 7, new DateTimeOffset(2020, 12, 10, 3, 0, 0, TimeSpan.Zero)), isRegistered: false);
        Assert.Equal(["7回保存", "2020年12月10日"], CreatorTile.SubLines(found, 2, Within(14)));

        static Func<string, bool> Within(int letters) => text => text.Length <= letters;
        static ArtistRow Of(params (string Label, int Count)[] media) => new(new Artist("架空作家", "架空作家", null, "架空作家"),
            new AuthorItem("架空作家", "架空作家", media.Sum(m => m.Count), []) { Media = [.. media.Select(m => new AuthorMediaCount(m.Label, m.Count))] });
    }

    private static List<ArtistRow> People(int count, string head = "架空作家") => [.. Enumerable.Range(1, count).Select(i => Person($"{head}{i:000}"))];

    private static (CreatorShelf Shelf, ScrollViewer Scroller, Action Layout) MakeShelf(IReadOnlyList<ShelfSection> sections, double width = 1170, double height = 660)
    {
        var shelf = new CreatorShelf();
        var scroller = new ScrollViewer { CanContentScroll = true, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = shelf };
        shelf.Show(sections, toTop: true);
        void Layout() => UiThread.Layout(scroller, width, height);
        Layout();
        return (shelf, scroller, Layout);
    }

    private static Rect PlaceOf(CreatorShelf shelf, CreatorTile tile) => new(tile.TranslatePoint(default, shelf), tile.RenderSize);

    /// <summary>日付の列（2026-12-16）から移る: その人の段がいちばん上に来る。まとまりの始めなら、見出しから。</summary>
    [Fact]
    public void Shelf_GoesToAPerson_ForTheDateRail() => OnUi(() =>
    {
        var (first, second) = (People(60), People(60, "架空の人"));
        var (shelf, scroller, layout) = MakeShelf([new("", CardShape.Picture, first), new("架空の見出し", CardShape.Slim, second)]);
        Assert.Same(first[0], shelf.TopRow);
        shelf.ScrollToRow(first[32]);
        layout();
        Assert.Same(first[30], shelf.TopRow); // 5 人ずつの段の始め
        Assert.Equal(0, PlaceOf(shelf, shelf.TileOf(first[32])!).Top, 1.0);
        shelf.ScrollToRow(second[0]);
        layout();
        Assert.Same(second[0], shelf.TopRow);
        Assert.InRange(PlaceOf(shelf, shelf.TileOf(second[0])!).Top, 20, 60); // 上に見出し
    });

    /// <summary>何百人いても、作るのは見えている所と前後だけ。カードは幅いっぱいに、同じ大きさで並ぶ。</summary>
    [Theory]
    [InlineData(1170, 200, 5)]
    [InlineData(1170, 150, 7)]
    [InlineData(1170, 280, 4)]
    [InlineData(520, 200, 2)]
    [InlineData(1920, 200, 8)]
    public void Shelf_FillsTheWidth_AndMakesOnlyWhatIsNearTheScreen(double width, double card, int columns) => OnUi(() =>
    {
        var people = People(600);
        var (shelf, scroller, layout) = MakeShelf([new("", CardShape.Picture, people)], width);
        shelf.CardWidth = card;
        layout();

        Assert.Equal(columns, shelf.Columns);
        for (var offset = 0.0; ; offset += 900)
        {
            scroller.ScrollToVerticalOffset(offset);
            layout();
            Assert.InRange(shelf.Tiles.Count, columns, 600 / 3);
            var places = shelf.Tiles.Select(t => (t.Row, Place: PlaceOf(shelf, t))).OrderBy(t => t.Place.Top).ThenBy(t => t.Place.Left).ToList();
            Assert.Equal(places.Select(p => p.Row!.Name).Order(StringComparer.Ordinal), places.Select(p => p.Row!.Name)); // 左上から順に
            Assert.Single(places.Select(p => p.Place.Size).Distinct());
            foreach (var line in places.GroupBy(p => p.Place.Top).SkipLast(1))
            {
                Assert.Equal(columns, line.Count());
                Assert.Equal((0.0, width), (line.First().Place.Left, line.Last().Place.Right));
            }
            Assert.Contains(places, p => p.Place.Top <= 16 && p.Place.Bottom >= 0); // 見えている所が空いていない
            if (offset >= scroller.ScrollableHeight)
                break;
        }
        Assert.NotNull(shelf.TileOf(people[^1]));
    });

    /// <summary>裏で読み直して人が増えても、見ていた人は同じ場所のまま。絞り込みを変えたときは、いちばん上から。</summary>
    [Fact]
    public void Shelf_KeepsThePersonInView_WhenTheListIsReread() => OnUi(() =>
    {
        var (shelf, scroller, layout) = MakeShelf([new("", CardShape.Picture, People(300))]);
        scroller.ScrollToVerticalOffset(2500);
        layout();
        var (name, top) = FirstShown();

        shelf.Show([new("", CardShape.Picture, [.. People(14, "架空サークル"), .. People(300)])], toTop: false);
        layout();

        Assert.Equal(top, PlaceOf(shelf, shelf.Tiles.Single(t => t.Row!.Name == name)).Top); // 何列目かは変わっても、高さは同じ
        Assert.True(shelf.VerticalOffset > 2500);
        shelf.Show([new("", CardShape.Picture, People(300))], toTop: true);
        layout();
        Assert.Equal(0, shelf.VerticalOffset);
        Assert.Equal("架空作家001", FirstShown().Name);

        // いちばん上を見ているときは、上のまま（新しい人が見える）
        shelf.Show([new("", CardShape.Picture, [.. People(1, "架空サークル"), .. People(300)])], toTop: false);
        layout();
        Assert.Equal("架空サークル001", FirstShown().Name);

        (string Name, double Top) FirstShown() =>
            shelf.Tiles.Select(t => (t.Row!.Name, PlaceOf(shelf, t).Top, PlaceOf(shelf, t).Bottom, PlaceOf(shelf, t).Left)).Where(t => t.Bottom > 0).OrderBy(t => t.Top).ThenBy(t => t.Left).Select(t => (t.Name, t.Top)).First();
    });

    /// <summary>手元に作品がない人は、見出しを付けて、低いカードで下に並べる。誰もいないまとまりは、見出しも出さない。</summary>
    [Fact]
    public void Shelf_PutsPeopleWithoutWorksInLowCards() => OnUi(() =>
    {
        var (shelf, _, _) = MakeShelf(
            [new("", CardShape.Picture, People(6)), new("手元にまだ作品がない人", CardShape.Slim, [.. Enumerable.Range(1, 7).Select(i => Person($"架空の新人{i}", works: 0))]), new("ほかの人", CardShape.Found, [])]);

        var tiles = shelf.Tiles.ToDictionary(t => t.Row!.Name, t => PlaceOf(shelf, t));
        Assert.Equal(13, tiles.Count);
        Assert.Equal(CreatorTile.HeightOf(CardShape.Picture, tiles["架空作家001"].Width), tiles["架空作家001"].Height);
        Assert.Equal(52, tiles["架空の新人1"].Height);
        var header = Assert.Single(Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(shelf)).Select(i => VisualTreeHelper.GetChild(shelf, i)).OfType<TextBlock>());
        Assert.Equal("手元にまだ作品がない人　7人", string.Concat(header.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)));
        var at = header.TranslatePoint(default, shelf).Y;
        Assert.InRange(at, tiles["架空作家006"].Bottom, tiles["架空の新人1"].Top - header.ActualHeight);
        Assert.Equal(tiles["架空の新人1"].Top, tiles["架空の新人5"].Top);
        Assert.Equal(tiles["架空の新人1"].Left, tiles["架空の新人6"].Left);
    });

    /// <summary>畳んだまとまりは見出しと人数だけ。見出しの右のボタンで知らせる。</summary>
    [Fact]
    public void Shelf_DrawsOnlyTheHeaderOfClosedSections() => OnUi(() =>
    {
        var (shelf, scroller, layout) = MakeShelf(
            [new("最近の人", CardShape.Picture, People(4)), new("久しぶりの人", CardShape.Picture, People(6, "架空の絵師"), ShelfAction.ShowNext),
                new("ほかのお気に入り", CardShape.Slim, People(40, "架空の人"), ShelfAction.Open, IsClosed: true)], height: 900);
        scroller.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri(Theme) }); // 本物の見た目で、見出しの高さに入るか
        scroller.SetResourceReference(Control.BackgroundProperty, "ShellPanelBrush");
        layout();
        Assert.Equal(10, shelf.Tiles.Count);
        var buttons = Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(shelf)).Select(i => VisualTreeHelper.GetChild(shelf, i)).OfType<StackPanel>().Select(p => p.Children.OfType<Button>().Single()).ToList();
        Assert.Equal(["ほかの人を見る", "見る"], buttons.Select(b => b.Content));
        Assert.All(buttons, b => Assert.InRange(b.ActualHeight, 20, 26)); // 見出しの高さからはみ出さない
        var pressed = new List<ShelfAction>();
        shelf.SectionPressed += pressed.Add;
        foreach (var button in buttons)
            button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal([ShelfAction.ShowNext, ShelfAction.Open], pressed);
        var shot = new System.Windows.Media.Imaging.RenderTargetBitmap(1170, 900, 96, 96, PixelFormats.Pbgra32);
        shot.Render(scroller);
        var png = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "MediaShelf.Tests", "favorites-shelf.png");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(png)!);
        using var file = System.IO.File.Create(png);
        new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(shot) } }.Save(file);
    });

    /// <summary>矢印・Home / End・PageDown で選び、Enter で開く。見えない所へ移ったら、見えるまで動かす。</summary>
    [Fact]
    public void Shelf_CanBeUsedWithTheKeyboard() => OnUi(() =>
    {
        var people = People(60);
        List<ArtistRow> low = [.. Enumerable.Range(1, 3).Select(i => Person($"架空の新人{i}", works: 0))];
        var (shelf, _, layout) = MakeShelf([new("", CardShape.Picture, people), new("手元にまだ作品がない人", CardShape.Slim, low)]);
        ArtistRow? opened = null;
        shelf.Opened += row => opened = row;
        Assert.False(shelf.HandleKey(Key.Enter)); // まだ選んでいない

        Press(Key.Down, people[0]); // 見えている最初の人から
        Press(Key.Right, people[1]);
        Press(Key.Down, people[6]);
        Press(Key.Left, people[5]);
        Press(Key.Left, people[4]); // 段の左端の次は、前の段の右端
        Assert.True(shelf.HandleKey(Key.Enter));
        Assert.Same(people[4], opened);
        Press(Key.PageDown, people[19]); // 1 画面ぶん下の、同じ列
        Press(Key.End, low[2]);
        Press(Key.Right, low[2]); // 端では動かない
        Press(Key.Up, people[57]);
        Press(Key.Home, people[0]);
        Assert.Equal(0, shelf.VerticalOffset);
        Assert.False(shelf.HandleKey(Key.A));

        // 登録した人を見せる（棚の下のほうでも）
        shelf.Reveal(low[1].Key);
        layout();
        Assert.Same(low[1], shelf.Current);
        AssertShown(low[1]);

        void Press(Key key, ArtistRow expected)
        {
            Assert.True(shelf.HandleKey(key));
            layout();
            Assert.Equal(expected.Name, shelf.Current!.Name);
            AssertShown(expected);
        }

        void AssertShown(ArtistRow row)
        {
            var place = PlaceOf(shelf, shelf.TileOf(row)!);
            Assert.True(place.Top >= -0.5 && place.Bottom <= shelf.ViewportHeight + 0.5, $"{row.Name} が見えていない（{place.Top:0}〜{place.Bottom:0}）");
            Assert.True(shelf.TileOf(row)!.IsCurrent);
        }
    });

    /// <summary>カードを押すと開く。真ん中のボタン（Ctrl を押しながら）なら新しいタブ。登録していない人の「登録」だけは、登録の窓。</summary>
    [Fact]
    public void Shelf_TellsWhatWasPressed() => OnUi(() =>
    {
        var stranger = Person("架空の投稿者", isRegistered: false, found: new(Sources.Pixiv, "900", 7, DateTimeOffset.Now));
        var known = Person("架空作家A");
        var (shelf, _, _) = MakeShelf([new("", CardShape.Found, [stranger]), new("ほかの人", CardShape.Picture, [known])]);
        var log = new List<string>();
        shelf.Opened += r => log.Add("開く " + r.Name);
        shelf.OpenedInNewTab += r => log.Add("新しいタブ " + r.Name);
        shelf.RegisterRequested += r => log.Add("登録 " + r.Name);
        var tile = shelf.TileOf(stranger)!;
        var register = Enumerable.Range(0, (int)tile.ActualHeight).SelectMany(y => Enumerable.Range(0, (int)tile.ActualWidth).Select(x => new Point(x, y))).First(tile.IsOnRegister);
        register.Offset(20, 10);

        tile.Press(new Point(20, 20));
        tile.Press(register);
        tile.Press(new Point(20, 20), newTab: true);
        shelf.TileOf(known)!.Press(register);

        Assert.Equal(["開く 架空の投稿者", "登録 架空の投稿者", "新しいタブ 架空の投稿者", "開く 架空作家A"], log);
        tile.SetHover(true, register);
        Assert.Contains("作者に登録する", (string)tile.ToolTip);
        tile.SetHover(true, new Point(20, 20));
        Assert.StartsWith("架空の投稿者\npixiv：7回保存しています", (string)tile.ToolTip);
    });

    // ───────────── カード ─────────────

    private static WorkRow Work(string name, Color color, MediaKind kind = MediaKind.Image)
    {
        var row = new WorkRow(new WorkSummary("w" + name, "r1", @"60_picture\" + name, WorkUnit.File, kind, name, AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow), "ルート", RootState.Online);
        var pixels = Enumerable.Range(0, 40 * 60).SelectMany(i => i % 40 < 20 ? new[] { color.B, color.G, color.R, (byte)255 } : new byte[] { 0, 0, 0, 255 }).ToArray(); // 左半分だけ色
        var picture = BitmapSource.Create(40, 60, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4);
        picture.Freeze();
        row.SetThumbnail(picture);
        return row;
    }

    private static CreatorTile Show(ArtistRow person, CardShape shape, double width = 220)
    {
        var tile = new CreatorTile();
        tile.Show(person, shape);
        UiThread.Layout(tile, width, CreatorTile.HeightOf(shape, width));
        return tile;
    }

    private static Color At(CreatorTile tile, double x, double y)
    {
        var bitmap = new RenderTargetBitmap((int)tile.ActualWidth, (int)tile.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(tile);
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect((int)x, (int)y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    /// <summary>絵は、左に大きく 1 枚と右に 2 枚。1 枚だけの人は幅いっぱい。あとから読めた絵も出る。</summary>
    [Fact]
    public void Tile_ShowsTheNewestPictures() => OnUi(() =>
    {
        WorkRow[] works = [Work("1", Colors.Red), Work("2", Colors.Lime), Work("3", Colors.Blue)];
        var tile = Show(Person("架空作家A", covers: works), CardShape.Picture);
        var height = tile.ActualHeight - 64;
        Assert.Equal((Colors.Red, Colors.Lime, Colors.Blue), (At(tile, 30, 20), At(tile, 150, 20), At(tile, 150, height - 20)));

        var one = Show(Person("架空作家B", covers: [works[1]]), CardShape.Picture);
        Assert.Equal((Colors.Lime, Colors.Black), (At(one, 30, 20), At(one, 190, 20)));

        var late = new WorkRow(works[0].Work with { Id = "w9" }, "ルート", RootState.Online);
        var waiting = Show(Person("架空作家C", covers: [late]), CardShape.Picture);
        Assert.Equal(Color.FromRgb(0x3A, 0x3A, 0x3F), At(waiting, 30, 20));
        late.SetThumbnail(works[2].Thumbnail);
        Assert.Equal(Colors.Blue, At(waiting, 30, 20));
    });

    /// <summary>
    /// 2026-11-14 ユーザー指摘「タグ別で見た時にサムネがぼかされる（設定に準拠してほしい）」: 棚の絵も、作品のぼかし（設定）に合わせる。
    /// 「マウスを乗せたら見せる」の設定なら、乗せている間だけ見せる。
    /// </summary>
    [Fact]
    public void Tile_BlursWhatTheSettingsSay() => OnUi(() =>
    {
        var work = Work("1", Colors.Red);
        var tile = Show(Person("架空作家A", covers: [work]), CardShape.Picture);
        Assert.Null(Blur());

        (work.IsBlurred, work.BlurRadius) = (true, 22);
        Assert.Equal(22, Blur());
        tile.SetHover(true, new Point(20, 20));
        Assert.Equal(22, Blur());

        tile.SetHover(false, default);
        tile.RevealOnHover = true;
        tile.SetHover(true, new Point(20, 20));
        Assert.Null(Blur());
        tile.SetHover(false, default);
        Assert.Equal(22, Blur());
        work.IsBlurred = false;
        Assert.Null(Blur());

        double? Blur()
        {
            var pictures = VisualTreeHelper.GetChild(tile, 1);
            var paint = (Visual)VisualTreeHelper.GetChild(VisualTreeHelper.GetChild(pictures, 0), 0);
            return (VisualTreeHelper.GetEffect(paint) as BlurEffect)?.Radius;
        }
    });

    /// <summary>名前が 1 行に入らなければ 2 行まで使う（切れると、誰か分からない）。</summary>
    [Fact]
    public void Tile_ShowsLongNamesInTwoLines() => OnUi(() =>
    {
        var tile = Show(Person("架空作家A"), CardShape.Picture);
        var one = tile.NameText("架空作家A", 15, FontWeights.Bold, 130, 1);
        var smaller = tile.NameText("架空のサークルABCDE", 15, FontWeights.Bold, 130, 1);
        var two = tile.NameText("架空の長い名前のサークル制作委員会", 15, FontWeights.Bold, 130, 1);

        Assert.True(smaller.Height < one.Height && smaller.Width <= 130); // 少し長いだけなら、字を小さくして 1 行
        Assert.InRange(two.Height, smaller.Height * 1.9, smaller.Height * 2.1);
        Assert.True(two.Width <= 130);
        Assert.True(two.Height + 18 < 64); // 下の件数の文と合わせて、絵の下に入る
    });

    /// <summary>片付けたカードは、前の人の絵の知らせを受け取らない（使い回しても、前の人の絵が出ない）。</summary>
    [Fact]
    public void Tile_ForgetsThePersonWhenPutAway() => OnUi(() =>
    {
        var work = Work("1", Colors.Red);
        var tile = Show(Person("架空作家A", covers: [work]), CardShape.Picture);
        tile.Show(null, CardShape.Picture);
        Assert.Null(tile.ToolTip);
        work.SetThumbnail(Work("2", Colors.Lime).Thumbnail);

        tile.Show(Person("架空作家B", works: 1), CardShape.Picture);
        Assert.Equal(Color.FromRgb(0x3A, 0x3A, 0x3F), At(tile, 30, 20)); // 絵のない人の地
        Assert.StartsWith("架空作家B", Assert.IsType<string>(tile.ToolTip));
    });
}
