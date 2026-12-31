using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>2027-01-01 ユーザー希望「e-hentai に対応してほしい」。作品・作者はどれも架空。</summary>
public class EHentaiTests
{
    /// <summary>作品は hitomi.la の同じ番号のものとして扱う（保存済みの印・もう持っているかが、hitomi.la と共通になる）。</summary>
    [Theory]
    [InlineData("https://e-hentai.org/g/1234567/0123abcdef/", "1234567")]
    [InlineData("https://e-hentai.org/g/1234567/0123abcdef/?p=2", "1234567")]
    [InlineData("https://e-hentai.org/s/0123abcdef/1234567-1", null)] // 中のページ
    [InlineData("https://e-hentai.org/archiver.php?gid=1234567&token=0123abcdef", null)]
    [InlineData("https://e-hentai.org/uploader/sample", null)]
    [InlineData("https://e-hentai.org.example.com/g/1234567/0123abcdef/", null)]
    public void Works_AreTheSameWorksAsOnHitomi(string url, string? id)
    {
        Assert.Equal(id is not null, Sources.TryParseUrl(url, out var source, out var found));
        if (id is not null) Assert.Equal((Sources.Hitomi, id), (source, found));
        Assert.Equal(Sources.Hitomi, Sources.ItemsOf(Sources.EHentai));
        Assert.Equal(Sources.Nhentai, Sources.ItemsOf(Sources.Nhentai));
        Assert.DoesNotContain(Sources.EHentai, Sources.Downloadable); // 保存待ち・一時停止・保存先は hitomi.la と一緒
    }

    [Theory]
    [InlineData("https://e-hentai.org/tag/artist:sample+artist", "artist/sample%20artist")]
    [InlineData("https://e-hentai.org/tag/artist:Sample_Artist/", "artist/sample%20artist")]
    [InlineData("https://e-hentai.org/tag/group:sample%20circle?next=123", "group/sample%20circle")]
    [InlineData("https://e-hentai.org/tag/artist:s.sample", "artist/s.sample")]
    public void AuthorPages_AreTheSameAuthorsAsOnHitomi(string url, string account)
    {
        Assert.Equal(new AccountRef(Sources.Hitomi, account, $"https://hitomi.la/{account}-japanese.html"), CreatorAccounts.Parse(url));
        Assert.True(BulkCollect.IsUserUrl(Sources.EHentai, url));
        Assert.Equal(CreatorAccounts.Parse($"https://hitomi.la/{account}-all.html"), CreatorAccounts.Parse(url));
    }

    [Theory]
    [InlineData("https://e-hentai.org/tag/female:sample")]
    [InlineData("https://e-hentai.org/uploader/sample")]
    public void OtherPages_AreNotAuthors(string url)
    {
        Assert.Equal(Sources.Web, CreatorAccounts.Parse(url)!.Source);
        Assert.False(BulkCollect.IsUserUrl(Sources.EHentai, url));
    }

    private static string Pick(string url, string key, string value) => SiteFilters.Of(Sources.EHentai, url).Single(f => f.Key == key).Choices.Single(c => c.Value == value).Url;

    private static string[] Read(string url) => [.. SiteFilters.Of(Sources.EHentai, url).Select(f => f.Value)];

    [Fact]
    public void Filters_KeepTheOtherConditions()
    {
        Assert.Equal(["", "japanese", EHentai.Savable], Read(EHentai.Home));
        Assert.DoesNotContain(SiteFilters.Of(Sources.EHentai, EHentai.Home), f => f.Key == SiteFilters.Kind && f.IsSet); // はじめの種類は、変えていない扱い
        var manga = Pick(EHentai.Home, SiteFilters.Kind, "1019");
        Assert.Equal("https://e-hentai.org/?f_cats=1019&f_search=language%3Ajapanese", manga);
        Assert.Equal("https://e-hentai.org/?f_cats=1019&f_search=language%3Aenglish", Pick(manga, SiteFilters.Language, "english"));
        Assert.Equal("https://e-hentai.org/?f_search=language%3Ajapanese", Pick(manga, SiteFilters.Kind, "0"));

        // 人気の一覧は、サイトが言語では絞れないので、種類だけ。戻すと日本語
        var popular = Pick(EHentai.Home, SiteFilters.Sort, "popular");
        Assert.Equal("https://e-hentai.org/popular?f_cats=961", popular);
        Assert.Equal([SiteFilters.Sort, SiteFilters.Kind], SiteFilters.Of(Sources.EHentai, popular).Select(f => f.Key));
        Assert.Equal(EHentai.Home, Pick(popular, SiteFilters.Sort, ""));

        // 続きのページから選んでも、1 ページ目から
        Assert.Equal("https://e-hentai.org/?f_cats=961&f_search=language%3Akorean", Pick(EHentai.Home + "&next=4000000", SiteFilters.Language, "korean"));
    }

    /// <summary>作者のページで言語を選ぶと、その作者の検索。すべてに戻すと、作者のページ（「全部保存」が出る）に戻る。</summary>
    [Fact]
    public void Filters_OnAnAuthorPage()
    {
        const string author = "https://e-hentai.org/tag/artist:sample+artist";
        Assert.Equal(["all", "0"], Read(author));
        var inJapanese = Pick(author, SiteFilters.Language, "japanese");
        Assert.Equal("?f_search=artist:\"sample artist$\" language:japanese", Uri.UnescapeDataString(new Uri(inJapanese).Query));
        Assert.Equal(["japanese", "0"], Read(inJapanese));
        Assert.Equal(author, Pick(inJapanese, SiteFilters.Language, "all"));
        Assert.True(BulkCollect.IsUserUrl(Sources.EHentai, Pick(inJapanese, SiteFilters.Language, "all")));
    }

    [Theory]
    [InlineData("https://e-hentai.org/manga", new[] { "", "all", "1019" })]
    [InlineData("https://e-hentai.org/?f_cats=5&f_search=language:%22english%24%22", new[] { "", "english", "5" })] // サイトの画面で選んだ組み合わせ
    [InlineData("https://e-hentai.org/?f_search=sample+words", new[] { "all", "0" })]
    [InlineData("https://e-hentai.org/g/1234567/0123abcdef/", new string[0])]
    [InlineData("https://e-hentai.org/favorites.php", new string[0])]
    [InlineData("https://example.com/", new string[0])]
    public void Filters_ReadTheSitesOwnPages(string url, string[] values) => Assert.Equal(values, Read(url));

    /// <summary>題名は、hitomi.la の一覧と同じ（日本語があれば日本語）。</summary>
    [Theory]
    [InlineData("""{"files":[],"title":"Sample Book","japanese_title":"架空の本"}""", "架空の本")]
    [InlineData("""{"files":[],"title":"Sample Book","japanese_title":null}""", "Sample Book")]
    [InlineData("""{"files":[]}""", null)]
    public void Titles_ComeFromHitomisRecord(string json, string? title) => Assert.Equal(title, HitomiPages.ParseGallery("var galleryinfo = " + json)!.Title);
}
