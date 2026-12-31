namespace MediaShelf.Collecting.Tests;

public class BulkCollectTests
{
    [Theory]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/models/some-name/")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/members/12345/")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/artist/some%20name-all.html")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/group/circle-japanese.html?page=2")]
    [InlineData(Sources.Pawchive, "https://pawchive.pw/patreon/user/12345")]
    [InlineData(Sources.Pawchive, "https://pawchive.pw/fanbox/user/abc_def?o=50")]
    [InlineData(Sources.X, "https://x.com/someone")]
    public void UserPages(string source, string url) => Assert.True(BulkCollect.IsUserUrl(source, url));

    [Theory]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/video/123/title/")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/models/")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/galleries/123.html")]
    [InlineData(Sources.Hitomi, "https://hitomi.la/tag/female:big-all.html")]
    [InlineData(Sources.Pawchive, "https://pawchive.pw/patreon/user/12345/post/678")]
    [InlineData(Sources.X, "https://x.com/home")]
    [InlineData(Sources.YouTube, "https://www.youtube.com/@someone")]
    [InlineData(Sources.Rule34Video, "javascript:alert(1)")]
    public void NotUserPages(string source, string url) => Assert.False(BulkCollect.IsUserUrl(source, url));

    [Theory]
    [InlineData(Sources.Hitomi, "https://hitomi.la/artist/some%20name-all.html", "架空の作品の題", "some name")] // 見出しは作品の題
    [InlineData(Sources.Hitomi, "https://hitomi.la/group/circle-japanese.html?page=2", null, "circle")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/models/some-name/", " Some Name ", "Some Name")]
    [InlineData(Sources.Rule34Video, "https://rule34video.com/models/some-name/", "", "some name")]
    [InlineData(Sources.Pawchive, "https://pawchive.pw/fanbox/user/12345", null, "12345")]
    public void UserName_IsTheCreator_NotAWork(string source, string url, string? onPage, string expected) =>
        Assert.Equal(expected, BulkCollect.UserName(source, url, onPage));

    [Fact]
    public void ScriptEmbedsPatternsAsJsonStrings()
    {
        var s = BulkCollect.CollectScript(@"^(www\.)?hitomi\.la$", @"(?:^/(?:galleries|reader)/|-)(\d+)\.html$");
        Assert.Contains(@"new RegExp(""^(www\\.)?hitomi\\.la$"", 'i')", s);
        Assert.DoesNotContain("__HOST__", s);
        Assert.DoesNotContain("__ITEM__", s);
    }
}
