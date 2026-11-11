namespace MediaShelf.Collecting.Tests;

public class XDownloadTests
{
    [Theory]
    [InlineData("https://x.com/FoxNews/status/2045193742517141762")]
    [InlineData("https://twitter.com/FoxNews/status/2045193742517141762?s=20")]
    [InlineData("https://mobile.twitter.com/FoxNews/status/2045193742517141762")]
    [InlineData("https://x.com/FoxNews/status/2045193742517141762/video/1")]
    [InlineData("https://x.com/i/status/2045193742517141762")]
    [InlineData("https://x.com/i/web/status/2045193742517141762")]
    public void 投稿のURLから投稿IDを取る(string url)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var id));
        Assert.Equal(Sources.X, source);
        Assert.Equal("2045193742517141762", id);
        Assert.Equal("https://x.com/i/status/2045193742517141762", Sources.CanonicalUrl(Sources.X, id));
    }

    [Theory]
    [InlineData("https://x.com/home")]
    [InlineData("https://x.com/FoxNews")]
    [InlineData("https://x.com/FoxNews/status/abc")]
    [InlineData("https://example.com/FoxNews/status/2045193742517141762")]
    public void 投稿以外は作品にしない(string url) => Assert.False(Sources.TryParseUrl(url, out _, out _));

    [Fact]
    public void ユーザー名のフォルダに日付と投稿IDで保存し_複数の動画には番号を付ける()
    {
        var args = XDownload.BuildArguments("123", @"D:\保存\x", @"C:\t\ffmpeg.exe", @"C:\d\c.txt");
        Assert.Equal(@"D:\保存\x", args[args.IndexOf("-P") + 1]);
        Assert.Equal("%(uploader,uploader_id|unknown)s/%(upload_date|00000000)s-123%(playlist_index&_{}|)s.%(ext)s", args[args.IndexOf("-o") + 1]);
        Assert.Equal(@"C:\d\c.txt", args[args.IndexOf("--cookies") + 1]);
        Assert.Equal("https://x.com/i/status/123", args[^1]);
        Assert.DoesNotContain("--cookies", XDownload.BuildArguments("123", @"D:\x", null, null));
    }

    [Fact]
    public void cookieをNetscape形式にする_壊れる値は入れない()
    {
        var text = XDownload.ToNetscape(
        [
            new(".x.com", "/", true, true, 1800000000, "auth_token", "abc"),
            new("x.com", "", false, false, 0, "lang", "ja"),
            new(".x.com", "/", true, false, 0, "bad", "a\tb"),
        ]);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("# Netscape HTTP Cookie File", lines[0]);
        Assert.Equal("#HttpOnly_.x.com\tTRUE\t/\tTRUE\t1800000000\tauth_token\tabc", lines[1]);
        Assert.Equal("x.com\tFALSE\t/\tFALSE\t0\tlang\tja", lines[2]);
        Assert.Equal(3, lines.Length);
    }

    [Fact]
    public void ログイン済みかはauth_tokenで判断する()
    {
        Assert.True(XDownload.IsLoggedIn([new(".x.com", "/", true, true, 0, "auth_token", "abc")]));
        Assert.False(XDownload.IsLoggedIn([new(".x.com", "/", true, true, 0, "guest_id", "v1")]));
    }

    [Theory]
    [InlineData("[twitter] 2105726669482836061: No video could be found in this tweet", false, YtDlpFailureKind.Unavailable)]
    [InlineData("[twitter] 1: NSFW tweet requires authentication. Use --cookies", false, YtDlpFailureKind.LoginRequired)]
    [InlineData("[twitter] 1: Requested tweet is unavailable", true, YtDlpFailureKind.Unavailable)]
    [InlineData("[twitter] 1: Requested tweet is unavailable", false, YtDlpFailureKind.LoginRequired)]
    [InlineData("HTTP Error 429: Too Many Requests", true, YtDlpFailureKind.Blocked)]
    [InlineData("something odd", true, YtDlpFailureKind.Other)]
    public void エラーの種類(string error, bool loggedIn, YtDlpFailureKind kind) =>
        Assert.Equal(kind, XDownload.Classify(error, loggedIn).Kind);
}
