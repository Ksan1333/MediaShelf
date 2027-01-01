namespace MediaShelf.Collecting.Tests;

/// <summary>サイトの検索：条件から URL を作り、開いているページの URL から条件を読む（言葉はすべて架空の作品のもの）。</summary>
public sealed class SiteQueriesTests
{
    static readonly string[] All = [Sources.Dlsite, Sources.Booth, Sources.Pixiv, Sources.X, Sources.Misskey, Sources.YouTube, SiteQueries.Civitai, SiteQueries.HuggingFace];

    static SiteQuery Q(string words, params string[] genres) => new(words, genres);

    static (string, string, string, bool, string) Flat(SiteQuery? q) => q is null ? default : (q.Words, string.Join('|', q.Genres), string.Join('|', q.Without), q.Any, q.Kind);

    [Fact]
    public void Words_OpenEachSitesOwnSearch()
    {
        Assert.Equal(
            [
                "https://www.dlsite.com/home/fsr/=/language/jp/keyword/%E6%B5%B7%E3%81%AE+%E7%89%A9%E8%AA%9E/",
                "https://booth.pm/ja/search/%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E",
                "https://www.pixiv.net/tags/%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E/artworks",
                "https://x.com/search?q=%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E",
                "https://misskey.io/search?q=%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E",
                "https://www.youtube.com/results?search_query=%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E",
                "https://civitai.red/search/models?query=%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E",
                "https://huggingface.co/models?search=%E6%B5%B7%E3%81%AE%20%E7%89%A9%E8%AA%9E",
            ], All.Select(s => SiteQueries.Url(s, Q("  海の　物語 "))));
    }

    [Theory]
    [InlineData("海の 物語")]
    [InlineData("A&B #1 100% C/D?")]
    [InlineData("1+1=2")]
    public void Words_AndGenres_ComeBackFromTheAddress(string words)
    {
        foreach (var site in All)
        {
            var shape = SiteQueries.ShapeOf(site)!;
            foreach (var any in shape.PicksAny ? [false, true] : new[] { false })
            {
                string[] genres = !shape.HasGenres ? [] : site == Sources.Dlsite ? ["056", "442"] : ["架空の猫", "架空の雨"];
                var made = SiteQueries.Url(site, new(words, genres) { Any = any && genres.Length > 1, Without = shape.Excludes ? ["架空の犬"] : [], Kind = shape.KindLabel.Length > 0 ? "架空の種類" : "" })!;
                var read = SiteQueries.Read(site, made)!;
                Assert.Equal(made, SiteQueries.Url(site, read)); // もう一度作っても同じページ
                // pixiv は言葉とタグを見分けられないので、どちらも言葉として読む（どれか・除くは分かる）
                Assert.Equal(site == Sources.Pixiv && !any ? words + " 架空の猫 架空の雨" : words, read.Words);
                Assert.Equal(site == Sources.Pixiv && !any ? [] : genres, read.Genres);
                Assert.Equal((any && genres.Length > 1, shape.Excludes ? "架空の犬" : "", shape.KindLabel.Length > 0 ? "架空の種類" : ""), (read.Any, string.Join('|', read.Without), read.Kind));
            }
        }
    }

    [Fact]
    public void Nothing_OpensNothing()
    {
        Assert.All(All, s => Assert.Null(SiteQueries.Url(s, Q("  "))));
        Assert.All(All, s => Assert.Null(SiteQueries.Read(s, null)));
        // この検索の欄を出さないサイト
        Assert.Null(SiteQueries.ShapeOf(Sources.Web));
        Assert.Null(SiteQueries.Url(Sources.Web, Q("海")));
        Assert.Null(SiteQueries.Read(Sources.Web, "https://example.com/search?q=海"));
    }

    [Fact]
    public void Dlsite_NeverWritesASpaceAsPercent20_AndPutsEveryGenre()
    {
        var url = SiteQueries.Url(Sources.Dlsite, Q("海の 物語", "056", "442", "497"));
        Assert.Equal("https://www.dlsite.com/home/fsr/=/language/jp/keyword/%E6%B5%B7%E3%81%AE+%E7%89%A9%E8%AA%9E/genre_and_or/and/genre%5B0%5D/056/genre%5B1%5D/442/genre%5B2%5D/497/", url);
        Assert.DoesNotContain("%20", url);
        Assert.Contains("/genre_and_or/or/", SiteQueries.Url(Sources.Dlsite, Q("", "056", "442") with { Any = true }));
    }

    [Theory]
    [InlineData(null, false, "home")]
    [InlineData(null, true, "maniax")]
    [InlineData("https://play.dlsite.com/", true, "maniax")] // 買った作品の画面から
    [InlineData("https://www.dlsite.com/girls/", false, "girls")] // 自分で開いている売り場で探す
    [InlineData("https://www.dlsite.com/maniax/work/=/product_id/RJ01234567.html", false, "maniax")]
    [InlineData("https://www.dlsite.com/guide/welcome", false, "home")]
    [InlineData("https://example.com/maniax/", false, "home")]
    public void Dlsite_LooksInTheFloorThatIsOpen(string? current, bool adult, string floor)
    {
        Assert.StartsWith($"https://www.dlsite.com/{floor}/fsr/=/", SiteQueries.Url(Sources.Dlsite, Q("海"), current, adult));
        Assert.Equal(floor, SiteQueries.FloorOf(Sources.Dlsite, current, adult));
        Assert.Equal(floor is "maniax" or "girls", SiteQueries.IsAdultFloor(floor));
        Assert.Equal("", SiteQueries.FloorOf(Sources.Booth, current, adult));
    }

    [Fact]
    public void Dlsite_KeepsTheOrderTheOwnerChose_ButNotThePageOrOldGenres()
    {
        // サイトの「次へ」のリンクの形（ジャンルの名前なども付いている）
        const string now = "https://www.dlsite.com/home/fsr/=/language/jp/keyword/%E9%9B%A8+%E9%9F%B3/age_category%5B0%5D/general/order%5B0%5D/release_d/genre_and_or/or/genre%5B0%5D/056/genre%5B1%5D/442/genre_name%5B0%5D/%E7%99%92%E3%81%97/genre_name%5B1%5D/%E8%80%B3%E3%81%8B%E3%81%8D/per_page/30/page/2/show_type/3";
        Assert.Equal(("雨 音", "056|442", "", true, ""), Flat(SiteQueries.Read(Sources.Dlsite, now)));
        Assert.Equal("https://www.dlsite.com/home/fsr/=/language/jp/keyword/%E6%B5%B7/genre_and_or/and/genre%5B0%5D/497/age_category%5B0%5D/general/order%5B0%5D/release_d/per_page/30/show_type/3/",
            SiteQueries.Url(Sources.Dlsite, Q("海", "497"), now));
        // 作品のページのジャンルを押したときの一覧
        Assert.Equal(("", "056", "", false, ""), Flat(SiteQueries.Read(Sources.Dlsite, "https://www.dlsite.com/home/works/genre/=/genre/056/from/work.genre")));
        Assert.Null(SiteQueries.Read(Sources.Dlsite, "https://www.dlsite.com/home/work/=/product_id/RJ01234567.html"));
        Assert.Null(SiteQueries.Read(Sources.Dlsite, "https://play.dlsite.com/library"));
    }

    [Fact]
    public void Booth_PutsTagsAndOneKind()
    {
        Assert.Equal("https://booth.pm/ja/search/%E7%8C%AB?tags%5B%5D=%E3%82%A4%E3%83%A9%E3%82%B9%E3%83%88&tags%5B%5D=%E6%9E%B6%E7%A9%BA", SiteQueries.Url(Sources.Booth, Q("猫", "イラスト", "架空")));
        Assert.Equal("https://booth.pm/ja/items?tags%5B%5D=%E6%9E%B6%E7%A9%BA", SiteQueries.Url(Sources.Booth, Q("", "架空")));
        Assert.Equal("https://booth.pm/ja/browse/%E3%83%9C%E3%82%A4%E3%82%B9?q=%E7%8C%AB&tags%5B%5D=%E6%9E%B6%E7%A9%BA", SiteQueries.Url(Sources.Booth, Q("猫", "架空") with { Kind = "ボイス" }));
        // 並び順は残し、ページの番号は外す
        const string now = "https://booth.pm/ja/search/%E7%8C%AB?page=3&sort=new&tags%5B%5D=%E3%82%A4%E3%83%A9%E3%82%B9%E3%83%88";
        Assert.Equal("https://booth.pm/ja/browse/%E3%83%9C%E3%82%A4%E3%82%B9?q=%E7%8A%AC&sort=new", SiteQueries.Url(Sources.Booth, Q("犬") with { Kind = "ボイス" }, now));
        Assert.Equal(("猫", "イラスト", "", false, ""), Flat(SiteQueries.Read(Sources.Booth, now)));
        // 買った商品の一覧と商品のページは、検索ではない
        Assert.Null(SiteQueries.Read(Sources.Booth, "https://accounts.booth.pm/library"));
        Assert.Null(SiteQueries.Read(Sources.Booth, "https://booth.pm/ja/items/1234567"));
        Assert.StartsWith("https://booth.pm/ja/search/", SiteQueries.Url(Sources.Booth, Q("猫"), "https://accounts.booth.pm/library?page=2"));
    }

    [Fact]
    public void Pixiv_WritesAllAnyAndExcluded()
    {
        string Words(SiteQuery q, string? now = null) => Uri.UnescapeDataString(new Uri(SiteQueries.Url(Sources.Pixiv, q, now)!).AbsolutePath);
        Assert.Equal("/tags/猫 雨 傘/artworks", Words(Q("猫", "雨", "傘")));
        Assert.Equal("/tags/猫 (雨 OR 傘) -漫画/artworks", Words(Q("猫", "雨", "傘") with { Any = true, Without = ["漫画"] }));
        Assert.Equal("/tags/猫 雨/artworks", Words(Q("猫", "雨") with { Any = true })); // 1 つだけなら、どれかもすべても同じ
        // 小説の検索を開いていれば、小説のまま。並び順も残す
        Assert.Equal("https://www.pixiv.net/tags/%E7%8A%AC/novels?order=date&s_mode=s_tag", SiteQueries.Url(Sources.Pixiv, Q("犬"), "https://www.pixiv.net/tags/%E7%8C%AB/novels?order=date&p=4&s_mode=s_tag"));
        Assert.Equal(("猫", "アリス(架空)|雨", "漫画", true, ""), Flat(SiteQueries.Read(Sources.Pixiv, "https://www.pixiv.net/tags/" + Uri.EscapeDataString("猫 (アリス(架空) OR 雨) -漫画") + "/artworks")));
        Assert.Equal(("アリス(架空)", "", "", false, ""), Flat(SiteQueries.Read(Sources.Pixiv, "https://www.pixiv.net/tags/" + Uri.EscapeDataString("アリス(架空)"))));
        Assert.Null(SiteQueries.Read(Sources.Pixiv, "https://www.pixiv.net/artworks/123456"));
    }

    [Fact]
    public void OtherSites_KeepWhatWasChosenThere()
    {
        Assert.Equal("https://x.com/search?q=%E6%B5%B7&f=live", SiteQueries.Url(Sources.X, Q("海"), "https://x.com/search?q=%E9%9B%A8&src=typed_query&f=live"));
        Assert.Equal("https://x.com/search?q=%E6%B5%B7", SiteQueries.Url(Sources.X, Q("海"), "https://x.com/home?f=live"));
        Assert.Equal("https://sample.misskey.example/search?q=%E6%B5%B7", SiteQueries.Url(Sources.Misskey, Q("海"), "https://sample.misskey.example/@fic_user"));
        Assert.Equal("https://misskey.io/search?q=%E6%B5%B7", SiteQueries.Url(Sources.Misskey, Q("海"), "https://example.com/"));
        Assert.Equal("https://civitai.com/search/models?query=%E6%B5%B7&category=style&category=clothing&sortBy=models_v9", SiteQueries.Url(SiteQueries.Civitai, Q("海", "style", "clothing"), "https://civitai.com/search/models?category=animal&sortBy=models_v9&query=cat"));
        Assert.Equal("https://huggingface.co/models?search=%E6%B5%B7&other=lora%2Canime&pipeline_tag=text-to-image&sort=trending", SiteQueries.Url(SiteQueries.HuggingFace, Q("海", "lora", "anime") with { Kind = "text-to-image" }, "https://huggingface.co/models?pipeline_tag=text-to-video&sort=trending&p=2"));
        Assert.Equal(("", "", "", false, "text-to-image"), Flat(SiteQueries.Read(SiteQueries.HuggingFace, "https://huggingface.co/models?pipeline_tag=text-to-image&sort=trending")));
        Assert.Null(SiteQueries.Read(Sources.X, "https://x.com/fic_user"));
        Assert.Null(SiteQueries.Read(Sources.YouTube, "https://www.youtube.com/watch?v=abcdefghijk"));
    }
}
