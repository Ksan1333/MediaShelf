namespace MediaShelf.Collecting.Tests;

/// <summary>X のページが読んだ返事から、画像と動画のある投稿を読む（名前・ID・URL はどれも架空のもの）。</summary>
public class XPostsTests
{
    static string User(string screen, string name) => $$$$$"""{"user_results":{"result":{"__typename":"User","rest_id":"1","core":{"name":"{{{{{name}}}}}","screen_name":"{{{{{screen}}}}}"},"legacy":{}}}}""";

    static string Photo(string file) => $$$"""{"type":"photo","media_url_https":"https://pbs.twimg.com/media/{{{file}}}","original_info":{"width":3000,"height":2000}}""";

    static string Video(int width, int height, string variants) =>
        $$$"""{"type":"video","media_url_https":"https://pbs.twimg.com/ext_tw_video_thumb/1/pu/img/thumb.jpg","original_info":{"width":{{{width}}},"height":{{{height}}}},"video_info":{"variants":[{{{variants}}}]}}""";

    static string Tweet(string id, string user, string text, string media, string more = "") =>
        $$$"""{"__typename":"Tweet","rest_id":"{{{id}}}","core":{{{user}}},"legacy":{"full_text":"{{{text}}}","entities":{},"extended_entities":{"media":[{{{media}}}]}{{{more}}} } }""";

    static string Page(params string[] tweets) =>
        """{"data":{"user":{"result":{"timeline":{"timeline":{"instructions":[{"type":"TimelineAddEntries","entries":[{"content":{"items":["""
        + string.Join(',', tweets.Select(t => "{\"item\":{\"itemContent\":{\"tweet_results\":{\"result\":" + t + "}}}}"))
        + "]}}]}]}}}}}}";

    [Fact]
    public void 返事の中から_画像と動画のある投稿を読む()
    {
        const string small = """{"content_type":"video/mp4","bitrate":256000,"url":"https://video.twimg.com/ext_tw_video/1/pu/vid/avc1/480x270/a.mp4?tag=1"}""";
        const string big = """{"content_type":"video/mp4","bitrate":2176000,"url":"https://video.twimg.com/ext_tw_video/1/pu/vid/avc1/1280x720/b.mp4?tag=1"}""";
        const string hls = """{"content_type":"application/x-mpegURL","url":"https://video.twimg.com/ext_tw_video/1/pu/pl/c.m3u8"}""";
        var posts = XPosts.Parse(Page(
            Tweet("1900000000000000001", User("Sample_Artist", "架空の絵描き"), "新しい絵 &amp; ラフ https://t.co/abc", Photo("AAA.jpg") + "," + Photo("BBB.png")),
            Tweet("1900000000000000002", User("Sample_Artist", "架空の絵描き"), "", Video(1280, 720, $"{small},{hls},{big}")),
            """{"__typename":"Tweet","rest_id":"1900000000000000003","core":""" + User("Sample_Artist", "架空の絵描き") + ""","legacy":{"full_text":"文だけ","entities":{}}}"""));

        Assert.Equal(["1900000000000000001", "1900000000000000002"], posts.Select(p => p.Id));
        var pictures = posts[0];
        Assert.Equal(("sample_artist", "架空の絵描き", "https://x.com/Sample_Artist/status/1900000000000000001"), (pictures.Account, pictures.Name, pictures.Url));
        Assert.Equal("新しい絵 & ラフ", pictures.Text); // 終わりに付く、投稿へのリンクは除く
        Assert.Equal("@sample_artist 新しい絵 & ラフ", pictures.Title);
        Assert.Equal(["https://pbs.twimg.com/media/AAA?format=jpg&name=orig", "https://pbs.twimg.com/media/BBB?format=png&name=orig"], pictures.Files.Select(f => f.Url));
        Assert.Equal([".jpg", ".png"], pictures.Files.Select(f => f.Extension));
        Assert.Equal("https://pbs.twimg.com/media/AAA?format=jpg&name=small", pictures.Thumb);

        var video = Assert.Single(posts[1].Files);
        Assert.Equal(("https://video.twimg.com/ext_tw_video/1/pu/vid/avc1/1280x720/b.mp4?tag=1", ".mp4", true, false), (video.Url, video.Extension, video.IsVideo, video.IsReduced));
        Assert.Equal("@sample_artist", posts[1].Title);
    }

    [Fact]
    public void 元がもっと大きい動画は_小さいものだと分かる()
    {
        const string hd = """{"content_type":"video/mp4","bitrate":2176000,"url":"https://video.twimg.com/ext_tw_video/1/pu/vid/avc1/1280x720/b.mp4"}""";
        Assert.True(Assert.Single(Assert.Single(XPosts.Parse(Page(Tweet("1900000000000000004", User("a", "a"), "", Video(3840, 2160, hd))))).Files).IsReduced);
        // 縦長でも、長いほうどうしで比べる
        const string tall = """{"content_type":"video/mp4","bitrate":2176000,"url":"https://video.twimg.com/ext_tw_video/1/pu/vid/avc1/720x1280/b.mp4"}""";
        Assert.False(Assert.Single(Assert.Single(XPosts.Parse(Page(Tweet("1900000000000000005", User("a", "a"), "", Video(720, 1280, tall))))).Files).IsReduced);
    }

    [Fact]
    public void リポストは_元の投稿だけを読み_包まれた投稿も読む()
    {
        var original = Tweet("1900000000000000010", User("other_person", "ほかの人"), "元の投稿", Photo("CCC.jpg"));
        var repost = Tweet("1900000000000000011", User("Sample_Artist", "架空の絵描き"), "RT", Photo("CCC.jpg"), ",\"retweeted_status_result\":{\"result\":" + original + "}");
        var wrapped = """{"__typename":"TweetWithVisibilityResults","tweet":""" + Tweet("1900000000000000012", User("Sample_Artist", "架空の絵描き"), "", Photo("DDD.jpg")) + "}";
        var posts = XPosts.Parse(Page(repost, wrapped, wrapped));
        Assert.Equal([("1900000000000000010", "other_person"), ("1900000000000000012", "sample_artist")], posts.Select(p => (p.Id, p.Account)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<html>")]
    [InlineData("""{"errors":[{"message":"Rate limit exceeded"}]}""")]
    [InlineData("""{"rest_id":"1","legacy":{"extended_entities":{"media":"なし"}}}""")]
    public void 読めない返事は_空にする(string json) => Assert.Empty(XPosts.Parse(json));

    [Theory]
    [InlineData("https://x.com/i/api/graphql/AbC-1_x/UserMedia?variables=%7B%7D", "UserMedia")]
    [InlineData("https://api.x.com/graphql/AbC/TweetResultByRestId?variables=1", "TweetResultByRestId")]
    [InlineData("https://x.com/i/api/graphql/AbC/TweetDetail", "TweetDetail")]
    [InlineData("https://x.com/i/api/graphql/AbC/UserByScreenName", null)]
    [InlineData("https://x.com/i/api/1.1/jot/client_event.json", null)]
    [InlineData("https://example.com/i/api/graphql/AbC/UserMedia", null)]
    [InlineData("https://x.com.example.com/i/api/graphql/AbC/UserMedia", null)]
    public void 投稿を読んだ返事だけを見る(string url, string? name) => Assert.Equal(name, XPosts.Operation(url));

    [Theory]
    [InlineData("https://pbs.twimg.com/media/AAA.jpg", "https://pbs.twimg.com/media/AAA?format=jpg&name=orig", ".jpg")]
    [InlineData("https://pbs.twimg.com/media/AAA.jpg:large", "https://pbs.twimg.com/media/AAA?format=jpg&name=orig", ".jpg")]
    [InlineData("https://pbs.twimg.com/media/AAA?format=png&name=900x900", "https://pbs.twimg.com/media/AAA?format=png&name=orig", ".png")]
    [InlineData("https://pbs.twimg.com/media/AAA?format=webp&name=small", "https://pbs.twimg.com/media/AAA?format=jpg&name=orig", ".jpg")]
    public void 画像は元の大きさで取る(string url, string original, string extension) =>
        Assert.Equal((original, extension), (XPosts.Original(url)!.Url, XPosts.Original(url)!.Extension));

    [Fact]
    public void 元の大きさがなければ_順に小さくする()
    {
        var url = XPosts.Original("https://pbs.twimg.com/media/AAA.jpg")!.Url;
        Assert.Equal("https://pbs.twimg.com/media/AAA?format=jpg&name=4096x4096", url = XPosts.Smaller(url)!);
        Assert.Equal("https://pbs.twimg.com/media/AAA?format=jpg&name=large", url = XPosts.Smaller(url)!);
        Assert.Null(XPosts.Smaller(url));
        Assert.Null(XPosts.Smaller("https://video.twimg.com/a.mp4"));
        Assert.Null(XPosts.Original("https://example.com/media/AAA.jpg"));
    }

    [Theory]
    [InlineData("https://x.com/a/status/123/photo/1", true)]
    [InlineData("https://x.com/a/status/123/video/1", false)]
    [InlineData("https://x.com/a/status/123", false)]
    [InlineData(null, false)]
    public void 画像の投稿として頼まれたかが分かる(string? url, bool photo) => Assert.Equal(photo, XPosts.IsPhotoUrl(url));

    [Theory]
    [InlineData("https://x.com/Sample_Artist/status/1900000000000000001/photo/1")]
    [InlineData("https://x.com/Sample_Artist/status/1900000000000000001/video/1")]
    [InlineData("https://x.com/Sample_Artist/status/1900000000000000001")]
    public void 絵へのリンクも_同じ投稿として扱う(string url)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var id));
        Assert.Equal((Sources.X, "1900000000000000001"), (source, id));
        Assert.Equal("sample_artist", CreatorAccounts.AccountOfItem(source, id, url));
    }

    [Fact]
    public void 投稿した時刻は_IDから分かる()
    {
        // 2026-01-01 00:00:00 UTC の投稿の ID
        var id = (new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() - 1288834974657 << 22).ToString();
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), XPosts.TimeOf(id));
        var post = new SitePost(Sources.X, id, "https://x.com/a/status/" + id, "a", "a", "", XPosts.TimeOf(id), [new("https://pbs.twimg.com/media/A?format=jpg&name=orig", ".jpg"), new("https://video.twimg.com/b.mp4", ".mp4", IsVideo: true)]);
        Assert.Equal([$"20260101-{id}_1.jpg", $"20260101-{id}_2.mp4"], [post.FileName(0), post.FileName(1)]);
        Assert.Equal($"20260101-{id}.jpg", (post with { Files = [post.Files[0]] }).FileName(0)); // yt-dlp で保存した動画と同じ名前の付け方
    }

    [Theory]
    [InlineData("https://x.com/Sample_Artist", true)]
    [InlineData("https://x.com/Sample_Artist/media", true)]
    [InlineData("https://twitter.com/Sample_Artist/", true)]
    [InlineData("https://x.com/home", false)]
    [InlineData("https://x.com/explore", false)]
    [InlineData("https://x.com/search?q=a", false)]
    [InlineData("https://x.com/i/bookmarks", false)]
    [InlineData("https://x.com/Sample_Artist/status/1", false)]
    [InlineData("https://x.com/Sample_Artist/followers", false)]
    public void 作者のページなら全部保存できる(string url, bool user) => Assert.Equal(user, BulkCollect.IsUserUrl(Sources.X, url));

    [Fact]
    public void 作者の名前は_URLから読む() => Assert.Equal("sample_artist", BulkCollect.UserName(Sources.X, "https://x.com/Sample_Artist/media", "Xユーザーの架空の絵描きさん / X"));
}
