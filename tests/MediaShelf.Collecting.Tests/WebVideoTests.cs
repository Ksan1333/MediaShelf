namespace MediaShelf.Collecting.Tests;

public class WebVideoTests
{
    [Fact]
    public void URLごとに同じIDになる()
    {
        var id = WebVideo.IdFor("https://example.com/v/1");
        Assert.True(WebVideo.IsValidId(id));
        Assert.True(Sources.IsValidId(Sources.Web, id));
        Assert.Equal(id, WebVideo.IdFor("https://example.com/v/1#t=30"));
        Assert.NotEqual(id, WebVideo.IdFor("https://example.com/v/2"));
    }

    [Theory]
    [InlineData(" https://example.com/v/1 ", true)]
    [InlineData("http://example.com", true)]
    [InlineData("ftp://example.com/a", false)]
    [InlineData("example.com/v/1", false)]
    [InlineData("", false)]
    public void 保存できるURLか(string text, bool ok) => Assert.Equal(ok, WebVideo.IsValidUrl(text, out _));

    [Fact]
    public void ytdlpに保存先と名前を渡す()
    {
        var args = WebVideo.BuildArguments("https://example.com/v/1", "0123456789abcdef", @"D:\save\web", "ffmpeg.exe", null);
        Assert.Equal(@"D:\save\web", args[args.IndexOf("-P") + 1]);
        Assert.Equal("%(title).150B [web-0123456789abcdef].%(ext)s", args[args.IndexOf("-o") + 1]);
        Assert.DoesNotContain("--cookies", args);
        Assert.Equal("https://example.com/v/1", args[^1]);
        Assert.Equal(Path.Combine(@"D:\save", "web"), FileNames.SiteFolder(@"D:\save", Sources.Web));
    }

    [Theory]
    [InlineData("https://www.example.com/a", "https://cdn.example.com/b", true)]
    [InlineData("https://example.com/a", "https://ads.other.net/b", false)]
    public void 同じサイトか(string a, string b, bool same) => Assert.Equal(same, StreamCapture.IsSameSite(b, a));

}

public class StreamCaptureAdTests
{
    [Theory]
    [InlineData("https://r.trackwilltrk.com/s1/24e4507c?externalId=1", true)]
    [InlineData("https://cdn.storagexhd.com/files/21256/300x250.html?targetUrl=x", true)]
    [InlineData("https://ads.example.com/frame", true)]
    [InlineData("https://turbovidhls.com/t/abc123", false)]
    [InlineData("https://emturbovid.com/e/xyz", false)]
    [InlineData(null, false)]
    public void 広告の枠を見分ける(string? referer, bool ad) => Assert.Equal(ad, StreamCapture.IsLikelyAd(referer));

    [Fact]
    public void 生配信は保存しない()
    {
        var args = StreamCapture.BuildArguments(new("https://cdn.example/a.m3u8", StreamKind.Hls, null), @"D:\a\b.mp4", "ffmpeg.exe", null, null);
        Assert.Equal("!is_live", args[args.IndexOf("--match-filter") + 1]);
    }
}

public class HlsPlaylistTests
{
    [Fact]
    public void 録画済みと生配信と画質一覧を見分ける()
    {
        Assert.Equal(HlsType.Vod, HlsPlaylist.Inspect("#EXTM3U\n#EXTINF:4,\na.ts\n#EXT-X-ENDLIST\n"));
        Assert.Equal(HlsType.Vod, HlsPlaylist.Inspect("#EXTM3U\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXTINF:4,\na.ts\n"));
        Assert.Equal(HlsType.Live, HlsPlaylist.Inspect("#EXTM3U\n#EXT-X-MEDIA-SEQUENCE:991\n#EXTINF:2,\na.ts\n#EXTINF:2,\nb.ts\n"));
        Assert.Equal(HlsType.Master, HlsPlaylist.Inspect("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n720/index.m3u8\n"));
        Assert.Equal(HlsType.Unknown, HlsPlaylist.Inspect("<html>"));
    }

    [Fact]
    public void 画質一覧の最初の画質のURL()
    {
        var text = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1\n720/index.m3u8?t=1\n#EXT-X-STREAM-INF:BANDWIDTH=2\nhttps://x.example/1080.m3u8\n";
        Assert.Equal("https://cdn.example/hls/abc/720/index.m3u8?t=1", HlsPlaylist.FirstVariant(text, "https://cdn.example/hls/abc/master.m3u8"));
    }
}

public class PlayerPageTests
{
    [Theory]
    [InlineData("https://streamtape.com/e/vL9xLmgDyeu4vDv/mdyd-742-2.mp4", true)]
    [InlineData("https://dood.so/e/sj7ie0a743yt0m0d7ujei6ckgvo3t9th", true)]
    [InlineData("https://www.google.com/recaptcha/api2/anchor", false)]
    [InlineData("https://imasdk.googleapis.com/js/core/bridge3.797.1_en.html", false)]
    [InlineData("https://a.magsrv.com/iframe.php", false)]
    [InlineData("https://creative.greentrafsa.com/widgets/v4/Universal", false)]
    [InlineData("https://go.mayzaent.com/smartpop/d3b4", false)]
    public void プレーヤーのページを見分ける(string url, bool player) => Assert.Equal(player, StreamCapture.IsPlayerCandidate(url));
}
