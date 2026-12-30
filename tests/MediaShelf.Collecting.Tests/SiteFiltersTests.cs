namespace MediaShelf.Collecting.Tests;

/// <summary>サイトの一覧の絞り込み：今の URL から選ばれているものを読み、選んだときの URL を作る。</summary>
public sealed class SiteFiltersTests
{
    static SiteFilter Get(string source, string url, string key, params SiteOffer[] offers) => Assert.Single(SiteFilters.Of(source, url, offers), f => f.Key == key);

    static string Pick(string source, string url, string key, string value, params SiteOffer[] offers) => Get(source, url, key, offers).Choices.Single(c => c.Value == value).Url;

    [Theory]
    [InlineData("https://hitomi.la/", "", "all", "")]
    [InlineData("https://hitomi.la/index-japanese.html?page=3", "", "japanese", "")]
    [InlineData("https://hitomi.la/popular/today-japanese.html", "today", "japanese", "")]
    [InlineData("https://hitomi.la/date/published-all.html", "published", "all", "")]
    [InlineData("https://hitomi.la/artist/sample%20artist-japanese.html", "", "japanese", "")]
    [InlineData("https://hitomi.la/group/a-b-english.html", "", "english", "")]
    [InlineData("https://hitomi.la/artist/popular/week/sample%20artist-japanese.html?page=2", "week", "japanese", "")]
    [InlineData("https://hitomi.la/type/popular/month/manga-korean.html", "month", "korean", "manga")]
    [InlineData("https://hitomi.la/search.html?artist%3Asample%20type%3Amanga%20language%3Ajapanese%20orderby%3Apopular%20orderbykey%3Aweek", "week", "japanese", "manga")]
    [InlineData("https://hitomi.la/search.html?sample_artist", "", "all", "")]
    [InlineData("https://hitomi.la/index-klingon.html", "", "klingon", "")]
    public void Hitomi_ReadsWhatIsChosen(string url, string sort, string language, string kind) =>
        Assert.Equal((sort, language, kind), (Get(Sources.Hitomi, url, SiteFilters.Sort).Value, Get(Sources.Hitomi, url, SiteFilters.Language).Value, Get(Sources.Hitomi, url, SiteFilters.Kind).Value));

    [Theory]
    // 並び順
    [InlineData("https://hitomi.la/popular/today-japanese.html", SiteFilters.Sort, "week", "https://hitomi.la/popular/week-japanese.html")]
    [InlineData("https://hitomi.la/popular/today-japanese.html", SiteFilters.Sort, "", "https://hitomi.la/index-japanese.html")]
    [InlineData("https://hitomi.la/", SiteFilters.Sort, "published", "https://hitomi.la/date/published-all.html")]
    [InlineData("https://hitomi.la/artist/sample%20artist-japanese.html?page=2", SiteFilters.Sort, "year", "https://hitomi.la/artist/popular/year/sample%20artist-japanese.html")]
    [InlineData("https://hitomi.la/artist/popular/year/sample%20artist-japanese.html", SiteFilters.Sort, "", "https://hitomi.la/artist/sample%20artist-japanese.html")]
    [InlineData("https://hitomi.la/tag/female%3Aelf-all.html", SiteFilters.Sort, "published", "https://hitomi.la/tag/date/published/female%3Aelf-all.html")]
    [InlineData("https://hitomi.la/artist/sample%20artist-japanese.html", SiteFilters.Sort, "random", "https://hitomi.la/search.html?artist%3Asample_artist%20language%3Ajapanese%20orderbydirection%3Arandom")]
    // 言語
    [InlineData("https://hitomi.la/popular/today-japanese.html?page=4", SiteFilters.Language, "all", "https://hitomi.la/popular/today-all.html")]
    [InlineData("https://hitomi.la/group/a-b-all.html", SiteFilters.Language, "japanese", "https://hitomi.la/group/a-b-japanese.html")]
    [InlineData("https://hitomi.la/search.html?sample_artist", SiteFilters.Language, "japanese", "https://hitomi.la/search.html?sample_artist%20language%3Ajapanese")]
    // 種類（作者のページなどでは、検索のページにする）
    [InlineData("https://hitomi.la/popular/week-japanese.html", SiteFilters.Kind, "manga", "https://hitomi.la/type/popular/week/manga-japanese.html")]
    [InlineData("https://hitomi.la/type/manga-japanese.html", SiteFilters.Kind, "", "https://hitomi.la/index-japanese.html")]
    [InlineData("https://hitomi.la/tag/popular/week/female%3Aelf%20ears-all.html", SiteFilters.Kind, "manga", "https://hitomi.la/search.html?female%3Aelf_ears%20type%3Amanga%20orderby%3Apopular%20orderbykey%3Aweek")]
    public void Hitomi_MakesTheUrl(string url, string key, string value, string expected)
    {
        Assert.Equal(expected, Pick(Sources.Hitomi, url, key, value));
        Assert.Equal(value, Get(Sources.Hitomi, expected, key).Value); // 開いた先でも、選んだものが選ばれている
    }

    [Theory]
    [InlineData(Sources.Hitomi, "https://hitomi.la/galleries/1.html")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/reader/1.html")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/doujinshi/sample-japanese-1.html")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/alltags-a.html")]
    [InlineData(Sources.Hitomi, "https://example.com/index-japanese.html")]
    [InlineData(Sources.Hitomi, "")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/video/1/sample/")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/models/")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/members/123/")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com.example.com/")]
    [InlineData(Sources.Pawchive, "https://pawchive.pw/patreon/user/1/post/2")]
    [InlineData(Sources.Pawchive, "https://pawchive.pw/patreon/user/1")]
    [InlineData(Sources.Pixiv, "https://www.pixiv.net/")]
    public void OtherPages_HaveNone(string source, string url) => Assert.Empty(SiteFilters.Of(source, url));

    [Theory]
    [InlineData("https://rule34video.com/?post_date_from=1&sort_by=video_viewed", SiteFilters.Period, "7", "https://rule34video.com/?sort_by=video_viewed&post_date_from=7")]
    [InlineData("https://rule34video.com/?post_date_from=1&sort_by=video_viewed", SiteFilters.Period, "", "https://rule34video.com/?sort_by=video_viewed")]
    [InlineData("https://rule34video.com/?post_date_from=1&sort_by=video_viewed", SiteFilters.Sort, "rating", "https://rule34video.com/?post_date_from=1&sort_by=rating")]
    [InlineData("https://rule34video.com/latest-updates/3/", SiteFilters.Length, "180-600", "https://rule34video.com/latest-updates/?duration_from=180&duration_to=600")]
    [InlineData("https://rule34video.com/search/2024/2/?duration_from=180&duration_to=600&from_videos=2", SiteFilters.Length, "1800-", "https://rule34video.com/search/2024/?duration_from=1800")]
    [InlineData("https://rule34video.com/models/some-name/?is_hd=1", SiteFilters.Quality, "", "https://rule34video.com/models/some-name/")]
    [InlineData("https://rule34video.com/members/123/videos/2/", SiteFilters.Quality, "1", "https://rule34video.com/members/123/videos/?is_hd=1")]
    public void Rule34Video_ChangesOneConditionAndKeepsTheRest(string url, string key, string value, string expected)
    {
        Assert.Equal(expected, Pick(Sources.Rule34Video, url, key, value));
        Assert.Equal(value, Get(Sources.Rule34Video, expected, key).Value);
    }

    [Fact]
    public void Rule34Video_KeepsAnOrderItDoesNotKnow()
    {
        const string home = "https://rule34video.com/?post_date_from=1&sort_by=video_viewed";
        Assert.Contains(Get(Sources.Rule34Video, "https://rule34video.com/?sort_by=ctr", SiteFilters.Sort).Choices, c => c is { Value: "ctr", Name: "ctr" });
        Assert.True(Get(Sources.Rule34Video, home, SiteFilters.Period).IsSet);
        Assert.False(Get(Sources.Rule34Video, home, SiteFilters.Length).IsSet);
    }

    [Fact]
    public void Pawchive_SwitchesBetweenPopularAndNew()
    {
        const string home = "https://pawchive.pw/posts/popular";
        Assert.Equal("recent", Get(Sources.Pawchive, home, SiteFilters.Sort).Value);
        Assert.Equal("week", Get(Sources.Pawchive, home + "?date=2026-12-30&period=week&o=50", SiteFilters.Sort).Value);
        Assert.Equal("new", Get(Sources.Pawchive, "https://pawchive.pw/posts?o=50", SiteFilters.Sort).Value);
        Assert.Equal("https://pawchive.pw/posts/popular?period=week", Pick(Sources.Pawchive, home, SiteFilters.Sort, "week"));
        Assert.Equal("https://pawchive.pw/posts/popular?date=2026-12-30&period=week", Pick(Sources.Pawchive, home, SiteFilters.Sort, "week", new SiteOffer("week", "https://pawchive.pw/posts/popular?date=2026-12-30&period=week"))); // ページのリンクを先に使う
        Assert.Equal("https://pawchive.pw/posts", Pick(Sources.Pawchive, home, SiteFilters.Sort, "new"));
    }

    const string Popular = "https://pawchive.pw/posts/popular";

    static readonly DateOnly Today = new(2026, 12, 31);

    static string Steps(string url, params SiteOffer[] offers) => string.Join(' ', SiteFilters.Steps(Sources.Pawchive, url, Today, offers).Select(s => $"{s.Name}={s.Url?.Replace(Popular, "")}"));

    [Theory]
    [InlineData("", "前の日=?date=2026-12-30&period=day 前の週=?date=2026-12-24&period=week 前の月=?date=2026-11-30&period=month")] // サイトと同じく、最初のページからどれへも行ける
    [InlineData("?o=50", "前の日=?date=2026-12-30&period=day 前の週=?date=2026-12-24&period=week 前の月=?date=2026-11-30&period=month")]
    [InlineData("?period=day", "前の日=?date=2026-12-30&period=day 次の日=")]
    [InlineData("?date=2026-12-30&period=day&o=100", "前の日=?date=2026-12-29&period=day 次の日=?date=2026-12-31&period=day")]
    [InlineData("?date=2026-12-31&period=day", "前の日=?date=2026-12-30&period=day 次の日=")] // まだ来ていない日へは送らない
    [InlineData("?date=2026-01-01&period=day", "前の日=?date=2025-12-31&period=day 次の日=?date=2026-01-02&period=day")]
    [InlineData("?date=2026-12-24&period=week", "前の週=?date=2026-12-17&period=week 次の週=?date=2026-12-31&period=week")]
    [InlineData("?date=2026-11-30&period=month", "前の月=?date=2026-10-30&period=month 次の月=?date=2026-12-30&period=month")]
    [InlineData("?date=2026-12-30&period=year", "")] // 知らない期間
    public void Pawchive_StepsThroughTheDays(string query, string expected) => Assert.Equal(expected, Steps(Popular + query));

    [Fact]
    public void Pawchive_FollowsTheLinksOfThePage()
    {
        SiteOffer Link(string period, string day) => new(period, $"https://pawchive.pw/posts/popular?date={day}&period={period}");
        // 前の月の 1 日へ送るサイトなら、同じ所へ。同じ期間のリンクだけを見る
        Assert.Equal("前の月=?date=2026-10-01&period=month 次の月=?date=2026-12-01&period=month",
            Steps(Popular + "?date=2026-11-15&period=month", Link("month", "2026-12-01"), Link("month", "2026-11-15"), Link("month", "2026-10-01"), Link("day", "2026-11-14")));
        // 今の月・今の週のリンクが別の日を指していても、前後と取り違えない
        Assert.Equal("前の月=?date=2026-10-01&period=month 次の月=?date=2026-12-01&period=month",
            Steps(Popular + "?date=2026-11-30&period=month", Link("month", "2026-10-01"), Link("month", "2026-11-01"), Link("month", "2026-12-01")));
        Assert.Equal("前の週=?date=2026-12-14&period=week 次の週=?date=2026-12-28&period=week",
            Steps(Popular + "?date=2026-12-24&period=week", Link("week", "2026-12-14"), Link("week", "2026-12-21"), Link("week", "2026-12-28")));
        // 期間を替えるときは、同じ日のまま（前の日へのリンクが先にあっても、それを開かない）
        Assert.Equal(Popular + "?date=2026-11-15&period=day", Pick(Sources.Pawchive, Popular + "?date=2026-11-15&period=month", SiteFilters.Sort, "day", Link("day", "2026-11-14"), Link("day", "2026-11-15")));
        Assert.Equal(Popular + "?date=2026-12-31&period=day", Pick(Sources.Pawchive, Popular, SiteFilters.Sort, "day", Link("day", "2026-12-30"), Link("day", "2026-12-31")));
    }

    [Fact]
    public void Pawchive_StepsOnlyOnThePopularPages_AndStartsWithoutADay()
    {
        Assert.Empty(Steps("https://pawchive.pw/posts"));
        Assert.Empty(Steps("https://pawchive.pw/patreon/user/1"));
        Assert.Empty(SiteFilters.Steps(Sources.Hitomi, "https://hitomi.la/popular/today-japanese.html", Today));
        Assert.Equal(new DateOnly(2026, 11, 15), SiteFilters.DayOf(Sources.Pawchive, Popular + "?date=2026-11-15&period=month"));
        Assert.Null(SiteFilters.DayOf(Sources.Pawchive, Popular + "?date=x"));
        Assert.Equal(Popular + "?period=month", SiteFilters.StartOf(Sources.Pawchive, Popular + "?date=2026-11-15&period=month")); // 「いつもこの条件で開く」は、開いた日のものを出す
        Assert.Equal(Popular, SiteFilters.StartOf(Sources.Pawchive, Popular));
        Assert.Equal("https://hitomi.la/", SiteFilters.StartOf(Sources.Hitomi, "https://hitomi.la/"));
    }

    [Fact]
    public void Hitomi_LanguageOfACreatorsPage_CanBeReplaced()
    {
        Assert.Equal("all", SiteFilters.LanguageOf(Sources.Hitomi, "https://hitomi.la/artist/sample%20artist-all.html"));
        Assert.Equal("https://hitomi.la/artist/sample%20artist-japanese.html", SiteFilters.WithLanguage("https://hitomi.la/artist/sample%20artist-all.html", "japanese"));
        Assert.Equal("https://hitomi.la/galleries/1.html", SiteFilters.WithLanguage("https://hitomi.la/galleries/1.html", "japanese"));
        Assert.Null(SiteFilters.LanguageOf(Sources.Rule34Video, "https://rule34video.com/models/some-name/"));
        Assert.Equal(("日本語", "klingon"), (SiteFilters.LanguageName("japanese"), SiteFilters.LanguageName("klingon")));
    }
}
