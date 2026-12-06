namespace MediaShelf.Collecting.Tests;

public class YtDlpErrorsTests
{
    [Theory]
    [InlineData("[youtube] 6xPGD0KvC7Y: Video unavailable. It was blocked due to the claimed content by Shueisha.", "Shueisha")]
    [InlineData("[youtube] r_1R__RR14o: Video unavailable. It was blocked due to the claimed content by Sony Music Entertainment (Japan) Inc..", "Sony Music Entertainment (Japan) Inc.")]
    public void 権利者のブロックは取得不可_権利者名を出す(string error, string owner)
    {
        var f = YtDlpErrors.Classify(error, usedCookies: false);
        Assert.Equal(YtDlpFailureKind.Unavailable, f.Kind);
        Assert.Equal($"権利者（{owner}）の申し立てにより、この地域では見られません", f.Message);
    }

    [Theory]
    [InlineData("[youtube] -xKM3mGt2pE: Video unavailable. This video is not available")]
    [InlineData("[youtube] aaaaaaaaaaa: Private video. Sign in if you've been granted access to this video")]
    [InlineData("[youtube] aaaaaaaaaaa: Video unavailable. This video has been removed by the uploader")]
    [InlineData("[youtube] aaaaaaaaaaa: Video unavailable. The uploader has not made this video available in your country")]
    [InlineData("[youtube] aaaaaaaaaaa: Video unavailable. This video is no longer available because the YouTube account associated with this video has been terminated.")]
    public void 何度やっても取れないものは取得不可(string error)
    {
        var f = YtDlpErrors.Classify(error, usedCookies: false);
        Assert.Equal(YtDlpFailureKind.Unavailable, f.Kind);
        Assert.DoesNotContain("youtube", f.Message);
    }

    [Fact]
    public void 年齢制限は取得不可にせず_cookieの設定を案内する()
    {
        const string e = "[youtube] hc0ZDaAZQT0: Sign in to confirm your age. This video may be inappropriate for some users. Use --cookies-from-browser or --cookies for the authentication.";
        var without = YtDlpErrors.Classify(e, usedCookies: false);
        Assert.Equal(YtDlpFailureKind.LoginRequired, without.Kind);
        Assert.Contains("設定", without.Message);
        var with = YtDlpErrors.Classify(e, usedCookies: true);
        Assert.Equal(YtDlpFailureKind.LoginRequired, with.Kind);
        Assert.Contains("ログイン切れ", with.Message);
    }

    [Fact]
    public void cookieを読めないのは設定の問題なので取得不可にしない()
    {
        var f = YtDlpErrors.Classify("Could not copy Chrome cookie database. See  https://github.com/yt-dlp/yt-dlp/issues/7271  for more info", true);
        Assert.Equal(YtDlpFailureKind.Other, f.Kind);
        Assert.Contains("Firefox", f.Message);
    }

    [Fact]
    public void ボット判定と429は制限中として扱い_ほかの一時的なエラーは再試行できる()
    {
        Assert.Equal(YtDlpFailureKind.Blocked, YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: Unable to download API page: HTTP Error 429: Too Many Requests", false).Kind);
        Assert.Equal(YtDlpFailureKind.Blocked, YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: Sign in to confirm you’re not a bot. This helps protect our community.", false).Kind);
    }

    [Fact]
    public void ボット判定は_cookie_なしならログインの設定へ_ありならログインし直しを案内する()
    {
        const string bot = "[youtube] aaaaaaaaaaa: Sign in to confirm you’re not a bot. Use --cookies-from-browser or --cookies for the authentication.";
        Assert.Contains("MediaShelf のブラウザ", YtDlpErrors.Classify(bot, usedCookies: false).Message);
        var withCookies = YtDlpErrors.Classify(bot, usedCookies: true);
        Assert.Equal(YtDlpFailureKind.Blocked, withCookies.Kind);
        Assert.Contains("ログインし直す", withCookies.Message);
    }

    [Fact]
    public void 見知らぬエラーはそのまま出す()
    {
        Assert.Equal("見知らぬエラー", YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: 見知らぬエラー", false).Message);
    }
}

public class UnreachableVideoTests
{
    [Fact]
    public void 削除済みだけarchive対象_非公開は対象外()
    {
        Assert.True(YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: Video unavailable. This video has been removed by the uploader", false).Deleted);
        Assert.True(YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: Video unavailable. This video is no longer available because the YouTube account associated with this video has been terminated.", false).Deleted);
        var priv = YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: Private video. Sign in if you've been granted access to this video", false);
        Assert.Equal(YtDlpFailureKind.Unavailable, priv.Kind);
        Assert.False(priv.Deleted);
        Assert.False(YtDlpErrors.Classify("[youtube] aaaaaaaaaaa: Video unavailable. It was blocked due to the claimed content by X.", false).Deleted);
    }

    [Fact]
    public void 同じページが繰り返し返ってきても重複して足さない()
    {
        var list = new List<PlaylistEntry>();
        var seen = new HashSet<(string, int?)>();
        PlaylistEntry[] page = [new("aaaaaaaaaaa", "A", 0, "public"), new("bbbbbbbbbbb", "B", 1, "public")];
        Assert.Equal(2, YouTubeClient.AddNew(page, list, seen));
        Assert.Equal(0, YouTubeClient.AddNew(page, list, seen));
        Assert.Equal(1, YouTubeClient.AddNew([new("aaaaaaaaaaa", "A", 2, "public")], list, seen)); // 同じ動画が別の位置にあるのは別の項目
        Assert.Equal(3, list.Count);
    }

    [Fact]
    public void 公開中の動画は_タイトルがDeleted_videoでも削除済みにしない()
    {
        var list = new List<PlaylistEntry>();
        YouTubeClient.ParsePage("""{"items":[{"snippet":{"title":"Deleted video","position":0,"resourceId":{"videoId":"v1"}},"status":{"privacyStatus":"public"}}]}""", list);
        Assert.Equal("public", list[0].Status);
    }
}
