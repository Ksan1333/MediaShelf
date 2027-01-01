using MediaShelf.Collecting;
using Xunit;

namespace MediaShelf.Collecting.Tests;

/// <summary>作者の新作を見る店（2026-12-23）。店・品・サークルの名前はすべて架空で、書かれ方だけ本物のページに合わせた。</summary>
public sealed class ShopsTests
{
    /// <summary>「店で探す」で開くページ（一般と成人向け。DLsite の空白は「+」。%20 だと断られる）。</summary>
    [Theory]
    [InlineData(Shops.Dlsite, "https://www.dlsite.com/home/fsr/=/language/jp/keyword/{0}/", "https://www.dlsite.com/maniax/fsr/=/language/jp/keyword/{0}/", "+")]
    [InlineData(Shops.Booth, "https://booth.pm/ja/search/{0}", "https://booth.pm/ja/search/{0}?adult=include", "%20")]
    [InlineData(Shops.Melonbooks, "https://www.melonbooks.co.jp/search/search.php?mode=search&search_disp=&category_id=0&text_type=title&name={0}", "https://www.melonbooks.co.jp/search/search.php?mode=search&search_disp=&category_id=0&text_type=title&name={0}", "%20")]
    [InlineData(Shops.Toranoana, "https://ecs.toranoana.jp/tora/ec/app/catalog/list/?searchWord={0}", "https://ecs.toranoana.jp/tora_r/ec/app/catalog/list/?searchWord={0}", "%20")]
    public void WorkSearch_OpensTheSearchOfTheTitle(string shop, string general, string adult, string space)
    {
        var words = Uri.EscapeDataString("架空の本") + space + "A%26B";
        Assert.Contains(shop, Shops.WorkShops);
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, general, words), Shops.WorkSearch(shop, "架空の本 A&B", adult: false));
        Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, adult, words), Shops.WorkSearch(shop, "架空の本 A&B", adult: true));
    }

    private const string BoothShop = """
        <li class="item-card contents" data-item="{&quot;id&quot;:900,&quot;is_adult&quot;:false,&quot;is_placeholder&quot;:false,&quot;name&quot;:&quot;架空の画集 &amp;amp; 栞&quot;,&quot;price&quot;:&quot;¥ 1,200&quot;,&quot;thumbnail_image_urls&quot;:[&quot;https://example.com/a.jpg&quot;]}"></li>
        <li class="item-card contents" data-item="{&quot;id&quot;:905,&quot;is_adult&quot;:true,&quot;name&quot;:&quot;架空の本&quot;}"></li>
        <li data-item="{&quot;id&quot;:906,&quot;is_placeholder&quot;:true,&quot;name&quot;:&quot;空き&quot;}"></li>
        <li data-item="{壊れている}"></li>
        """;
    private const string BoothSearch = """
        <li class="item-card l-card " data-product-brand="kakuu" data-product-id="77" data-product-name="架空の栞" data-product-price="800">
          <a data-original="https://example.com/b.jpg" href="https://booth.pm/ja/items/77"></a>
          <a class="x" href="https://kakuu.booth.pm/"><div class="flex"><img alt="架空の工房" src="x"></div></a></li>
        """;
    private const string Dlsite = """
        <li data-component="search-result-item"
          data-list_item_product_id="RJ01700002" class="x"><thumb :thumb-candidates="['//img.dlsite.jp/a_240x240.webp','//img.dlsite.jp/a_240x240.jpg']"></thumb>
          <a data-component="search-result-title-link"
             href="https://www.dlsite.com/home/work/=/product_id/RJ01700002.html" title="架空の音声">架空の音声</a>
          <dd class="maker_name"><a href="https://www.dlsite.com/home/circle/profile/=/maker_id/RG01000001.html">架空のサークル</a>
          <span class="author"><a href="https://www.dlsite.com/home/fsr/=/keyword_creater/%22x%22">架空の作家</a></span></dd>
          <span class="work_price_base">924</span></li>
        <li data-component="search-result-item" data-list_item_product_id="RJ01700001">
          <a data-component="search-result-title-link" href="https://www.dlsite.com/maniax/work/=/product_id/RJ01700001.html" title="架空の本">架空の本</a></li>
        """;
    private const string Melon = """
        <a href="/detail/detail.php?product_id=4000" title="架空の合同誌" data-np-beacon><img src="//x/now_printing.jpeg" data-src="//example.com/c.php?width=450&amp;image=1.jpg"></a>
        <a href="/detail/detail.php?product_id=4000" data-np-beacon><p class="item-ttl product_title">架空の合同誌</p></a>
        <a href="/circle/index.php?circle_id=12" title="架空のサークル">架空のサークル</a>
        <a href="/search/search.php?mode=search&text_type=author&name=x" title="架空の作家">架空の作家</a>
        <a href="/book/list.php?category_id=9" title="一般同人誌">一般同人誌</a><p class="item-price">&yen;1,309</p>
        <a href="/detail/detail.php?product_id=4001" title="架空の本"></a><a title="成年同人誌">成年同人誌</a>
        """;
    private const string Tora = """
        <li class="product-list-item catalog-item-card"><img data-src="https://example.com/d.jpg" class="lazyload">
          <h3 data-stt-ignore class="product-list-title"> <a href="/tora/ec/item/040030000002/"> 架空の写真集 </a> </h3>
          <a data-stt-ignore href="/tora/ec/cot/circle/2AbC/all/"> <span>架空のサークル</span> </a>
          <a data-stt-ignore name="product-list-actor" href="/x"> <span>架空の作家</span> </a>
          <h4 class="product-list-price"> <span data-stt-ignore class="fs_L">1,309</span> 円</h4></li>
        """;

    [Theory]
    [InlineData("https://kakuu.booth.pm/", Shops.Booth, "kakuu")]
    [InlineData("https://kakuu.booth.pm/items/77", Shops.Booth, "kakuu")]
    [InlineData("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG01000001.html", Shops.Dlsite, "RG01000001")]
    [InlineData("https://www.melonbooks.co.jp/circle/index.php?circle_id=12", Shops.Melonbooks, "12")]
    [InlineData("https://ecs.toranoana.jp/tora_r/ec/cot/circle/2AbC/all/", Shops.Toranoana, "2AbC")]
    public void Links_AreRecognised(string url, string shop, string circle) => Assert.Equal((shop, circle), Shops.Find(url));

    [Theory]
    [InlineData("https://booth.pm/ja/items/77")]      // 品のページでは、どの店か分からない
    [InlineData("https://accounts.booth.pm/")]
    [InlineData("https://www.melonbooks.co.jp/detail/detail.php?product_id=4000")]
    [InlineData("https://x.com/kakuu")]
    [InlineData("https://hitomi.la/artist/kakuu-all.html")]
    [InlineData("架空")]
    [InlineData(null)]
    public void OtherLinks_AreNotShops(string? url)
    {
        Assert.Null(Shops.Find(url));
        Assert.Empty(Shops.PagesOf(url, adult: true));
    }

    /// <summary>成人向けのページは、18 歳以上だと答えたときだけ読む。</summary>
    [Fact]
    public void AdultPages_AreOnlyReadWhenAllowed()
    {
        const string dlsite = "https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG01000001.html", tora = "https://ecs.toranoana.jp/tora_r/ec/cot/circle/2AbC/all/";
        Assert.Equal(["https://www.dlsite.com/home/circle/profile/=/maker_id/RG01000001.html"], Shops.PagesOf(dlsite, adult: false).Select(p => p.Url));
        Assert.Equal(["https://ecs.toranoana.jp/tora/ec/cot/circle/2AbC/all/"], Shops.PagesOf(tora, adult: false).Select(p => p.Url));
        Assert.Equal(2, Shops.PagesOf(dlsite, adult: true).Count);
        Assert.DoesNotContain(Shops.SearchPages("架空の作家", adult: false), p => p.Url.Contains("adult", StringComparison.Ordinal) || p.Url.Contains("nrdp", StringComparison.Ordinal) || p.Url.Contains("maniax", StringComparison.Ordinal) || p.Url.Contains("tora_r", StringComparison.Ordinal));
        Assert.All(Shops.SearchPages("架空の作家", adult: false).Concat(Shops.PagesOf("https://kakuu.booth.pm/", adult: false)), p => Assert.Null(p.Cookie));
        var booth = (Shops.PagesOf("https://kakuu.booth.pm/", adult: false)[0], Shops.PagesOf("https://kakuu.booth.pm/", adult: true)[0]);
        Assert.Equal((booth.Item1.Url, "adult=t"), (booth.Item2.Url, booth.Item2.Cookie));
        Assert.NotEqual(booth.Item1.Key, booth.Item2.Key); // 成人向けも見るようにしたら、もうあった品を新しいとみなさないよう覚え直す
        Assert.True(Shops.AsksAge(booth.Item1, "<li class=\"js-approve-adult\">"));
        Assert.False(Shops.AsksAge(booth.Item1, BoothShop));
        Assert.Equal(Shops.All.Order(), Shops.SearchPages("架空の作家", adult: true).Select(p => p.Shop).Distinct().Order());
        Assert.Empty(Shops.SearchPages(" ", adult: true));
    }

    [Fact]
    public void Items_AreReadFromEachShop()
    {
        Assert.Equal(
            [new ShopItem(Shops.Booth, "900", "架空の画集 & 栞", "https://booth.pm/ja/items/900", "https://example.com/a.jpg", "1,200 円"),
             new ShopItem(Shops.Booth, "905", "架空の本", "https://booth.pm/ja/items/905", Adult: true)], Shops.ItemsOn(new(Shops.Booth, ""), BoothShop.Replace("&amp;amp;", "&amp;", StringComparison.Ordinal)));
        Assert.Equal(
            [new ShopItem(Shops.Dlsite, "RJ01700002", "架空の音声", "https://www.dlsite.com/home/work/=/product_id/RJ01700002.html", "https://img.dlsite.jp/a_240x240.jpg", "924 円"),
             new ShopItem(Shops.Dlsite, "RJ01700001", "架空の本", "https://www.dlsite.com/maniax/work/=/product_id/RJ01700001.html", Adult: true)], Shops.ItemsOn(new(Shops.Dlsite, ""), Dlsite));
        Assert.Equal(
            [new ShopItem(Shops.Melonbooks, "4000", "架空の合同誌", "https://www.melonbooks.co.jp/detail/detail.php?product_id=4000", "https://example.com/c.php?width=450&image=1.jpg", "1,309 円"),
             new ShopItem(Shops.Melonbooks, "4001", "架空の本", "https://www.melonbooks.co.jp/detail/detail.php?product_id=4001", Adult: true)], Shops.ItemsOn(new(Shops.Melonbooks, ""), Melon));
        Assert.Equal([new ShopItem(Shops.Toranoana, "040030000002", "架空の写真集", "https://ecs.toranoana.jp/tora/ec/item/040030000002/", "https://example.com/d.jpg", "1,309 円")],
            Shops.ItemsOn(new(Shops.Toranoana, ""), Tora));
        Assert.Empty(Shops.ItemsOn(new(Shops.Dlsite, ""), "<html>ページが見つかりません</html>"));
    }

    /// <summary>作家の名前で探しても、その人のサークルが出る。名前が同じものを先に。</summary>
    [Fact]
    public void Circles_AreFoundByTheAuthorsName()
    {
        var found = Shops.CirclesOn(["架空の 作家"], [(new(Shops.Booth, ""), BoothSearch), (new(Shops.Dlsite, ""), Dlsite), (new(Shops.Melonbooks, ""), Melon), (new(Shops.Toranoana, ""), Tora)]);
        Assert.Equal([(Shops.Dlsite, "架空のサークル", true), (Shops.Melonbooks, "架空のサークル", true), (Shops.Toranoana, "架空のサークル", true), (Shops.Booth, "架空の工房", false)],
            found.Select(c => (c.Shop, c.Name, c.IsSameName)));
        Assert.All(found, c => Assert.NotEmpty(Shops.PagesOf(c.Url, adult: false)));
        Assert.Equal("架空の栞", found[3].Sample);
        Assert.True(Assert.Single(Shops.CirclesOn(["架空の工房"], [(new(Shops.Booth, ""), BoothSearch)])).IsSameName);
    }
}

/// <summary>店のページの覚え方（はじめは「もうあったもの」、次から増えた分が新しい）。</summary>
public sealed class ShopNewsStoreTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("shop-news").FullName;
    private static readonly DateTimeOffset Now = new(2027, 1, 10, 9, 0, 0, TimeSpan.Zero);
    private static readonly ShopPage Page = new(Shops.Booth, "https://kakuu.booth.pm/items");

    private string File => Path.Combine(_folder, "shop-news.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static ShopItem Item(string id, string shop = Shops.Booth) => new(shop, id, "架空の品 " + id, "https://example.com/" + id);

    [Fact]
    public void OnlyItemsAddedLater_AreNew_AndAreRemembered()
    {
        var store = new ShopNewsStore(File);
        Assert.True(store.IsDue(Page.Url, Now));
        Assert.Empty(store.Put(Page, "a", [Item("10"), Item("12")], Now)); // はじめて
        Assert.False(store.IsDue(Page.Url, Now.AddHours(23)));
        Assert.True(store.IsDue(Page.Url, Now.AddHours(24)));
        Assert.Equal(["13"], store.Put(Page, "a", [Item("13"), Item("12"), Item("9")], Now.AddDays(1)).Select(i => i.Item.Id)); // 9 は、戻ってきた古い品
        Assert.Empty(store.Put(Page, "a", [Item("13")], Now.AddDays(2)));

        var again = new ShopNewsStore(File);
        var item = Assert.Single(again.Items(Now.AddDays(2)));
        Assert.Equal(("13", false, "a"), (item.Item.Id, item.IsSeen, item.Account));
        again.SetFile(item.Item, "booth-13.jpg");
        again.MarkSeen([item]);
        Assert.Equal((true, "booth-13.jpg"), (new ShopNewsStore(File).Items(Now.AddDays(2))[0].IsSeen, new ShopNewsStore(File).Items(Now.AddDays(2))[0].File));
        Assert.Empty(again.Items(Now.AddDays(70))); // 60 日たったら出さない
    }

    /// <summary>一度何も読めなかったあと、いきなりたくさん並んだら、もうあった品とみなす。1 つ 2 つなら、はじめての品。</summary>
    [Fact]
    public void AnEmptyPage_DoesNotMakeEverythingNew()
    {
        Assert.Empty(ShopNewsStore.Fresh([], [Item("1"), Item("2"), Item("3"), Item("4")]));
        Assert.Single(ShopNewsStore.Fresh([], [Item("1")]));
        Assert.Empty(ShopNewsStore.Fresh(null, [Item("1")]));
    }

    [Fact]
    public void Numbers_AreComparedWithinTheSameKind()
    {
        Assert.Equal(["RJ01700000", "BJ300000"], ShopNewsStore.Fresh(["RJ333333"], [Item("RJ01700000"), Item("RJ222222"), Item("BJ300000")]).Select(i => i.Id));
        Assert.Equal(["040010000001"], ShopNewsStore.Fresh(["040030000005"], [Item("040010000001"), Item("040030000004")]).Select(i => i.Id));
    }

    /// <summary>記録のファイルをほかのソフト（ウイルス対策など）がつかんでいても、見つけた品をなくさない。</summary>
    [Fact]
    public void WhileTheFileIsHeld_NothingIsLost()
    {
        new ShopNewsStore(File).Put(Page, "a", [Item("10")], Now);
        ShopNewsStore store;
        using (new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            // 前の品を読めない: 「もうあった品」と決めつけず、次の回に読み直す
            store = new(File);
            Assert.Empty(store.Put(Page, "a", [Item("11"), Item("10")], Now.AddDays(1)));
            Assert.True(store.IsDue(Page.Url, Now.AddDays(1)));
        }
        using (new FileStream(File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            Assert.Equal(["11"], store.Put(Page, "a", [Item("11"), Item("10")], Now.AddDays(1)).Select(i => i.Item.Id)); // 書けなくても、手元には残る
        Assert.Empty(new ShopNewsStore(File).Items(Now.AddDays(1)));
        store.Put(Page, "a", [Item("11"), Item("10")], Now.AddDays(2));
        Assert.Equal("11", Assert.Single(new ShopNewsStore(File).Items(Now.AddDays(2))).Item.Id); // 次に書くときに、合わせて書く
    }

    [Fact]
    public void ABrokenFile_IsKeptAside_AndStartsOver()
    {
        System.IO.File.WriteAllText(File, "{ 壊れている");
        var store = new ShopNewsStore(File);
        Assert.Empty(store.Items(Now));
        store.Put(Page, "a", [Item("1")], Now);
        Assert.False(new ShopNewsStore(File).IsDue(Page.Url, Now));
        Assert.True(Directory.GetFiles(_folder).Length >= 2);
    }
}
