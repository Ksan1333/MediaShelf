namespace MediaShelf.Collecting.Tests;

public class CreatorLinkTests
{
    [Theory]
    [InlineData("https://www.pixiv.net/users/123/artworks", CreatorAccounts.Pixiv, "123")]
    [InlineData("https://sample-a.fanbox.cc/posts/1", Sources.Web, "sample-a.fanbox.cc")]
    [InlineData("https://www.fanbox.cc/@Sample-A", Sources.Web, "sample-a.fanbox.cc")]
    [InlineData("https://www.patreon.com/SampleA/posts", Sources.Web, "patreon.com/samplea")]
    [InlineData("https://www.patreon.com/c/SampleA", Sources.Web, "patreon.com/samplea")]
    [InlineData("https://www.patreon.com/user?u=123&utm_source=x", Sources.Web, "patreon.com/user?u=123")]
    [InlineData("https://fantia.jp/fanclubs/42/posts", Sources.Web, "fantia.jp/fanclubs/42")]
    [InlineData("https://sample.booth.pm/items/1", Sources.Web, "sample.booth.pm")]
    [InlineData("https://skeb.jp/@sample", Sources.Web, "skeb.jp/@sample")]
    [InlineData("https://ci-en.dlsite.com/creator/77/article/1", Sources.Web, "ci-en.dlsite.com/creator/77")]
    [InlineData("https://www.youtube.com/@sample/videos", Sources.Web, "youtube.com/@sample")]
    [InlineData("https://bsky.app/profile/sample.bsky.social", Sources.Web, "bsky.app/profile/sample.bsky.social")]
    [InlineData("https://pawchive.pw/fanbox/user/9", Sources.Pawchive, "fanbox.9")]
    [InlineData("https://note.com/sample_note", Sources.Web, "note.com/sample_note")]
    public void 作者のページへのリンクをアカウントにする(string url, string source, string account)
    {
        var a = CreatorLinks.ToAccount(url);
        Assert.NotNull(a);
        Assert.Equal((source, account), (a.Source, a.AccountId));
    }

    [Theory]
    [InlineData("https://x.com/someone")] // X は知り合いへのリンクのことが多い
    [InlineData("https://www.pixiv.net/artworks/1")]
    [InlineData("https://www.amazon.co.jp/hz/wishlist/ls/ABC")]
    [InlineData("https://www.patreon.com/posts/123")]
    [InlineData("https://www.youtube.com/watch?v=abc")]
    [InlineData("https://booth.pm/ja/items/1")]
    [InlineData("javascript:alert(1)")]
    [InlineData("not a url")]
    public void 作者のページでないリンクは使わない(string url) => Assert.Null(CreatorLinks.ToAccount(url));

    [Theory]
    [InlineData("https://lit.link/sample", true)]
    [InlineData("https://linktr.ee/sample", true)]
    [InlineData("https://sample.carrd.co/", true)]
    [InlineData("https://www.pixiv.net/users/1", false)]
    public void リンク集を見分ける(string url, bool hub) => Assert.Equal(hub, CreatorLinks.IsLinkHub(url));

    [Theory]
    [InlineData("https://www.amazon.co.jp/hz/wishlist/ls/ABC", Sources.Web, "amazon.co.jp/hz/wishlist/ls/abc")]
    [InlineData("https://x.com/Sub_Account", Sources.X, "sub_account")]
    [InlineData("https://sample-a.fanbox.cc/posts/1", Sources.Web, "sample-a.fanbox.cc")]
    [InlineData("https://lit.link/sample", Sources.Web, "lit.link/sample")]
    public void Xのプロフィールのリンクは全部アカウントにする(string url, string source, string account)
    {
        var a = CreatorLinks.ToProfileAccount(url);
        Assert.NotNull(a);
        Assert.Equal((source, account), (a.Source, a.AccountId));
    }

    /// <summary>自己紹介の「@ユーザー名」は、本人の別のアカウントと書いてあるときだけ使う。</summary>
    [Theory]
    [InlineData("サブ垢→ @sub_account", true)]
    [InlineData("R18はこちら @sub_account", true)]
    [InlineData("日常 @sub_account", true)]
    [InlineData("sub: @sub_account", true)]
    [InlineData("アイコン @sub_account さん", false)]
    [InlineData("サークル「架空堂」相方 @sub_account", false)]
    [InlineData("@sub_account", false)]
    [InlineData("サブ垢 @other_one / アイコン @sub_account さん", false)] // どちらのことか分からなければ足さない
    [InlineData("header by @sub_account", false)]
    public void Xの自己紹介のほかの人は_本人のものと分かるときだけ足す(string line, bool own)
    {
        var account = CreatorLinks.ToProfileAccount("https://x.com/Sub_Account#" + Uri.EscapeDataString(line));
        Assert.Equal(own ? "sub_account" : null, account?.AccountId);
        Assert.True(account is null || account.Url == "https://x.com/Sub_Account");
    }

    [Theory]
    [InlineData("https://t.co/abc")]   // 元に戻せなかった短縮 URL
    [InlineData("https://x.gd/abc")]
    [InlineData("https://x.com/i/lists/1")]
    [InlineData("https://help.x.com/ja")]
    [InlineData(null)]
    public void Xのプロフィールでも使わないリンク(string? url) => Assert.Null(CreatorLinks.ToProfileAccount(url));

    [Fact]
    public void 短縮URLを見分ける()
    {
        Assert.True(CreatorLinks.IsShortened("https://t.co/abc"));
        Assert.True(CreatorLinks.IsShortened("http://x.gd/abc"));
        Assert.True(CreatorLinks.IsShortened("https://bit.ly/abc"));
        Assert.False(CreatorLinks.IsShortened("https://example.com/t.co"));
    }
}

public class PawchiveCreatorsTests
{
    const string Json = """
        [{"id":"111","name":"Sample Artist","public_id":"sampleartist","service":"patreon"},
         {"id":"222","name":"サンプル作者あ","public_id":"sample-a","service":"fanbox"},
         {"id":"333","name":"同じ名前","public_id":"x1","service":"fanbox"},
         {"id":"444","name":"同じ名前","public_id":"x2","service":"patreon"},
         {"id":"555","name":"Other","public_id":"handle_b","service":"patreon"},
         {"bad":true}]
        """;

    static AccountRef A(string url) => CreatorLinks.ToAccount(url) ?? CreatorAccounts.Parse(url)!;

    static List<string> Find(string name, params string[] urls) =>
        PawchiveCreators.Parse(Json).Find(name, urls.Select(A)).Select(a => a.Url).ToList();

    [Fact]
    public void 一覧を読む() => Assert.Equal(5, PawchiveCreators.Parse(Json).Count);

    [Fact]
    public void 作品の番号から作者の名前を引く()
    {
        var list = PawchiveCreators.Parse(Json);
        Assert.Equal("Sample Artist", list.NameOf("patreon.111.9001"));
        Assert.Equal("サンプル作者あ", list.NameOf("fanbox.222.9002"));
        Assert.Null(list.NameOf("fanbox.111.9001")); // サービスが違えば別の人
        Assert.Null(list.NameOf("9001"));
    }

    [Fact]
    public void pixivのIDはFANBOXのIDとして探す() =>
        Assert.Equal(["https://pawchive.pw/fanbox/user/222"], Find("別の名前", "https://www.pixiv.net/users/222"));

    [Fact]
    public void FANBOXとPatreonはpublic_idで探す()
    {
        Assert.Equal(["https://pawchive.pw/fanbox/user/222"], Find("別の名前", "https://sample-a.fanbox.cc/"));
        Assert.Equal(["https://pawchive.pw/patreon/user/111"], Find("別の名前", "https://www.patreon.com/SampleArtist"));
        Assert.Equal(["https://pawchive.pw/patreon/user/111"], Find("別の名前", "https://www.patreon.com/user?u=111"));
    }

    [Fact]
    public void 名前かXのユーザー名が同じ作者が1人だけなら使う()
    {
        Assert.Equal(["https://pawchive.pw/patreon/user/111"], Find("sample artist"));
        Assert.Equal(["https://pawchive.pw/patreon/user/555"], Find("別の名前", "https://x.com/Handle_B"));
        Assert.Empty(Find("同じ名前")); // 同じ名前が 2 人いる
        Assert.Empty(Find("ab"));      // 短すぎる名前
    }

    [Fact]
    public void すでに持っているアカウントは返さない() =>
        Assert.Empty(Find("サンプル作者あ", "https://pawchive.pw/fanbox/user/222"));
}

public class CreatorFoundAccountTests
{
    static AccountRef A(string url) => CreatorLinks.ToAccount(url) ?? CreatorAccounts.Parse(url)!;

    [Fact]
    public void 見つけたアカウントを最後に足し_ほかの作者のものと外したものは足さない()
    {
        using var db = new TestDb();
        var other = db.Store.SaveCreator(null, new("サンプル作者い", null, false, [], [A("https://fantia.jp/fanclubs/1")]));
        var id = db.Store.SaveCreator(null, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a"), A("https://www.pixiv.net/users/9")]));
        Assert.False(db.Store.GetCreators().Single(c => c.Id == id).LinksChecked);

        // 利用者が pixiv を外した
        db.Store.SaveCreator(id, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a")]));
        var added = db.Store.AddFoundCreatorAccounts(id, [A("https://www.pixiv.net/users/9"), A("https://fantia.jp/fanclubs/1"),
            A("https://sample-a.fanbox.cc/"), A("https://x.com/sample_a")]);
        Assert.Equal(["https://sample-a.fanbox.cc/"], added.Select(a => a.Url));
        Assert.Equal(["x.com", "sample-a.fanbox.cc"], db.Store.GetCreators().Single(c => c.Id == id).Accounts.Select(a => new Uri(a.Url).Host));

        // 外したアカウントでも、利用者が自分で足し直せば、また外したときまで覚えない
        db.Store.SaveCreator(id, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a"), A("https://www.pixiv.net/users/9")]));
        Assert.Equal(2, db.Store.GetCreators().Single(c => c.Id == id).Accounts.Count);
        Assert.Single(db.Store.GetCreators().Single(c => c.Id == other).Accounts);
    }

    [Fact]
    public void 調べた記録はアカウントを変えたら消える()
    {
        using var db = new TestDb();
        var id = db.Store.SaveCreator(null, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a")]));
        db.Store.MarkCreatorLinksChecked(id);
        Assert.True(db.Store.GetCreators().Single().LinksChecked);
        db.Store.AddFoundCreatorAccounts(id, [A("https://sample-a.fanbox.cc/")]);
        Assert.True(db.Store.GetCreators().Single().LinksChecked); // 自動で足したときは調べ直さない
        db.Store.SaveCreator(id, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a")]));
        Assert.False(db.Store.GetCreators().Single().LinksChecked);
    }
}
