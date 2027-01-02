using System.IO;
using System.Net;
using System.Net.Http;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>作者の新作（2026-12-23）。店の返事は手で書いたもので、作者・サークル・品の名前はすべて架空。</summary>
public sealed class ShopNewsTests : IDisposable
{
    private const string Booth = "https://kakuu.booth.pm/", Tora = "https://ecs.toranoana.jp/tora/ec/cot/circle/2AbC/all/";

    private readonly TempDirectory _temp = new();
    private DateTimeOffset _now = DateTimeOffset.Now;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class FakeShops(Func<HttpRequestMessage, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public List<string> Cookies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            lock (Asked)
            {
                Asked.Add(url);
                if (request.Headers.TryGetValues("Cookie", out var cookies))
                    Cookies.AddRange(cookies);
            }
            if (url.EndsWith(".jpg", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/jpeg") } } });
            var (status, body) = answer(request);
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    private static string Item(int id, bool adult = false) =>
        $$"""<li data-item="{&quot;id&quot;:{{id}},&quot;name&quot;:&quot;架空の品 {{id}}&quot;,&quot;price&quot;:&quot;¥ 500&quot;,&quot;is_adult&quot;:{{(adult ? "true" : "false")}},&quot;thumbnail_image_urls&quot;:[&quot;https://example.com/{{id}}.jpg&quot;]}"></li>""";

    private ShopNewsWatcher Watcher(HttpMessageHandler web) => new(_temp.Combine("data"), web, () => _now, TimeSpan.Zero);

    [Fact]
    public async Task ANewItem_IsFoundOnceADay_WithItsPicture()
    {
        var page = Item(10) + Item(11);
        var web = new FakeShops(_ => (HttpStatusCode.OK, page));
        var watcher = Watcher(web);
        Assert.Equal(0, await watcher.CheckAsync([Booth], adult: false, null, CancellationToken.None)); // はじめて: もうあった品
        page = Item(12) + page;
        Assert.Equal(0, await watcher.CheckAsync([Booth], adult: false, null, CancellationToken.None)); // 同じ日は読まない
        Assert.Single(web.Asked);

        _now = _now.AddDays(1);
        var told = 0;
        Assert.Equal(1, await watcher.CheckAsync([Booth], adult: false, () => told++, CancellationToken.None));
        Assert.Equal(1, told);
        var item = Assert.Single(watcher.Items());
        Assert.Equal(("12", "500 円", Booth), (item.Item.Id, item.Item.Price, item.Account));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(watcher.PictureOf(item)!));
        Assert.Empty(web.Cookies);

        _now = _now.AddDays(70); // 60 日たつと、品も絵も消える
        await watcher.CheckAsync([Booth], adult: false, null, CancellationToken.None);
        Assert.Empty(watcher.Items());
        Assert.False(File.Exists(watcher.PictureOf(item) ?? _temp.Combine("data", "collect", ShopNewsWatcher.PictureFolder, item.File!)));
    }

    /// <summary>断られた店は 1 日、混んでいる店は 1 時間休む。ほかの店は続ける。</summary>
    [Fact]
    public async Task ARefusingShop_Rests_WhileTheOthersGoOn()
    {
        var refused = HttpStatusCode.Forbidden;
        var web = new FakeShops(r => r.RequestUri!.Host.EndsWith("booth.pm", StringComparison.Ordinal) ? (refused, "") : (HttpStatusCode.OK, ""));
        var watcher = Watcher(web);
        string[] accounts = [Booth, "https://betsu.booth.pm/", Tora];
        await watcher.CheckAsync(accounts, adult: false, null, CancellationToken.None);
        Assert.Equal([Tora, Booth + "items"], web.Asked.Order(StringComparer.Ordinal));
        _now = _now.AddHours(23);
        await watcher.CheckAsync(accounts, adult: false, null, CancellationToken.None);
        Assert.Equal(2, web.Asked.Count);

        (_now, refused) = (_now.AddHours(1), HttpStatusCode.TooManyRequests);
        await watcher.CheckAsync(accounts, adult: false, null, CancellationToken.None);
        Assert.Equal(4, web.Asked.Count); // booth 1 つと、1 日たったとらのあな
        _now = _now.AddMinutes(30);
        await watcher.CheckAsync(accounts, adult: false, null, CancellationToken.None);
        Assert.Equal(4, web.Asked.Count);
        (_now, refused) = (_now.AddMinutes(31), HttpStatusCode.OK);
        await watcher.CheckAsync(accounts, adult: false, null, CancellationToken.None);
        Assert.Equal(6, web.Asked.Count);
    }

    /// <summary>成人向けのページの印は、設定をオンにしたときだけ送る。年齢の確認が出たら、見つからないではなく読めなかったとする。</summary>
    [Fact]
    public async Task Search_SeparatesNotFoundFromNotReadable()
    {
        var web = new FakeShops(r => r.RequestUri!.Host switch
        {
            "booth.pm" => (HttpStatusCode.OK, "<li class=\"js-approve-adult\">"),
            "ecs.toranoana.jp" => (HttpStatusCode.NotFound, ""),
            _ => (HttpStatusCode.OK, "<html></html>"),
        });
        var found = new System.Collections.Concurrent.ConcurrentBag<ShopSearch>(); // 画面では画面のスレッドに戻るが、テストでは店ごとに別のスレッドから来る
        await Watcher(web).SearchAsync(["架空の作家"], adult: false, found.Add, CancellationToken.None);
        Assert.Equal([(Shops.Booth, true), (Shops.Dlsite, false), (Shops.Melonbooks, false), (Shops.Toranoana, true)], found.Select(f => (f.Shop, f.Failed)).OrderBy(f => f.Shop, StringComparer.Ordinal));
        Assert.Empty(web.Cookies);
        await Watcher(web).SearchAsync(["架空の作家"], adult: true, found.Add, CancellationToken.None);
        Assert.Contains("adult=t", web.Cookies);
    }

    private ShellViewModel Shell()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "view.json")), dataDirectory: _temp.Combine("data"));
        shell.SetFeature(MediaShelf.Core.Features.Feature.Collect, true);
        shell.IsDownloading = () => false; // 数はアプリ全体で 1 つなので、並んで動くほかのテストのダウンロードを見ない
        return shell;
    }

    private Store Collect()
    {
        Directory.CreateDirectory(_temp.Combine("data"));
        var store = new Store(_temp.Combine("data", CollectImport.FileName));
        store.SetSetting(CollectImport.OwnerKey, "1");
        return store;
    }

    private static CreatorDraft Author(string name, params string[] urls) => new(name, null, false, [], [.. urls.Select(u => CreatorAccounts.Parse(u)!)], false);

    /// <summary>登録した作者の名前で出し、成人向けの品と、登録を外した店の品は出さない。</summary>
    [Fact]
    public async Task Shell_ShowsItemsOfRegisteredAuthorsOnly()
    {
        var store = Collect();
        var id = store.SaveCreator(null, Author("架空の作家", Booth, "https://x.com/kakuu"));
        var page = Item(10);
        var web = new FakeShops(_ => (HttpStatusCode.OK, page));
        var shell = Shell();
        await Watcher(web).CheckAsync([Booth], adult: false, null, CancellationToken.None);
        (page, _now) = (Item(11) + Item(12, adult: true) + page, _now.AddDays(1));

        shell.StartShopNewsWatch(TimeSpan.Zero, Watcher(web));
        await WaitFor(() => shell.ShopNews.Count > 0);
        var card = Assert.Single(shell.ShopNews);
        Assert.Equal(("架空の品 11", "架空の作家・BOOTH・500 円", true), (card.Title, card.Note, card.IsNew));
        Assert.All(web.Asked, url => Assert.DoesNotContain("x.com", url, StringComparison.Ordinal));

        shell.SeenShopNews(shell.ShopNews);
        Assert.False(shell.ShopNews[0].IsNew);
        await WaitFor(() => Watcher(web).Items().Any(i => i.IsSeen));

        store.SaveCreator(id, Author("架空の作家", "https://x.com/kakuu"));
        shell.ShowR18 = !shell.ShowR18; // 読み直すきっかけ
        await WaitFor(() => shell.ShopNews.Count == 0);
        shell.CheckShopNews = false;
    }

    /// <summary>「調べる」を切ったまま起動して、あとから入れても、起動し直さずに始まる。</summary>
    [Fact]
    public void TurningItOnLater_StartsWithoutRestarting() => UiThread.Run(async () =>
    {
        Collect().SaveCreator(null, Author("架空の作家", Booth));
        var page = Item(10);
        var web = new FakeShops(_ => (HttpStatusCode.OK, page));
        await Watcher(web).CheckAsync([Booth], adult: false, null, CancellationToken.None);
        (page, _now) = (Item(11) + page, _now.AddDays(1));
        await Watcher(web).CheckAsync([Booth], adult: false, null, CancellationToken.None);
        var shell = Shell();
        shell.CheckShopNews = false;
        shell.StartShopNewsWatch(TimeSpan.FromHours(1), Watcher(web)); // 切ってあるので、始まらない
        Assert.Empty(shell.ShopNews);
        shell.CheckShopNews = true;
        await WaitFor(() => shell.ShopNews.Count == 1);
        shell.SetFeature(MediaShelf.Core.Features.Feature.Collect, false); // 2027-01-02: 「集める」を切ったら、調べるのもカードもやめる
        Assert.Empty(shell.ShopNews);
        shell.SetFeature(MediaShelf.Core.Features.Feature.Collect, true);
        await WaitFor(() => shell.ShopNews.Count == 1);
        shell.CheckShopNews = false;
    });

    private static async Task WaitFor(Func<bool> done)
    {
        for (var i = 0; i < 1200 && !done(); i++) // ふだんはすぐ終わる（PC が混んでいるときだけ長く待つ）
            await Task.Delay(25);
        Assert.True(done());
    }

    [Fact]
    public void HomeCard_StandsOutUntilTheListIsOpened()
    {
        ShopNewsCard Card(string id, bool seen) => new(new(new(Shops.Booth, id, "架空の品 " + id, "https://example.com/"), Booth, _now, seen), "架空の作家");
        IReadOnlyList<HomeCard> Cards(params ShopNewsCard[] news) => HomeViewModel.Describe(HomeNumbers.Unknown, null, DateTime.UtcNow, shopNews: news);
        Assert.Equal(4, Cards().Count);
        Assert.Equal((ShellViewModel.ShopNewsLabel, "新作 2 件", "架空の作家「架空の品 1」", true), Of(Cards(Card("1", false), Card("2", true), Card("3", false))[4]));
        Assert.Equal((ShellViewModel.ShopNewsLabel, "作者の新作", "最近の 1 件を見る", false), Of(Cards(Card("2", true))[4]));
        static (string, string, string, bool) Of(HomeCard c) => (c.Page, c.Title, c.Detail, c.NeedsAttention);
    }

    /// <summary>おすすめの段の絵: 押すと店のページを開き、右クリックのメニューの文字も出る。</summary>
    [Fact]
    public void RecommendTile_ForAShopItem()
    {
        var tile = new RecommendTile(null, "架空の品", "新しい", News: new(new(new(Shops.Booth, "1", "架空の品", "https://example.com/", Price: "500 円"), Booth, _now), "架空の作家"));
        Assert.Equal((false, false, "ページを開く"), (tile.IsWork, tile.HasPicture, tile.OpenLabel));
        Assert.Contains("架空の作家・BOOTH・500 円", tile.ToolTip, StringComparison.Ordinal);
        Assert.Equal("開く", new RecommendTile(null, "架空の作品", "").OpenLabel);
    }

    [Fact]
    public void Settings_AreRemembered_AndAdultIsOffAtFirst()
    {
        var shell = Shell();
        Assert.Equal((true, true, false), (shell.CheckShopNews, shell.FindAuthorShops, shell.ShopNewsAdult));
        (shell.CheckShopNews, shell.FindAuthorShops, shell.ShopNewsAdult) = (false, false, true);
        var again = Shell();
        Assert.Equal((false, false, true), (again.CheckShopNews, again.FindAuthorShops, again.ShopNewsAdult));
    }

    /// <summary>作者を登録すると、店を自動で探して登録し、知らせる（2026-12-23 ユーザー「アーティスト登録時にも自動で探すんよね？」）。設定で止められる。</summary>
    [Fact]
    public async Task ANewAuthor_GetsTheirShopAutomatically()
    {
        var store = Collect();
        var web = new FakeShops(r => (HttpStatusCode.OK, r.RequestUri!.AbsoluteUri.Contains("search.php", StringComparison.Ordinal)
            ? "<a href=\"/detail/detail.php?product_id=1\" title=\"架空の本\"></a><a href=\"/circle/index.php?circle_id=12\">架空の工房</a>" : "<html></html>"));
        var shell = Shell();
        shell.FindAuthorShops = false;
        shell.StartShopNewsWatch(TimeSpan.Zero, Watcher(web));
        store.SaveCreator(null, Author("架空の作家") with { Circles = ["架空の工房"] });
        await shell.ShopNewsRound;
        Assert.Empty(web.Asked);

        shell.CheckShopNews = false;
        (shell.FindAuthorShops, shell.CheckShopNews) = (true, true);
        await WaitFor(() => store.GetCreators().Single().Accounts.Any(a => Shops.Find(a.Url) == (Shops.Melonbooks, "12")));
        await WaitFor(() => shell.StatusText == "「架空の作家」の店を見つけて登録しました（メロンブックス）");
        shell.CheckShopNews = false;
    }

    /// <summary>「店を探す」: はじめから選んではおかず、登録済みのものは選べない。</summary>
    [Fact]
    public async Task Finder_OnlyRegistersWhatWasPicked()
    {
        ShopCircle Circle(string name, bool same) => new(Shops.Booth, name, $"https://{name}.booth.pm/", "架空の品", 3, same);
        var asked = new List<(string, bool)>();
        var finder = new ShopFindViewModel("架空の作家", ["架空の作家", "架空の工房"], adult: false, (names, adult, found, _) =>
        {
            asked.Add((string.Join("、", names), adult));
            found(new(Shops.Booth, [Circle("a", true), Circle("b", false), .. Enumerable.Range(0, 9).Select(i => Circle("c" + i, false))], false));
            found(new(Shops.Dlsite, [], true));
            found(new(Shops.Melonbooks, [], false));
            return Task.CompletedTask;
        }, circle => circle.Name == "b" ? "登録済み" : null, _ => { }, adult => asked.Add(("設定", adult)));
        finder.SearchCommand.Execute(null);
        await finder.Searching;
        var booth = finder.Groups.Single(g => g.Shop == Shops.Booth);
        Assert.Equal(ShopFindViewModel.Limit, booth.Choices.Count);
        Assert.False(finder.HasPicked);
        booth.Choices[1].IsPicked = true; // 登録済み
        Assert.False(finder.HasPicked);
        booth.Choices[0].IsPicked = true;
        Assert.Equal(["a"], finder.Picked.Select(p => p.Name));
        Assert.Equal("1 つの店を登録", finder.RegisterText);
        Assert.Contains("読めませんでした", finder.Groups.Single(g => g.Shop == Shops.Dlsite).Status, StringComparison.Ordinal);
        Assert.Equal("見つかりませんでした", finder.Groups.Single(g => g.Shop == Shops.Melonbooks).Status);

        finder.Adult = true; // 設定に入れて、探し直す
        Assert.Equal([("架空の作家、架空の工房", false), ("設定", true), ("架空の作家、架空の工房", true)], asked);
        finder.Name = " ";
        finder.SearchCommand.Execute(null);
        Assert.Equal(3, asked.Count);
    }

    /// <summary>自分で選んだ店は、前に外したものでも足せる。リンクから見つけただけのものは足さない。</summary>
    [Fact]
    public void ChosenShops_CanComeBack()
    {
        var store = Collect();
        var id = store.SaveCreator(null, Author("架空の作家", Booth));
        store.SaveCreator(id, Author("架空の作家"));
        AccountRef[] booth = [CreatorAccounts.Parse(Booth)!];
        Assert.Empty(store.AddFoundCreatorAccounts(id, booth));
        Assert.Single(store.AddFoundCreatorAccounts(id, booth, chosen: true));
        Assert.Equal(Booth, Assert.Single(store.GetCreators().Single().Accounts).Url);
    }
}
