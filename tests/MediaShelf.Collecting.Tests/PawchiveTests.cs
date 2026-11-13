namespace MediaShelf.Collecting.Tests;

public class PawchiveTests
{
    const string Id = "patreon.3295915.174460964";

    [Theory]
    [InlineData("https://pawchive.pw/patreon/user/3295915/post/174460964")]
    [InlineData("https://pawchive.pw/patreon/user/3295915/post/174460964/")]
    [InlineData("https://www.pawchive.pw/patreon/user/3295915/post/174460964?o=50")]
    public void 投稿ページのURLから作品IDを作る(string url)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var id));
        Assert.Equal(Sources.Pawchive, source);
        Assert.Equal(Id, id);
        Assert.True(Sources.IsValidId(Sources.Pawchive, id));
        Assert.Equal("https://pawchive.pw/patreon/user/3295915/post/174460964", Sources.CanonicalUrl(Sources.Pawchive, id));
    }

    [Theory]
    [InlineData("https://pawchive.pw/posts/popular")]
    [InlineData("https://pawchive.pw/patreon/user/3295915")]
    [InlineData("https://example.com/patreon/user/3295915/post/174460964")]
    public void 投稿以外のページは作品にしない(string url) => Assert.False(Sources.TryParseUrl(url, out _, out _));

    [Theory]
    [InlineData("patreon/3295915/174460964")]
    [InlineData("patreon.3295915")]
    [InlineData("patreon.../x.1")]
    public void 作品IDの形が違えば受け付けない(string id) => Assert.False(Sources.IsValidId(Sources.Pawchive, id));

    [Fact]
    public void APIのURL()
    {
        Assert.Equal("https://pawchive.pw/api/v1/patreon/user/3295915/post/174460964", Pawchive.PostApiUrl(Id));
        Assert.Equal("https://pawchive.pw/api/v1/patreon/user/3295915/profile", Pawchive.ProfileApiUrl(Id));
    }

    [Fact]
    public void 本体と添付を_日付タイトル番号の名前で並べ_同じファイルは1つにする()
    {
        const string json = """
        {"id":"174460964","user":"3295915","service":"patreon","title":"FRIEREN: FULL ANIMATION?",
         "published":"2026-11-05T14:00:14","added":"2026-11-05T15:00:00",
         "file":{"name":"Still001.png","node":2,"path":"/64/f1/aaa.png"},
         "attachments":[
           {"name":"Still001.png","node":2,"path":"/64/f1/aaa.png"},
           {"name":"video.MP4","node":3,"path":"/01/02/bbb.mp4"},
           {"name":"later.zip","deferred":true}
         ]}
        """;
        var post = Pawchive.ParsePost(json, Id);
        Assert.Equal("FRIEREN: FULL ANIMATION?", post.Title);
        Assert.Equal(new DateOnly(2026, 11, 5), post.Date);
        Assert.Equal(1, post.Deferred);
        Assert.Equal(["20261105-FRIEREN_ FULL ANIMATION__1.png", "20261105-FRIEREN_ FULL ANIMATION__2.mp4"], post.Files.Select(f => f.FileName));
        Assert.Equal("https://n2.pawchive.pw/data/64/f1/aaa.png?f=Still001.png", post.Files[0].Url);
        Assert.Equal("https://n3.pawchive.pw/data/01/02/bbb.mp4?f=video.MP4", post.Files[1].Url);
        Assert.Equal("https://img.pawchive.pw/thumbnail/data/64/f1/aaa.png", post.ThumbnailUrl);
    }

    [Fact]
    public void 一覧用の縮小画像だけの本体は保存せず_10件以上なら番号を2桁にする()
    {
        var atts = string.Join(",", Enumerable.Range(1, 10).Select(i => $$"""{"name":"p{{i}}.jpg","path":"/00/00/{{i}}.jpg"}"""));
        var json = $$"""
        {"title":"","published":null,"added":"2026-01-02T00:00:00",
         "file":{"name":"thumbnail.jpg","path":"/a1/4f/thumb.jpg","preview_only":true},
         "attachments":[{{atts}}]}
        """;
        var post = Pawchive.ParsePost(json, Id);
        Assert.Equal(10, post.Files.Count);
        Assert.Equal("20260102-174460964_01.jpg", post.Files[0].FileName);
        Assert.Equal("20260102-174460964_10.jpg", post.Files[9].FileName);
        // node がないファイルは file.pawchive.pw から（pawchive.pw/data は 404）
        Assert.Equal("https://file.pawchive.pw/data/00/00/1.jpg?f=p1.jpg", post.Files[0].Url);
        Assert.DoesNotContain(post.Files, f => f.Url.Contains("thumb.jpg"));
    }

    [Fact]
    public void node_がなく_server_があればその配信元から取る()
    {
        const string json = """
        {"title":"x","published":"2025-10-22T12:30:14",
         "file":{"name":"a.jpeg","path":"/112/f8/aaa.jpg","server":"https://n4.pawchive.pw"},
         "attachments":[{"name":"b.jpeg","path":"/180/97/bbb.jpg","server":"https://evil.example"}]}
        """;
        var post = Pawchive.ParsePost(json, Id);
        Assert.Equal("https://n4.pawchive.pw/data/112/f8/aaa.jpg?f=a.jpeg", post.Files[0].Url);
        // pawchive.pw の nN 以外の server は使わない
        Assert.Equal("https://file.pawchive.pw/data/180/97/bbb.jpg?f=b.jpeg", post.Files[1].Url);
    }

    [Fact]
    public void 元のファイルがないときは削除ではなくサイト側の問題と伝える()
    {
        var m = Pawchive.FileMissingMessage(3, 3, 0);
        Assert.Contains("3 件中 3 件", m);
        Assert.DoesNotContain("削除", m);
        Assert.DoesNotContain("取れた", m);
        // 2026-11-13: ないファイルは飛ばし、取れたものは保存したと伝える
        Assert.Contains("取れた2件は保存しました", Pawchive.FileMissingMessage(17, 19, 2));
    }

    [Fact]
    public void 不正なパスは使わない()
    {
        const string json = """{"title":"x","file":{"name":"a.png","path":"/../../etc/a.png"},"attachments":[{"name":"b","path":"https://evil.example/b"}]}""";
        Assert.Empty(Pawchive.ParsePost(json, Id).Files);
    }

    [Fact]
    public void 作者名のフォルダ_取れなければ作者ID()
    {
        Assert.Equal("Maplestar", Pawchive.ParseCreatorName("""{"id":"3295915","name":"Maplestar","service":"patreon"}"""));
        Assert.Equal("A_B", Pawchive.CreatorFolder("A/B", Id));
        Assert.Equal("3295915", Pawchive.CreatorFolder(null, Id));
    }
}
