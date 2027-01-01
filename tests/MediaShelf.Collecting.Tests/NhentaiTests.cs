using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>nhentai の URL・API の答えの読み方（作品・作者・番号はどれも架空）。</summary>
public class NhentaiTests
{
    [Theory]
    [InlineData("https://nhentai.net/g/100001/", "100001")]
    [InlineData("https://www.nhentai.net/g/100001", "100001")]
    [InlineData("https://nhentai.net/g/100001/12/", "100001")] // ページを見ている所
    [InlineData("https://nhentai.net/g/100001/download", null)]
    [InlineData("https://nhentai.net/artist/sample-artist/", null)]
    [InlineData("https://nhentai.example/g/100001/", null)]
    public void WorkUrls_AreRead(string url, string? id)
    {
        Assert.Equal(id is not null, Sources.TryParseUrl(url, out var source, out var parsed));
        if (id is null) return;
        Assert.Equal((Sources.Nhentai, id), (source, parsed));
        Assert.Equal($"https://nhentai.net/g/{id}/", Sources.CanonicalUrl(source, parsed));
        Assert.True(Sources.IsValidId(source, parsed));
    }

    [Theory]
    [InlineData("https://nhentai.net/artist/sample-artist/", "artist/sample-artist")]
    [InlineData("https://nhentai.net/group/Sample-Circle", "group/sample-circle")]
    [InlineData("https://nhentai.net/artist/sample-artist/popular-week", "artist/sample-artist")]
    public void Authors_AreAccounts(string url, string id)
    {
        var account = CreatorAccounts.Parse(url)!;
        Assert.Equal((Sources.Nhentai, id, $"https://nhentai.net/{id}/"), (account.Source, account.AccountId, account.Url));
        Assert.Equal(account, CreatorAccounts.FromId(Sources.Nhentai, id));
        Assert.True(BulkCollect.IsUserUrl(Sources.Nhentai, account.Url));
        Assert.Equal(id.Split('/')[1].Replace('-', ' '), BulkCollect.UserName(Sources.Nhentai, account.Url, "artist sample 123"));
    }

    [Fact]
    public void OtherPages_AreNotAuthors()
    {
        Assert.NotEqual(Sources.Nhentai, CreatorAccounts.Parse("https://nhentai.net/tag/sample-tag/")!.Source);
        Assert.False(BulkCollect.IsUserUrl(Sources.Nhentai, "https://nhentai.net/tag/sample-tag/"));
    }

    [Theory]
    [InlineData("(C99) [架空サークル (架空の作者)] 架空の漫画 (架空の原作) [DL版]", "架空の漫画 (架空の原作)")]
    [InlineData("[Sample Circle (Sample Artist)] Sample Book Ch. 2 [Japanese] [Digital]", "Sample Book Ch. 2")]
    [InlineData("架空の漫画 (前編)", "架空の漫画 (前編)")]
    [InlineData("[架空の作者]", "[架空の作者]")] // 外すと何も残らない
    public void Titles_LoseTheBracketsAround(string title, string expected) => Assert.Equal(expected, Nhentai.CleanTitle(title));

    [Theory]
    [InlineData("(C99) [架空サークル (架空の作者)] 架空の漫画 [DL版]", "架空サークル", "架空の作者", null)]
    [InlineData("[架空サークル（架空・ジロー）] 架空の漫画", "架空サークル", "架空・ジロー", null)]
    [InlineData("[架空の作者] 架空の漫画", null, null, "架空の作者")]
    [InlineData("[架空サークル (甲、乙)] 架空の漫画", "架空サークル", null, null)] // 何人もいる
    [InlineData("[アンソロジー] 架空の漫画", null, null, null)]
    [InlineData("架空の漫画 [架空の作者]", null, null, null)]
    public void Makers_AreReadFromTheJapaneseTitle(string title, string? circle, string? author, string? only) => Assert.Equal((circle, author, only), Nhentai.MakersIn(title));

    private static string Work(string japanese, params string[] accounts) => System.Text.Json.JsonSerializer.Serialize(new
    {
        title = new { english = "[Sample] Book", japanese }, pages = new[] { new { path = "galleries/1/1.webp" } },
        tags = accounts.Select(a => new { type = a.Split('/')[0], name = a.Split('/')[1].Replace('-', ' '), url = $"/{a}/" }),
    });

    /// <summary>サイトの作者名は英字しかない。作家もサークルも 1 人（1 つ）ずつのときだけ、題名の名前と結び付ける。</summary>
    [Fact]
    public void LocalNames_AreTiedOnlyWhenThereIsNoDoubt()
    {
        static string Names(string title, params string[] accounts) => string.Join(' ', Nhentai.ParseGallery(Work(title, accounts), "1").LocalNames.Select(n => $"{n.AccountId}={n.Name}"));
        Assert.Equal("artist/sample-artist=架空の作者 group/sample-circle=架空サークル", Names("[架空サークル (架空の作者)] 架空の漫画", "artist/sample-artist", "group/sample-circle"));
        Assert.Equal("artist/sample-artist=架空の作者", Names("[架空の作者] 架空の漫画", "artist/sample-artist"));
        Assert.Equal("group/sample-circle=架空の名前", Names("[架空の名前] 架空の漫画", "artist/sample-artist", "group/sample-circle"));
        Assert.Equal("group/sample-circle=架空サークル", Names("[架空サークル (架空の作者)] 架空の漫画", "artist/a", "artist/b", "group/sample-circle"));
        Assert.Equal("", Names("架空の漫画", "artist/sample-artist"));
    }

    [Theory]
    [InlineData("https://nhentai.net/language/japanese/?sort=popular-today", null, "/api/v2/galleries/tagged?tag_id=6346&sort=popular-today&page=1")]
    [InlineData("https://nhentai.net/language/japanese/popular-week?page=3", null, "/api/v2/galleries/tagged?tag_id=6346&sort=popular-week&page=3")]
    [InlineData("https://nhentai.net/artist/sample-artist/", "artist/sample-artist", "/api/v2/galleries/tagged?tag_id={0}&sort=date&page=1")]
    [InlineData("https://nhentai.net/search/?q=%E6%9E%B6%E7%A9%BA+language%3Ajapanese&sort=popular", null, "/api/v2/search?query=%E6%9E%B6%E7%A9%BA%20language%3Ajapanese&sort=popular&page=1")]
    public void Lists_HaveTheSameWorksInTheApi(string url, string? account, string path) => Assert.Equal((account, path), Nhentai.ListApi(url));

    [Theory]
    [InlineData("https://nhentai.net/")]
    [InlineData("https://nhentai.net/g/100001/")]
    [InlineData("https://nhentai.net/search/")]
    [InlineData("https://nhentai.example/language/japanese/")]
    public void OtherPages_HaveNoList(string url) => Assert.Null(Nhentai.ListApi(url));

    [Fact]
    public void Titles_AreReadOnlyWhenJapanese()
    {
        var titles = Nhentai.ParseTitles("""{ "result": [ { "id": 1, "english_title": "A", "japanese_title": "[架空サークル (架空の作者)] 架空の漫画 [日本語]" }, { "id": 2, "english_title": "B", "japanese_title": null }, 3 ] }""");
        Assert.Equal(("架空の漫画", "架空の作者"), Assert.Single(titles).Value);
        Assert.Empty(Nhentai.ParseTitles("""{ "error": "x" }"""));
    }

    [Fact]
    public void Gallery_IsRead()
    {
        var gallery = Nhentai.ParseGallery("""
            { "id": 100001, "media_id": "2000001", "title": { "english": "[Sample] Book [Japanese]", "japanese": "[架空サークル (架空の作者)] 架空の漫画", "pretty": "Book" }, "num_pages": 2,
              "cover": { "path": "galleries/2000001/cover.webp", "width": 350, "height": 500 },
              "pages": [ { "number": 1, "path": "galleries/2000001/1.webp" }, { "number": 2, "path": "/galleries/2000001/2.jpg" } ],
              "tags": [ { "id": 1, "type": "artist", "name": "sample artist", "url": "/artist/sample-artist/" }, { "id": 2, "type": "tag", "name": "x", "url": "/tag/x/" }, { "id": 3, "type": "group", "name": "sample circle", "url": "/group/sample-circle/" } ] }
            """, "100001");
        Assert.Equal(("架空の漫画", "galleries/2000001/cover.webp"), (gallery.Title, gallery.Cover));
        Assert.Equal(["galleries/2000001/1.webp", "galleries/2000001/2.jpg"], gallery.Images);
        Assert.Equal([("https://nhentai.net/artist/sample-artist/", "sample artist"), ("https://nhentai.net/group/sample-circle/", "sample circle")], gallery.Authors);
        Assert.Equal(["001.webp", "002.jpg"], gallery.Images.Select((p, i) => Nhentai.PageName(i, 2, p)));
        Assert.Equal("0001.webp", Nhentai.PageName(0, 1200, "galleries/1/1.webp"));
    }

    /// <summary>絵の場所が 1 つでも読めなければ、欠けた本を作らずに失敗にする。ほかの場所の絵は取りに行かない。</summary>
    [Theory]
    [InlineData("""{ "pages": [] }""")]
    [InlineData("""{ "pages": [ { "path": "galleries/1/1.webp" }, { "path": "https://example.invalid/2.webp" } ] }""")]
    [InlineData("""{ "pages": [ { "path": "galleries/1/../../2.webp" } ] }""")]
    [InlineData("""{ "error": "x" }""")]
    public void BrokenGallery_IsRefused(string json) => Assert.Throws<FormatException>(() => Nhentai.ParseGallery(json, "1"));

    [Fact]
    public void Works_KeepOnlyTheChosenLanguage()
    {
        const string json = """
            { "result": [
                { "id": 1, "english_title": "[A] One [Japanese]", "japanese_title": "[A] 一つ目", "thumbnail": "galleries/11/thumb.webp", "num_pages": 20, "tag_ids": [6346, 5] },
                { "id": "2", "english_title": "[A] Two [English]", "japanese_title": null, "thumbnail": { "path": "galleries/12/thumb.webp" }, "num_pages": 30, "tag_ids": [12227] },
                { "id": 3, "english_title": "[A] Three", "thumbnail": "https://example.invalid/x.webp", "num_pages": 8, "tag_ids": [5] } ],
              "num_pages": 4, "per_page": 25 }
            """;
        var japanese = Nhentai.ParseWorks(json, "japanese");
        Assert.Equal([new NhentaiWork("1", "一つ目", "galleries/11/thumb.webp", 20), new("3", "Three", null, 8)], japanese.Works); // 言語の分からないものは残す
        Assert.Equal((4, 1), (japanese.Pages, japanese.OtherLanguages));
        Assert.Equal(["1", "2", "3"], Nhentai.ParseWorks(json, "all").Works.Select(w => w.Id));
        Assert.Throws<FormatException>(() => Nhentai.ParseWorks("""{ "error": "x" }""", null));
        Assert.Equal((6L, (long?)null), (Nhentai.ParseTag("""{ "id": 6, "type": "artist" }""")!.Value, Nhentai.ParseTag("""{ "error": "x" }""")));
    }

    [Fact]
    public void Servers_OutsideTheSite_AreNotUsed()
    {
        var (images, thumbs) = Nhentai.ParseServers("""{ "image_servers": ["https://i1.nhentai.net/", "https://example.invalid", "http://i2.nhentai.net"], "thumb_servers": ["https://t3.nhentai.net"] }""");
        Assert.Equal(["https://i1.nhentai.net"], images);
        Assert.Equal(["https://t3.nhentai.net"], thumbs);
        Assert.Empty(Nhentai.ParseServers("[]").Images);
    }

    // ───────────── 一覧の絞り込み ─────────────

    private static string Pick(string url, string key, string value) => SiteFilters.Of(Sources.Nhentai, url).Single(f => f.Key == key).Choices.Single(c => c.Value == value).Url;

    [Theory]
    [InlineData("https://nhentai.net/language/japanese/?sort=popular-today", "popular-today", "japanese")]
    [InlineData("https://nhentai.net/language/english/popular-week", "popular-week", "english")]
    [InlineData("https://nhentai.net/", "", "all")]
    [InlineData("https://nhentai.net/artist/sample-artist/?sort=date&page=3", "", "all")]
    [InlineData("https://nhentai.net/search/?q=artist%3A%22sample+artist%22+language%3Ajapanese&sort=popular", "popular", "japanese")]
    public void Filters_AreReadFromTheUrl(string url, string sort, string language) =>
        Assert.Equal([(SiteFilters.Sort, sort), (SiteFilters.Language, language)], SiteFilters.Of(Sources.Nhentai, url).Select(f => (f.Key, f.Value)));

    [Theory]
    [InlineData("https://nhentai.net/g/100001/")]
    [InlineData("https://nhentai.net/tags/")]
    [InlineData("https://nhentai.net/search/")]
    [InlineData("https://example.invalid/language/japanese/")]
    public void OtherPages_HaveNoFilters(string url) => Assert.Empty(SiteFilters.Of(Sources.Nhentai, url));

    [Fact]
    public void Filters_OpenTheRightPage()
    {
        Assert.Equal("https://nhentai.net/language/japanese/?sort=popular-week", Pick(Nhentai.Home, SiteFilters.Sort, "popular-week"));
        Assert.Equal("https://nhentai.net/language/japanese/", Pick(Nhentai.Home, SiteFilters.Sort, ""));
        Assert.Equal("https://nhentai.net/language/english/?sort=popular-today", Pick(Nhentai.Home, SiteFilters.Language, "english"));
        // 全部の言語の人気は、検索のページにしかない。そこから言語を選ぶと、言語の一覧へ戻る
        var all = Pick(Nhentai.Home, SiteFilters.Language, "all");
        Assert.Equal("https://nhentai.net/search/?q=%2A&sort=popular-today", all);
        Assert.Equal(Nhentai.Home, Pick(all, SiteFilters.Language, "japanese"));
        Assert.Equal("https://nhentai.net/", Pick(all, SiteFilters.Sort, ""));
        // 作者のページで言語を選ぶと、その作者の検索
        const string author = "https://nhentai.net/artist/sample-artist/";
        Assert.Equal(author + "?sort=popular", Pick(author, SiteFilters.Sort, "popular"));
        var inJapanese = Pick(author, SiteFilters.Language, "japanese");
        Assert.Equal("artist:\"sample artist\" language:japanese", Uri.UnescapeDataString(new Uri(inJapanese).Query["?q=".Length..]));
        Assert.Equal("artist:\"sample artist\"", Uri.UnescapeDataString(new Uri(Pick(inJapanese, SiteFilters.Language, "all")).Query["?q=".Length..]));
    }

    /// <summary>対応する前に「Web」として登録していた作者は、開き直すと nhentai のアカウントになる。</summary>
    [Fact]
    public void AuthorsRegisteredAsPlainLinks_BecomeAccounts()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new CreatorDraft("架空の作者", null, false, [], [CreatorAccounts.Parse("https://www.pixiv.net/users/101")!]));
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(db.Folder, "test.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO creator_account(creator_id, source, account_id, url) SELECT id, 'web', 'nhentai.net/artist/sample-artist', 'https://nhentai.net/artist/sample-artist/' FROM creator";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var again = new Store(Path.Combine(db.Folder, "test.db"), db.Clock);
        Assert.Equal("架空の作者", again.FindCreatorByAccount(Sources.Nhentai, "artist/sample-artist")?.Name);
        Assert.Equal([Sources.Nhentai, Sources.Pixiv], again.GetCreators().Single().Accounts.Select(a => a.Source).Order());
    }
}
