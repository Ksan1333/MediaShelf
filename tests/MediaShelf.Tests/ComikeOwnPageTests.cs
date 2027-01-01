using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Collecting.Tests;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>コミケラボの一覧がない回（C110 から）の画面：公式の地図を読む窓と、告知の文・CSV から入れるサークル。回の日付のほかは架空で、外へはつながない。</summary>
[Collection(ViewCollection.Name)]
public sealed class ComikeOwnPageTests : IDisposable
{
    readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    sealed class Site(Func<string, byte[]?> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = answer(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new ByteArrayContent(body ?? []), RequestMessage = request });
        }
    }

    /// <summary>島 7 つ（い〜く）と壁「あ」の、架空のホール。</summary>
    static byte[] Hall()
    {
        var hall = new FakeHallMap();
        hall.Ink(0.8);
        for (var i = 0; i < 7; i++)
            hall.Island("いうえおかきく"[i], 560 - i * 62, 107.2, 9, 9, 6);
        for (var i = 0; i < 12; i++) hall.Desk(1 + i, 200 + i * 11.4, 440, 11.4, 7.6);
        hall.Letter('あ', 300, 420);
        return hall.ToPdf();
    }

    const string Page = """<a href="C110Map_w12_B4.pdf">西12</a> <a href="C110Map_s12_B4.pdf">南12</a>""";

    /// <param name="demo">架空の C109（4 つのホールの配置図と、3 日分のお気に入り）を開く。</param>
    async Task<(ComikePage Page, Store Store, List<string> Status)> OpenAsync(bool demo = false)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        var store = new Store(Path.Combine(folder, "collect.db"));
        if (demo)
            DemoComike.Write(store, folder);
        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()), new FakeRecycleBin { Holding = _temp.Combine("recycle-bin") });
        var status = new List<string>();
        var page = new ComikePage(new ShellViewModel(library, new ComikePageTests.NullOpener(), new ComikePageTests.Dialogs()), store, Path.Combine(folder, "comike"), status.Add,
            () => Task.FromResult<Microsoft.Web.WebView2.Core.CoreWebView2Environment?>(null), _ => { }, _ => { }, DemoComike.Thumbnails, () => demo ? new(2026, 12, 20) : new DateOnly(2027, 8, 1));
        await page.ShowEventAsync(demo ? "C109" : "C110");
        UiThread.Layout(page, 1200, 800);
        return (page, store, status);
    }

    static T Find<T>(ComikePage page, string name) where T : class => (T)page.FindName(name);

    [Fact]
    public void Dialog_ReadsTheOfficialMaps_AndAsksAboutWhatItCouldNotRead() => UiThread.Run(async () =>
    {
        var finder = new EventFinder(_temp.Combine("comike"), new Site(url => url.EndsWith("C110CtlgMap.html", StringComparison.Ordinal) ? Encoding.UTF8.GetBytes(Page) : url.EndsWith("_w12_B4.pdf", StringComparison.Ordinal) ? Hall() : url.EndsWith(".pdf", StringComparison.Ordinal) ? "<html>"u8.ToArray() : null));
        var dialog = new ComikeMapDialog(finder, Comike.Event("C110"), _ => { }, () => FakeHallMap.Letters);
        await dialog.LoadAsync();
        UiThread.Layout(dialog.Content, 1100, 700);
        var (hall, draft) = Assert.Single(dialog.Drafts);
        Assert.Equal("west12", hall);
        Assert.Equal(7 * 48 + 12, draft.Map.Desks.Count);
        Assert.True(dialog.CanUse, dialog.Warning); // 南は読めなくても、西だけ使える
        Assert.Contains("読めました", dialog.Message);

        // まだ公開されていない
        var early = new ComikeMapDialog(new EventFinder(_temp.Combine("comike"), new Site(_ => null)), Comike.Event("C110"), _ => { }, () => []);
        await early.LoadAsync();
        Assert.Contains("まだ公開されていません", early.Message);
        Assert.False(early.CanUse);
    });

    [Fact]
    public void Draft_CanBeCorrected_AndIsNotUsedWhileANumberIsTwice()
    {
        ComikeDesk Desk(string block, int number, double x, bool wall) => new(new(x, 0, 8, 8), block, number, true, false, wall, "");
        var doubt = new MapDoubt(MapDoubtKind.Number, "あ", 5, 2, new(40, 0, 20, 8));
        var draft = new ComikeMapDraft(new(new(0, 0, 100, 10), 8, [Desk("い", 1, 0, false), Desk("い", 2, 10, false), Desk("あ", 5, 40, true), Desk("あ", 6, 50, true), Desk("あ", 7, 70, true)],
            [new(new(5, 5), 8, "い")], [], [], [], []), [doubt], 1);
        Assert.Equal(["あ07"], draft.Renumber(doubt, 6).Twice);
        Assert.Empty(draft.Renumber(doubt, 8) is var moved ? moved.Twice.Concat(moved.Doubts.Select(d => d.Block)) : []);
        Assert.Equal([8, 9], moved.Map.Desks.Where(d => d.Wall && d.Rect.X < 60).Select(d => d.Number));
        Assert.Equal(3, draft.Renumber(doubt, null).Map.Desks.Count);
        var renamed = draft.Rename("い", "う").SetOffDays("う", "2");
        Assert.Equal(("う", "う"), (renamed.Map.Labels[0].Text, renamed.Map.Desks[0].Block));
        Assert.False(renamed.Map.Desks[0].IsOn(2));
        Assert.True(renamed.Map.Desks[2].IsOn(2));
    }

    static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    static void Press(ContextMenu menu, string text) => menu.Items.OfType<MenuItem>().Single(i => ((string)i.Header).StartsWith(text, StringComparison.Ordinal)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    static void Turn(ComikePage page, string name, bool on)
    {
        var button = Find<System.Windows.Controls.Primitives.ToggleButton>(page, name);
        button.IsChecked = on;
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
    }

    /// <summary>地図を開き、「回る順」を押す。</summary>
    async Task<(ComikePage Page, Store Store)> OpenRouteAsync(string hall)
    {
        var (page, store, _) = await OpenAsync(demo: true);
        page.ShowSample("map", null);
        var halls = Find<ListBox>(page, "HallTabs");
        halls.SelectedItem = halls.Items.Cast<ComikeTab>().First(t => t.Key == hall);
        Turn(page, "RouteMode", true);
        await page.RouteTask;
        UiThread.Layout(page, 1300, 900);
        return (page, store);
    }

    static List<ComikeEntry> Listed(ComikePage page) => [.. Find<ListBox>(page, "MapList").Items.OfType<ComikeEntry>()];

    [Fact]
    public void Route_CanBeChosenByLength_AndChangedByHand() => UiThread.Run(async () =>
    {
        var (page, store) = await OpenRouteAsync("west12");
        string Plan(string key) => store.GetComikePlan("C109").GetValueOrDefault(key, "");
        var auto = Listed(page).Where(e => e.RouteNumber is not null).ToList();
        Assert.True(auto.Count > 3);
        Assert.Equal(Enumerable.Range(1, auto.Count), auto.Select(e => e.RouteNumber!.Value));
        Assert.Equal("◎を先に ▾", Find<Button>(page, "RouteOrder").Content);

        // 並べ方ごとの長さを比べて選ぶ
        var menu = await page.CreateRouteMenuAsync();
        var texts = menu.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToList();
        Assert.All(texts.Take(3), t => Assert.Matches("約 [0-9,]+ m", t));
        Assert.Equal([false, true, false], menu.Items.OfType<MenuItem>().Take(3).Select(i => i.IsChecked));
        Press(menu, "近い順");
        await page.RouteTask;
        Assert.Equal(("0", "近い順 ▾"), (Plan("must"), Find<Button>(page, "RouteOrder").Content));
        Press(await page.CreateRouteMenuAsync(), "なるべく広い");
        await page.RouteTask;
        Assert.Equal("1", Plan("wide"));

        // 2 番目を 1 つあとへ。足した所も入れた順を守り、「自動の順に戻す」で消える
        var before = Listed(page).Where(e => e.RouteNumber is not null).ToList();
        page.OnRouteDown(new Button { DataContext = before[1] }, new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await page.RouteTask;
        var moved = Listed(page).Where(e => e.RouteNumber is not null).ToList();
        Assert.Equal([before[0], before[2], before[1], .. before.Skip(3)], moved);
        Assert.Equal(("自分で直した順 ▾", string.Join(' ', moved.Select(e => e.Circle.Id))), (Find<Button>(page, "RouteOrder").Content, Plan($"order:1:west12")));
        page.OnRouteFirst(new Button { DataContext = moved[^1] }, new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await page.RouteTask;
        Assert.Same(moved[^1], Listed(page)[0]);
        Press(await page.CreateRouteMenuAsync(), "自動の順に戻す");
        await page.RouteTask;
        Assert.Equal(before, Listed(page).Where(e => e.RouteNumber is not null));

        // 地図の何もない所から：始める所と終わる所
        Press(page.MapMenu(new(12.34, 20))!, "ここから始める");
        Press(page.MapMenu(new(500, 20))!, "ここで終わる");
        await page.RouteTask;
        Assert.Equal(("12.3,20", "500,20"), (Plan("start:1:west12"), Plan("goal:1:west12")));
        Assert.NotEqual("", Listed(page)[0].LegText); // 始める所からの長さが付く
        Press(await page.CreateRouteMenuAsync(), "始める所を消す");
        await page.RouteTask;
        Assert.Equal("", Plan("start:1:west12"));
    });

    [Fact]
    public void WholeDay_JoinsTheHalls_WithMemosForEachDirection() => UiThread.Run(async () =>
    {
        var (page, store) = await OpenRouteAsync("west12");
        store.SetComikePlan("C108", "way:east7:west12", "連絡ブリッジの 2 階から");
        Directory.CreateDirectory(_temp.Combine("collect", "comike", "C108"));
        new ComikeFiles(_temp.Combine("collect", "comike"), "C108").SaveInfo(new ComikeEvent("C108", [new(2026, 8, 15)]));
        string Plan(string key) => store.GetComikePlan("C109").GetValueOrDefault(key, "");
        Turn(page, "WholeDay", true);
        await page.RouteTask;
        List<object> Rows() => [.. Find<ListBox>(page, "MapList").Items.Cast<object>()];
        List<string> Halls() => [.. Rows().OfType<ComikeHallRow>().Select(h => h.Key)];
        var day = store.GetComikeFavorites("C109").Where(f => f.Circle.Day == 1 && f.Circle.Hall != "company" && f.VisitedAt is null).ToList();
        Assert.Equal(["east123", "east7", "west12", "south12"], Halls());
        Assert.Equal(day.Count, Rows().OfType<ComikeEntry>().Count()); // その日の全部
        Assert.Equal("west12", Rows().OfType<ComikeHallRow>().Single(h => h.IsNow).Key);
        Assert.Equal(["東1・2・3 → 東7", "東7 → 西1・2", "西1・2 → 南1・2"], Rows().OfType<ComikeWayRow>().Select(w => w.Text));
        Assert.Contains("ホールの移動は 3 回", Find<TextBlock>(page, "MapListText").Text);

        // 間のメモは、向きごと。前の回のメモを薄く出す
        var way = Rows().OfType<ComikeWayRow>().Single(w => w.Key == "way:east7:west12");
        Assert.Equal(("前の回のメモ：連絡ブリッジの 2 階から", Visibility.Visible), (way.Before, way.BeforeVisibility));
        way.Memo = "混んでいたら外から";
        page.OnWayMemo(new TextBox { DataContext = way }, new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(("混んでいたら外から", "", Visibility.Collapsed), (Plan("way:east7:west12"), Plan("way:west12:east7"), way.BeforeVisibility));

        // 西を先に。◎だけ先に回ると、移動が増える
        page.OnHallUp(new Button { DataContext = Rows().OfType<ComikeHallRow>().Single(h => h.Key == "west12") }, new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await page.RouteTask;
        Assert.Equal(["east123", "west12", "east7", "south12"], Halls());
        Assert.Equal("east123 west12 east7 south12", Plan("halls:1"));
        Turn(page, "TwiceCheck", true);
        await page.RouteTask;
        var musts = Rows().TakeWhile(r => r is not ComikeHallRow { Name: var name } || !name.Contains("2 周目")).OfType<ComikeEntry>().ToList();
        Assert.Equal(day.Count(f => f.Priority == ComikePriority.Must), musts.Count);
        Assert.All(musts, e => Assert.Equal(ComikePriority.Must, e.Priority));
        Assert.Contains("1 周なら 3 回", Find<TextBlock>(page, "MapListText").Text);

        // ほかのホールのサークルを押すと、地図がそのホールに替わる。一覧は 1 日分のまま
        var other = Rows().OfType<ComikeEntry>().First(e => e.Circle.Hall == "east7");
        page.OnMapRowClick(new Border { DataContext = other }, new(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
        await page.RouteTask;
        Assert.Same(other, page.Selected);
        Assert.Equal("east7", Rows().OfType<ComikeHallRow>().First(h => h.IsNow).Key);
        Turn(page, "WholeDay", false);
        await page.RouteTask;
        Assert.Empty(Rows().OfType<ComikeHallRow>());
    });

    [Fact]
    public async Task Trial_ComparesWithTheMapAtHand()
    {
        var root = _temp.Combine("comike");
        var finder = new EventFinder(root, new Site(url => url.EndsWith("C109CtlgMap.html", StringComparison.Ordinal) ? """<a href="C109Map_w12_B4.pdf">西12</a><a href="C109Map_s12_B4.pdf">南12</a>"""u8.ToArray() : url.EndsWith("_w12_B4.pdf", StringComparison.Ordinal) ? Hall() : url.EndsWith(".pdf", StringComparison.Ordinal) ? "<html>"u8.ToArray() : null));
        var written = new List<string>();
        Assert.Equal(1, await ComikeMapTrial.RunAsync(["C109", "C110"], root, finder, FakeHallMap.Letters, written.Add));
        Assert.Contains("西1・2ホール：机 348（島 336・壁 12）・ブロック いうえおかきく・壁 あ", written[0]);
        Assert.Contains("南1・2ホール：PDF ではありません", written[1]);
        Assert.Contains("まだ公開されていません", written[2]);

        var draft = ComikeMapReader.Read(PdfDrawing.Read(Hall()), FakeHallMap.Letters);
        var map = draft.Map;
        var known = map with { Desks = [.. map.Desks.Skip(1).Select((d, i) => i == 0 ? d with { Reversed = !d.Reversed } : d)] };
        Assert.Contains("同じ番号 347・こちらだけ 1（く24）・手元だけ 0・a と b の向きが違う 1（く25）", ComikeMapTrial.Compare(draft, known));
        Assert.EndsWith("手元だけ 0・a と b の向きが違う 0・手元の図では机で、公式の図では黒い柱 1（く24）", ComikeMapTrial.Compare(draft with { Map = map with { Desks = [.. map.Desks.Skip(1)] }, Pillars = [("く", 24)] }, map));

        // 図を描いた向きだけが違えば（C109 の東7 と西1・2）、回してから比べる
        var turned = map with { Desks = [.. map.Desks.Select(d => d with { Rect = new(-d.Rect.Y - d.Rect.Height, d.Rect.X, d.Rect.Height, d.Rect.Width), Stacked = !d.Stacked, Reversed = d.Stacked ? !d.Reversed : d.Reversed })] };
        Assert.Contains("（90 度回して）：同じ番号 348・こちらだけ 0・手元だけ 0・a と b の向きが違う 0", ComikeMapTrial.Compare(draft, turned));
        Assert.Contains("（270 度回して）：同じ番号 348・こちらだけ 0・手元だけ 0・a と b の向きが違う 0", ComikeMapTrial.Compare(draft with { Map = turned }, map));
    }

    [Fact]
    public void Csv_IsReadByColor_AndTheMemosComeWithIt() => UiThread.Run(async () =>
    {
        var (page, store, status) = await OpenAsync();
        string Row(int color, string block, int number, string name, string memo) => $"Circle,1,{color},1,1,土,西,{block},{number},111,{name},,架空の人,,,,,{memo},0,0,0,0";
        var path = _temp.Combine("favorites.csv");
        await File.WriteAllTextAsync(path, string.Join("\r\n", "Header,ComicMarketCD-ROMCatalog,ComicMarket110,UTF-8,架空", Row(1, "い", 12, "架空サークル", "新刊を先に"), Row(2, "う", 3, "架空の海", ""), Row(2, "う", 4, "架空の山", "")));
        page.OpenBulk();
        await page.ReadCsvAsync(path);
        var lines = Find<ItemsControl>(page, "BulkLines").Items.Cast<ComikeBulkLine>().ToList();
        Assert.Equal(["色 1　1 件", "色 2　2 件"], lines.Select(l => l.Line));
        lines[1].Flip.Execute(null); // 色 2 は、あとで
        Find<Button>(page, "BulkSave").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await page.BulkTask;
        Assert.Equal([("西い12a", "新刊を先に")], store.GetComikeFavorites("C110").Select(f => (f.Circle.Place, f.Memo)));
        Assert.Equal(["色 2　2 件"], Find<ItemsControl>(page, "BulkLines").Items.Cast<ComikeBulkLine>().Select(l => l.Line)); // 残りを続けて入れられる

        await File.WriteAllTextAsync(path, "Header,ComicMarketCD-ROMCatalog,ComicMarket109,UTF-8,架空\r\n" + Row(1, "い", 12, "前の回", ""));
        await page.ReadCsvAsync(path);
        Assert.Contains("C109 のお気に入りです", status[^1]);
    });

    [Fact]
    public void EmptyEvent_TakesCirclesFromNotices_AndKeepsThemWithTheMap() => UiThread.Run(async () =>
    {
        var (page, store, status) = await OpenAsync();
        Assert.Equal("行きたいサークルを入れます", Find<TextBlock>(page, "EmptyTitle").Text);
        Assert.Equal(Visibility.Visible, Find<FrameworkElement>(page, "EmptyAdd").Visibility);
        Assert.Equal(Visibility.Collapsed, Find<FrameworkElement>(page, "EmptyMap").Visibility); // まだ公開されていない

        await page.AddToComikeAsync("C110", "C110 土曜日 西い-12a「架空サークル」で参加します！ @fic_kaku\n\n西け44b 架空の海");
        var lines = Find<ItemsControl>(page, "BulkLines").Items.Cast<ComikeBulkLine>().ToList();
        Assert.Equal(["西い12a", "西け44b"], lines.SelectMany(l => l.News).Select(n => n.Place));
        Assert.Equal(["", "日を選んでください"], lines.Select(l => l.Note));
        Assert.Equal("1 件を入れる", Find<Button>(page, "BulkSave").Content);
        var second = lines[1].News[0];
        second.Days[1].Pick.Execute(null);
        second.Name = "架空の海底";
        Assert.Equal("2 件を入れる", Find<Button>(page, "BulkSave").Content);
        Find<RadioButton>(page, "BulkMust").IsChecked = true;
        Find<Button>(page, "BulkSave").RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await page.BulkTask;
        Assert.Equal([(1, "west", "西い12a", "架空サークル", ComikePriority.Must), (2, "west", "西け44b", "架空の海底", ComikePriority.Must)],
            store.GetComikeFavorites("C110").OrderBy(f => f.Circle.Day).Select(f => (f.Circle.Day, f.Circle.Hall, f.Circle.Place, f.Circle.Name, f.Priority)));
        Assert.All(Find<ItemsControl>(page, "BulkLines").Items.Cast<ComikeBulkLine>().Take(1), l => Assert.Equal("もう入っています", l.Note));

        // 公式の地図を作ると、そのホールに移る。印はそのまま
        var map = ComikeMapReader.Read(PdfDrawing.Read(Hall()), FakeHallMap.Letters).Map;
        await page.UseMapsAsync([("west12", map)]);
        var files = new ComikeFiles(_temp.Combine("collect", "comike"), "C110");
        Assert.Equal(["west12", "west"], files.Info.ListedHalls.Select(h => h.Key)); // 「け」は、この地図にない
        Assert.Equal(["", "west12", "west", "company"], Find<ListBox>(page, "HallTabs").Items.Cast<ComikeTab>().Select(t => t.Key));
        Assert.Equal([ComikePriority.Must], page.Shown.Where(e => e.Circle.Hall == "west12").Select(e => e.Priority!.Value));
        Assert.Contains(status, s => s.Contains("西1・2の配置図を作りました"));
    });

    static List<ComikeJump> Jumps(ComikePage page, string name = "TweetJumps") => [.. Find<ItemsControl>(page, name).Items.Cast<ComikeJump>()];

    /// <summary>開いた投稿に場所が書いてあれば、1 回押すだけで入る。ホールが増えて画面を組み直しても、投稿の欄に戻る。</summary>
    [Fact]
    public void Post_WithAPlace_IsAddedInOnePress() => UiThread.Run(async () =>
    {
        var (page, store, status) = await OpenAsync();
        page.StartTweets("https://x.com/fic_kaku/status/2200000000000000000");
        page.TakeTweet(new("fic_kaku", "新刊の表紙です", []) { Shown = "架空の作者@土曜西い12a" });
        var jump = Assert.Single(Jumps(page));
        Assert.Equal("西い12a（1日目）で入れる", jump.Text);
        jump.Go();
        await page.WrittenTask;
        var saved = Assert.Single(store.GetComikeFavorites("C110"));
        Assert.Equal((1, "西い12a", "架空の作者", "fic_kaku", ComikePriority.Want), (saved.Circle.Day, saved.Circle.Place, saved.Circle.Name, saved.Circle.X, saved.Priority));
        Assert.Equal(Visibility.Visible, Find<Border>(page, "TweetPane").Visibility);
        Assert.Contains("架空の作者", Find<TextBlock>(page, "TweetCircle").Text); // 絵を入れる先にもなる
        Assert.Empty(Jumps(page));
        Assert.Contains("で入れました", status[^1]);
        page.TakeTweet(new("fic_kaku", "西い12a です", []) { Shown = "架空の作者@土曜西い12a" });
        Assert.Empty(Jumps(page)); // もう入っている

        // 日が書いていなければ、日ごとに出す。何人分も書いてある投稿では出さない
        page.StartTweets("https://x.com/fic_umi/status/2200000000000000001");
        Press(Find<Button>(page, "TweetSkip")); // 次の投稿へ
        page.TakeTweet(new("fic_umi", "西う03b でお待ちしています", []));
        Assert.Equal(["西う03b（1日目）で入れる", "西う03b（2日目）で入れる"], Jumps(page).Select(j => j.Text));
        page.TakeTweet(new("fic_umi", "土 西え01a 甲\n土 西え02a 乙\n日 西え03a 丙", []));
        Assert.Empty(Jumps(page));
    });

    /// <summary>自分で開いたページから入れたときは、ホールが増えて画面を組み直しても、そのページのまま。</summary>
    [Fact]
    public void Profile_StaysOpen_AfterItsCircleIsAdded() => UiThread.Run(async () =>
    {
        var (page, store, _) = await OpenAsync();
        const string profile = "https://x.com/fic_kaku";
        page.OpenPage(new("", "", profile));
        await page.AddWrittenAsync(new("", 2, "西け44b", "架空の海") { Accounts = new(X: "fic_kaku") });
        Assert.Equal((2, "西け44b"), Assert.Single(store.GetComikeFavorites("C110")) is var saved ? (saved.Circle.Day, saved.Circle.Place) : default);
        Assert.Equal((profile, Visibility.Visible), (page.Browser.Url, Find<FrameworkElement>(page, "SitePane").Visibility));
        Assert.Equal("架空の海", page.Selected?.Name);
        Assert.DoesNotContain(ComikePage.SitesOf("C110", page.Selected!.Circle), s => s.Label == "公式カタログ"); // 番号は、カタログのものではない
    });

    /// <summary>会場の地図の絵は、投稿とファイルから入れる。サークルには付かない。</summary>
    [Fact]
    public void Venue_TakesPicturesFromPostsAndFiles() => UiThread.Run(async () =>
    {
        var (page, store, status) = await OpenAsync();
        var files = new ComikeFiles(_temp.Combine("collect", "comike"), "C110");
        page.StartTweets("https://x.com/fic_guide/status/2200000000000000000");
        page.TakeTweet(new("fic_guide", "架空のホール間の地図です", [new(1, DemoComike.Picture(5, 400, 300, null), false), new(2, DemoComike.Picture(6, 400, 300, null), false)]));
        Find<ItemsControl>(page, "TweetShots").Items.Cast<TweetShot>().Last().IsNone = true;
        await page.SaveTweetVenueAsync();
        var first = Assert.Single(files.VenuePictures());
        Assert.Equal("https://x.com/fic_guide/status/2200000000000000000", first.Url);
        Assert.Equal("会場の地図（1）", Find<TextBlock>(page, "VenueText").Text);
        Assert.Contains("会場の地図に 1 枚入れました", Find<TextBlock>(page, "TweetNote").Text);
        Assert.Empty(store.GetComikeFavorites("C110"));

        var png = _temp.Combine("案内.png");
        using (var stream = File.Create(png))
        {
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(DemoComike.Picture(8, 500, 200, null)) } };
            encoder.Save(stream);
        }
        await page.AddVenueFilesAsync(files, [png, _temp.Combine("ない.png")]);
        Assert.Equal([1, 2], files.VenuePictures().Select(p => p.Number));
        Assert.Contains("1 件は、画像か PDF として読めませんでした", status[^1]);

        var window = new ComikeVenueWindow(files, _ => Task.CompletedTask, () => Task.CompletedTask, _ => Task.CompletedTask, _ => { }, atOnce: true);
        UiThread.Layout(window.Content, 900, 600);
        Assert.Equal((2, 1), (window.Shown.Count, window.Current!.Number));
        await page.RemoveVenueAsync(files, first);
        window.Refresh();
        Assert.Equal((1, 2), (window.Shown.Count, window.Current!.Number)); // 消したら、隣の絵
        Assert.Contains("に入れた画像", window.Shown.About);
        Assert.EndsWith("3.jpg", files.NextVenuePath(), StringComparison.Ordinal);
        await page.UndoVenueAsync();
        Assert.Equal([(1, first.Url), (2, null)], files.VenuePictures().Select(p => (p.Number, p.Url))); // 元の投稿も残っている
        await page.UndoVenueAsync(); // もう戻すものはない
    });

    /// <summary>会場の地図に PDF を入れると、ページごとに 1 枚の絵になる。</summary>
    [Fact]
    public void Venue_MakesOnePictureOfEachPdfPage() => UiThread.Run(async () =>
    {
        var (page, _, status) = await OpenAsync();
        var files = new ComikeFiles(_temp.Combine("collect", "comike"), "C110");
        var guide = _temp.Combine("案内.pdf");
        using (var stream = File.Create(guide))
        {
            var pdf = new DrawingPdf(stream);
            foreach (var (brush, size) in new[] { (System.Windows.Media.Brushes.Red, new Size(400, 200)), (System.Windows.Media.Brushes.Blue, new Size(200, 400)) })
                pdf.AddPage(new System.Windows.Media.GeometryDrawing(brush, null, new System.Windows.Media.RectangleGeometry(new(20, 20, size.Width - 40, size.Height - 40))), size);
            pdf.Finish("架空の会場の案内");
        }
        await page.AddVenueFilesAsync(files, [guide]);
        Assert.Contains("会場の地図に 2 枚入れました", status[^1]);
        Assert.Equal([1, 2], files.VenuePictures().Select(p => p.Number));
        var sheets = files.VenuePictures().Select(p => ComikeCuts.FromFile(p.Path)!).ToList();
        Assert.Equal([true, false], sheets.Select(s => s.PixelWidth > s.PixelHeight)); // 横長と縦長
        Assert.Equal(["赤", "青"], sheets.Select(s =>
        {
            var at = new byte[4];
            new System.Windows.Media.Imaging.FormatConvertedBitmap(s, System.Windows.Media.PixelFormats.Bgra32, null, 0).CopyPixels(new(s.PixelWidth / 2, s.PixelHeight / 2, 1, 1), at, 4, 0);
            return at is [< 60, _, > 200, _] ? "赤" : at is [> 200, _, < 60, _] ? "青" : string.Join(',', at);
        }));
    });

    [Fact]
    public void Export_WritesThePlanForPaper_AndTheLists() => UiThread.Run(async () =>
    {
        var (page, store, status) = await OpenAsync(demo: true);
        store.SetComikePlan("C109", "way:east123:east7", "架空の通路を通る");
        await page.ReloadAsync();
        var all = store.GetComikeFavorites("C109");
        var (pdf, list, catalog) = (_temp.Combine("回る順.pdf"), _temp.Combine("一覧.csv"), _temp.Combine("カタログ.csv"));

        await page.ExportAsync(ComikePage.ExportKind.Print, pdf);
        Assert.Contains("印刷用の PDF にしました", status[^1]);
        Assert.False(File.Exists(pdf + ".new"));
        Assert.Equal((595.28, 841.89), PdfDrawing.Read(await File.ReadAllBytesAsync(pdf)) is var read ? (read.Width, read.Height) : default); // A4
        Assert.NotEmpty(read.Shapes);

        await page.ExportAsync(ComikePage.ExportKind.List, list);
        var lines = (await File.ReadAllTextAsync(list)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(all.Count + 1, lines.Length); // 回ったものも入る
        Assert.StartsWith("1,1日目,東1・2・3ホール,東", lines[1], StringComparison.Ordinal);
        await page.ExportAsync(ComikePage.ExportKind.Catalog, catalog);
        // この形では、2 スペースの「44ab」は a とだけ書ける
        var back = ComikeCatalogCsv.Read(await File.ReadAllBytesAsync(catalog), Comike.Event("C109")).Favorites;
        Assert.Equal(all.Where(f => ComikePlace.Parse(f.Circle.Place) is not null).Select(f => (f.Circle.Day, f.Circle.Place.Replace("ab", "a"))).Order(), back.Select(f => (f.Circle.Day, f.Circle.Place)).Order());

        await page.ExportAsync(ComikePage.ExportKind.List, _temp.Combine("ないフォルダー", "一覧.csv"));
        Assert.Contains("書き出せませんでした", status[^1]);
    });

    /// <summary>コミケ以外の催し（地図は番号から描いたもの）は、表だけを場所の順に刷る。</summary>
    [Fact]
    public void Export_WorksForOtherEvents() => UiThread.Run(async () =>
    {
        var (page, store, status) = await OpenAsync(demo: true);
        DemoComike.WriteOther(store, _temp.Combine("collect"));
        await page.ShowEventAsync(DemoComike.OtherEvent);
        var menu = new ContextMenu();
        page.FillEventMenu(menu);
        Assert.Equal(["印刷用の PDF を作る…", "お気に入りを CSV に書き出す…"], menu.Items.OfType<MenuItem>().Select(i => (string)i.Header).Where(t => t.Contains("PDF") || t.Contains("CSV")));
        var (pdf, list) = (_temp.Combine("回る順.pdf"), _temp.Combine("一覧.csv"));
        await page.ExportAsync(ComikePage.ExportKind.Print, pdf);
        Assert.Contains("印刷用の PDF にしました", status[^1]);
        Assert.NotEmpty(PdfDrawing.Read(await File.ReadAllBytesAsync(pdf)).Shapes);
        await page.ExportAsync(ComikePage.ExportKind.List, list);
        var lines = (await File.ReadAllTextAsync(list)).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(store.GetComikeFavorites(DemoComike.OtherEvent).Count + 1, lines.Length);
        Assert.StartsWith(",,,A03b,", lines[1], StringComparison.Ordinal); // 1 日・1 会場なので、順・日・ホールは空
    });

    /// <summary>印刷のページ：ホールごとに地図と表。入りきらない行は、次の紙に続く。</summary>
    [Fact]
    public void Print_ContinuesOnTheNextSheet_WhenTheListIsLong() => UiThread.Run(() =>
    {
        var map = DemoComike.OfficialDraft().Map;
        var desks = map.Desks.Where(d => d.Block == "う").Take(40).ToList();
        ComikePrintRow Row(int i) => new(i + 1, new(i + 1, 1, "west12", $"西う{desks[i].Number:00}a", $"架空サークル {i + 1}", "架空の人", ""), (ComikePriority)(i % 3 + 1), i % 5 == 0 ? "新刊 2 冊 1,000 円\n既刊があれば" : "");
        var legs = ComikeRoute.Plan(map, 1, [.. Enumerable.Range(0, 40).Select(i => new ComikeStop(i + 1, desks[i].Rect, 2))], new());
        ComikePrintHall hall = new(1, "1日目　8/14（土）", "西1・2ホール", map, legs, new(300, 420), null, "東7 から：架空の通路を通る", [.. Enumerable.Range(0, 40).Select(Row)]);
        var pages = ComikePrint.Pages("C110", [hall, hall with { Map = null, Hall = "企業ブース", Rows = [Row(0) with { Number = null }] }], [], new(2027, 8, 13, 21, 0, 0));
        Assert.Equal(3, pages.Count); // 西が 2 枚、企業が 1 枚
        Assert.All(pages, p => Assert.True(p.Bounds.Left >= 0 && p.Bounds.Top >= 0 && p.Bounds.Right <= ComikePrint.Paper.Width && p.Bounds.Bottom <= ComikePrint.Paper.Height, p.Bounds.ToString()));
        return Task.CompletedTask;
    });
}
