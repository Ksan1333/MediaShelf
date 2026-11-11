using System.Text;

namespace MediaShelf.Collecting.Tests;

public class ParserTests
{
    [Theory]
    [InlineData("https://rule34video.com/video/3912345/some-title/", "rule34video", "3912345")]
    [InlineData("https://www.rule34video.com/videos/42/", "rule34video", "42")]
    [InlineData("https://hitomi.la/galleries/1906940.html", "hitomi", "1906940")]
    [InlineData("https://hitomi.la/doujinshi/some-title-japanese-1906940.html", "hitomi", "1906940")]
    [InlineData("https://hitomi.la/reader/1906940.html#3", "hitomi", "1906940")]
    public void 作品URLから提供元とIDを取り出す(string url, string source, string id)
    {
        Assert.True(Sources.TryParseUrl(url, out var s, out var i));
        Assert.Equal((source, id), (s, i));
    }

    [Theory]
    [InlineData("https://rule34video.com/")]
    [InlineData("https://rule34video.com/latest-updates/")]
    [InlineData("https://hitomi.la/index-japanese.html")]
    [InlineData("https://example.com/video/1/")]
    [InlineData("ftp://rule34video.com/video/1/")]
    [InlineData("rule34video.com/video/1/")]
    public void 個別ページ以外は認識しない(string url) => Assert.False(Sources.TryParseUrl(url, out _, out _));

    [Fact]
    public void URL貼り付けは認識できない行を行番号つきで返す()
    {
        var r = CandidateParser.ParseUrls("https://rule34video.com/video/1/a/\r\n\r\nhttps://example.com/\r\nhttps://hitomi.la/galleries/2.html");
        Assert.Equal(["1", "2"], r.Items.Select(i => i.ExternalId));
        Assert.Equal(3, Assert.Single(r.Errors).Line);
    }

    [Fact]
    public void CSVは引用符_日本語見出し_長さ表記を読み_不正な値は行ごとにエラーにする()
    {
        var csv = "提供元,作品ID,タイトル,閲覧数,評価,長さ\r\n" +
                  "rule34video,10,\"カンマ, と \"\"引用符\"\"\",\"1,200\",85%,1:02:03\r\n" +
                  "hitomi,11,\"改行\nあり\",,,\r\n" +
                  "rule34video,12,x,abc,,\r\n" +
                  "unknown,13,x,,,\r\n";
        var r = CandidateParser.ParseCsv(csv);
        Assert.Equal(2, r.Items.Count);
        var first = r.Items[0];
        Assert.Equal("カンマ, と \"引用符\"", first.Title);
        Assert.Equal(1200, first.Views);
        Assert.Equal(85, first.Rating);
        Assert.Equal(3723, first.DurationSeconds);
        Assert.Equal("改行\nあり", r.Items[1].Title);
        Assert.Null(r.Items[1].Views);
        Assert.Equal([5, 6], r.Errors.Select(e => e.Line)); // 改行入りの行のぶん行番号がずれる
    }

    [Fact]
    public void 必須列がないCSVは取り込まない()
    {
        var r = CandidateParser.ParseCsv("title,views\r\nx,1\r\n");
        Assert.Empty(r.Items);
        Assert.Single(r.Errors);
    }

    [Fact]
    public void ひな形CSVはそのまま読める()
    {
        var r = CandidateParser.ParseCsv(CandidateParser.CsvTemplate);
        Assert.Empty(r.Errors);
        Assert.Equal(2, r.Items.Count);
    }

    [Fact]
    public void ShiftJISのCSVも読める()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(932).GetBytes("url,タイトル\r\nhttps://hitomi.la/galleries/1.html,日本語\r\n");
        var r = CandidateParser.ParseCsv(CandidateParser.DecodeText(bytes));
        Assert.Equal("日本語", Assert.Single(r.Items).Title);
    }

    [Theory]
    [InlineData("754", 754)]
    [InlineData("12:34", 754)]
    [InlineData("1:00:00", 3600)]
    public void 長さの表記(string text, int seconds) => Assert.Equal(seconds, CandidateParser.ParseDuration(text));
}
