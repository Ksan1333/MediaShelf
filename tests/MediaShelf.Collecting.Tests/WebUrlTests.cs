namespace MediaShelf.Collecting.Tests;

public class WebUrlTests
{
    [Theory]
    [InlineData(" https://example.com/v/1 ", true)]
    [InlineData("http://example.com", true)]
    [InlineData("ftp://example.com/a", false)]
    [InlineData("example.com/v/1", false)]
    [InlineData("", false)]
    public void WebのURLか(string text, bool ok) => Assert.Equal(ok, WebUrl.IsValidUrl(text, out _));

    [Theory]
    [InlineData("https://www.example.com/a", "https://cdn.example.com/b", true)]
    [InlineData("https://example.com/a", "https://ads.other.net/b", false)]
    public void 同じサイトか(string a, string b, bool same) => Assert.Equal(same, WebUrl.IsSameSite(b, a));
}
