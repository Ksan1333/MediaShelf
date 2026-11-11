namespace MediaShelf.Collecting.Tests;

public class PixivTests
{
    [Theory]
    [InlineData("https://www.pixiv.net/artworks/123456")]
    [InlineData("https://www.pixiv.net/en/artworks/123456")]
    [InlineData("https://pixiv.net/artworks/123456/")]
    [InlineData("https://www.pixiv.net/member_illust.php?mode=medium&illust_id=123456")]
    public void 作品ページのURLから作品IDを取り出す(string url)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var id));
        Assert.Equal(Sources.Pixiv, source);
        Assert.Equal("123456", id);
        Assert.True(Sources.IsValidId(Sources.Pixiv, id));
        Assert.Equal("https://www.pixiv.net/artworks/123456", Sources.CanonicalUrl(Sources.Pixiv, id));
    }

    [Theory]
    [InlineData("https://www.pixiv.net/")]
    [InlineData("https://www.pixiv.net/users/9")]
    [InlineData("https://www.pixiv.net/novel/show.php?id=1")]
    [InlineData("https://example.com/artworks/123456")]
    public void 作品以外のページは作品にしない(string url) => Assert.False(Sources.TryParseUrl(url, out _, out _));

    [Theory]
    [InlineData("https://www.pixiv.net/users/9", true)]
    [InlineData("https://www.pixiv.net/en/users/9", true)]
    [InlineData("https://www.pixiv.net/users/9/artworks", true)]
    [InlineData("https://www.pixiv.net/users/9/illustrations", true)]
    [InlineData("https://www.pixiv.net/users/9/manga", true)]
    [InlineData("https://www.pixiv.net/users/9/bookmarks/artworks", false)]
    [InlineData("https://www.pixiv.net/artworks/1", false)]
    public void 作者のページなら全部保存できる(string url, bool user) => Assert.Equal(user, BulkCollect.IsUserUrl(Sources.Pixiv, url));

    [Fact]
    public void 作者のページからユーザーIDを取り出し_作者のアカウントと同じ提供元になる()
    {
        Assert.Equal("9", Pixiv.UserIdFromUrl("https://www.pixiv.net/en/users/9/artworks"));
        Assert.Null(Pixiv.UserIdFromUrl("https://www.pixiv.net/artworks/1"));
        Assert.Null(Pixiv.UserIdFromUrl("https://rule34video.com/models/a/"));
        Assert.Equal(Sources.Pixiv, CreatorAccounts.Parse("https://www.pixiv.net/users/9")!.Source);
    }

    [Fact]
    public void 作品の情報を読む()
    {
        const string json = """
            {"error":false,"message":"","body":{"illustId":"123","illustTitle":"サンプルの絵","userId":"9","userName":"サンプル作者",
             "createDate":"2026-01-01T23:30:00+00:00","illustType":1,"pageCount":3,
             "urls":{"mini":"https://i.pximg.net/mini.jpg","small":"https://i.pximg.net/small.jpg","original":null}}}
            """;
        var i = Pixiv.ParseIllust(json, "123");
        Assert.Equal("サンプルの絵", i.Title);
        Assert.Equal("9", i.UserId);
        Assert.Equal("サンプル作者", i.UserName);
        Assert.Equal(new DateOnly(2026, 1, 2), i.Date); // 日本時間の日付
        Assert.Equal(1, i.Type);
        Assert.Equal(3, i.PageCount);
        Assert.Equal("https://i.pximg.net/small.jpg", i.ThumbnailUrl);
    }

    [Theory]
    [InlineData("該当作品は削除されたか、存在しない作品IDです。", true)]
    [InlineData("しばらく経ってから再度お試しください", false)]
    public void エラーはサイトのメッセージで_削除済みかを見分ける(string message, bool unavailable)
    {
        var json = $$"""{"error":true,"message":"{{message}}","body":[]}""";
        var ex = Assert.Throws<PixivException>(() => Pixiv.ParseIllust(json, "1"));
        Assert.Equal(message, ex.Message);
        Assert.Equal(unavailable, ex.Unavailable);
    }

    [Fact]
    public void 見つからないときは削除済みとして扱い_メッセージが空なら説明を付ける()
    {
        var gone = Pixiv.NotFound("""{"error":true,"message":"","body":[]}""");
        Assert.True(gone.Unavailable);
        Assert.Equal("見つかりませんでした（削除されたか、非公開の作品です）。", gone.Message);
        Assert.Equal("該当ユーザーは既に退会したか、存在しないユーザーIDです。",
            Pixiv.NotFound("""{"error":true,"message":"該当ユーザーは既に退会したか、存在しないユーザーIDです。","body":[]}""").Message);
        Assert.True(Pixiv.NotFound("<html>").Unavailable);
    }

    [Fact]
    public void 全ページの原寸画像を読み_pximg以外は使わない()
    {
        const string json = """
            {"error":false,"body":[
              {"urls":{"original":"https://i.pximg.net/img-original/img/2026/01/01/00/00/00/123_p0.png"}},
              {"urls":{"original":"https://i.pximg.net/img-original/img/2026/01/01/00/00/00/123_p1.jpg"}},
              {"urls":{"original":"https://example.com/evil.jpg"}},
              {"urls":{"original":null}}]}
            """;
        Assert.Equal(["https://i.pximg.net/img-original/img/2026/01/01/00/00/00/123_p0.png",
                      "https://i.pximg.net/img-original/img/2026/01/01/00/00/00/123_p1.jpg"], Pixiv.ParsePages(json));
    }

    [Fact]
    public void うごイラは原寸のコマ画像のzipとコマの表示時間を読む()
    {
        var u = Pixiv.ParseUgoira("""{"error":false,"body":{"src":"https://i.pximg.net/img-zip-ugoira/img/123_ugoira600x600.zip","originalSrc":"https://i.pximg.net/img-zip-ugoira/img/123_ugoira1920x1080.zip","frames":[{"file":"000000.jpg","delay":100},{"file":"000001.jpg","delay":250}]}}""");
        Assert.NotNull(u);
        Assert.Equal("https://i.pximg.net/img-zip-ugoira/img/123_ugoira1920x1080.zip", u.ZipUrl);
        Assert.Equal([new PixivFrame("000000.jpg", 100), new PixivFrame("000001.jpg", 250)], u.Frames);
    }

    [Theory]
    [InlineData("""{"error":false,"body":{"originalSrc":"https://i.pximg.net/a.zip","frames":[]}}""")]
    [InlineData("""{"error":false,"body":{"originalSrc":"https://i.pximg.net/a.zip","frames":[{"file":"../x.jpg","delay":100}]}}""")]
    [InlineData("""{"error":false,"body":{"originalSrc":"https://i.pximg.net/a.zip","frames":[{"file":"a'b.jpg","delay":100}]}}""")]
    [InlineData("""{"error":false,"body":{"originalSrc":"https://example.com/a.zip","frames":[{"file":"0.jpg","delay":100}]}}""")]
    public void コマがない_ファイル名がおかしい_配信元が違ううごイラは読まない(string json) => Assert.Null(Pixiv.ParseUgoira(json));

    [Fact]
    public void GIFにするコマの一覧は_1000分の1秒きざみで表示時間を付ける() =>
        Assert.Equal("ffconcat version 1.0\nfile '000000.jpg'\noption framerate 1000\nduration 0.1\nfile '000001.jpg'\noption framerate 1000\nduration 0.25\n",
            Pixiv.ConcatList([new("000000.jpg", 100), new("000001.jpg", 250)]));

    [Fact]
    public void 作者の作品IDをイラストとマンガから新しい順に集める()
    {
        const string json = """{"error":false,"body":{"illusts":{"100":null,"300":null},"manga":{"200":null},"novels":{"999":null}}}""";
        Assert.Equal(["300", "200", "100"], Pixiv.ParseProfileAll(json));
        // 作品がないと {} ではなく [] が返る
        Assert.Empty(Pixiv.ParseProfileAll("""{"error":false,"body":{"illusts":[],"manga":[]}}"""));
    }

    [Fact]
    public void 作品一覧のタイトルとサムネイルを読む()
    {
        const string json = """{"error":false,"body":{"works":{"300":{"id":"300","title":" 絵 ","url":"https://i.pximg.net/c/250x250/300.jpg"},"200":{"id":"200","title":"漫画","url":"https://example.com/x.jpg"}}}}""";
        var works = Pixiv.ParseWorks(json);
        Assert.Equal("絵", works["300"].Title);
        Assert.Equal("https://i.pximg.net/c/250x250/300.jpg", works["300"].ThumbnailUrl);
        Assert.Null(works["200"].ThumbnailUrl);
    }

    [Fact]
    public void 作品一覧のAPIのURL() =>
        Assert.Equal("/ajax/user/9/profile/illusts?ids%5B%5D=1&ids%5B%5D=2&work_category=illustManga&is_first_page=0&lang=ja",
            Pixiv.WorksApi("9", ["1", "2"]));

    [Fact]
    public void ファイル名は日付とタイトルで_複数ページなら番号を付ける()
    {
        var illust = new PixivIllust("無題", "9", "サンプル作者", new DateOnly(2026, 1, 2), 0, 2, null);
        var b = Pixiv.BaseName(illust, "123");
        Assert.Equal("20260102-無題", b);
        Assert.Equal("20260102-無題_p0.png", Pixiv.FileName(illust, b, 0, 2, "https://i.pximg.net/a/123_p0.png"));
        Assert.Equal("20260102-無題_p1.jpg", Pixiv.FileName(illust, b, 1, 2, "https://i.pximg.net/a/123_p1.jpg"));
        Assert.Equal("20260102-無題 (2)_p1.jpg", Pixiv.FileName(illust, b + " (2)", 1, 2, "https://i.pximg.net/a/123_p1.jpg"));
        Assert.Equal("20260102-無題.jpg", Pixiv.FileName(illust with { PageCount = 1 }, b, 0, 1, "https://i.pximg.net/a/123_p0.jpg"));
        Assert.Equal("20260102-無題.gif", Pixiv.FileName(illust with { Type = 2 }, b, 0, 1, "https://i.pximg.net/a/123_ugoira1920x1080.zip"));
        Assert.Equal("a_b", Pixiv.BaseName(illust with { Title = "a/b", Date = null }, "1"));
        Assert.Equal("20260102-1", Pixiv.BaseName(illust with { Title = "" }, "1"));
    }

    [Fact]
    public void 作者のフォルダは作者名で_なければユーザーID()
    {
        Assert.Equal("サンプル作者", Pixiv.CreatorFolder(new("t", "9", "サンプル作者", null, 0, 1, null)));
        Assert.Equal("9", Pixiv.CreatorFolder(new("t", "9", " ", null, 0, 1, null)));
    }

    [Fact]
    public void ログイン中かをPHPSESSIDで見分ける()
    {
        NetscapeCookie C(string v) => new(".pixiv.net", "/", true, true, 0, "PHPSESSID", v);
        Assert.True(Pixiv.IsLoggedIn([C("12345_abcdef")]));
        Assert.False(Pixiv.IsLoggedIn([C("abcdef")]));
        Assert.False(Pixiv.IsLoggedIn([]));
    }
}
