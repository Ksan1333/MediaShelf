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

    /// <summary>「作者で調べる」（2026-12-31 ユーザー希望）。同じ名前、言葉で始まる名前、言葉の入った名前の順。</summary>
    [Fact]
    public void 名前の一部から作者を探す()
    {
        var list = PawchiveCreators.Parse("""
            [{"id":"1","name":"大きな架空の作者","service":"patreon"},
             {"id":"2","name":"架空の作者 二人目","service":"patreon"},
             {"id":"3","name":"架空の 作者","public_id":"Kaku","service":"fanbox"},
             {"id":"4","name":"べつの人","public_id":"kakuyo","service":"fanbox"},
             {"id":"5","name":"","public_id":"kaku5","service":"fanbox"}]
            """);
        string[] Ids(string words, int limit = 10) => [.. list.Search(words, limit).Select(e => e.Id)];
        Assert.Equal(["3", "2", "1"], Ids("架空の作者"));
        Assert.Equal(["3", "2"], Ids("架空の作者", 2));
        Assert.Equal(["3", "4"], Ids(" KAKU ")); // サイトでの名前でも。名前のない人は出さない
        Assert.Equal(["4"], Ids("べつ")); // 2 文字でも探せる
        Assert.Empty(Ids("いない人"));
        Assert.Empty(Ids("  "));
        var only = list.Search("架空の作者", 1)[0];
        Assert.Equal("https://pawchive.pw/fanbox/user/3", only.Url);
        Assert.Equal((true, true, false, false), (only.IsNamed("架空の作者"), only.IsNamed("kaku"), only.IsNamed("架空"), only.IsNamed("")));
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

    /// <summary>2026-12-31 ユーザー指摘「作者を登録したときに、自動で関連サイトが登録されない」: 前は黙って飛ばしていた。</summary>
    [Fact]
    public void プロフィールのサイトがほかの作者に登録してあれば覚え_まとめるか別の人にすると消える()
    {
        using var db = new TestDb();
        var other = db.Store.SaveCreator(null, new("サンプル作者い", null, false, [], [A("https://fantia.jp/fanclubs/1")]));
        var id = db.Store.SaveCreator(null, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a")]));
        AccountRef[] profile = [A("https://fantia.jp/fanclubs/1"), A("https://sample-a.fanbox.cc/")];
        CreatorSummary Me() => db.Store.GetCreators().Single(c => c.Id == id);

        Assert.Equal([(other, "サンプル作者い")], db.Store.NoteElsewhere(id, profile).Select(t => (t.OwnerId, t.Owner)));
        Assert.Equal(["fantia.jp"], Me().Elsewhere.Select(t => new Uri(t.Account.Url).Host));
        Assert.True(db.Store.IsOthersAccount(id, profile[0]));
        Assert.False(db.Store.IsOthersAccount(id, profile[1]));
        var groups = CreatorReview.SameGroups(db.Store.GetCreators());
        Assert.Equal(groups[id], groups[other]); // 作者別の「同じ人かもしれない」にも出る

        // 別の人にすると、もう知らせず、相手が消えたあとも足さない
        db.Store.DismissElsewhere(id);
        Assert.Empty(Me().Elsewhere);
        Assert.Empty(db.Store.NoteElsewhere(id, profile));
        db.Store.DeleteCreator(other);
        Assert.Equal(["https://sample-a.fanbox.cc/"], db.Store.AddFoundCreatorAccounts(id, profile).Select(a => a.Url));
    }

    [Fact]
    public void ほかの作者とまとめると_同じ人かもの記録は出なくなる()
    {
        using var db = new TestDb();
        var other = db.Store.SaveCreator(null, new("サンプル作者い", null, false, [], [A("https://fantia.jp/fanclubs/1")]));
        var id = db.Store.SaveCreator(null, new("サンプル作者あ", null, false, [], [A("https://x.com/sample_a")]));
        db.Store.NoteElsewhere(id, [A("https://fantia.jp/fanclubs/1")]);
        db.Store.MergeCreators(other, id);
        Assert.Empty(db.Store.GetCreators().Single().Elsewhere);
        Assert.Equal(2, db.Store.GetCreators().Single().Accounts.Count);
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

/// <summary>X・pixiv のプロフィールをたどって、本人のほかのサイトを集める。ページは架空。</summary>
public class CreatorProfilesTests
{
    static AccountRef A(string url) => CreatorAccounts.Parse(url)!;

    static async Task<(List<string> Links, List<string> Read)> Read(Dictionary<string, string[]> pages, AccountRef[] start, params string[] others)
    {
        var read = new List<string>();
        var links = await CreatorProfiles.ReadAsync(start, a =>
        {
            read.Add(a.Url);
            return Task.FromResult<IReadOnlyList<string>>(pages.GetValueOrDefault(a.Url) ?? []);
        }, url => Task.FromResult(url == "https://t.co/gone" ? null : url == "https://t.co/fanbox" ? "https://sample-a.fanbox.cc/" : url), a => others.Contains(a.Url));
        return (links, read);
    }

    [Fact]
    public async Task X_がなくても_pixiv_のプロフィールから_載っている_X_へ続けて読む()
    {
        var (links, read) = await Read(new()
        {
            ["https://www.pixiv.net/users/9"] = ["https://x.com/sample_a", "https://sample-a.booth.pm/"],
            ["https://x.com/sample_a"] = ["https://t.co/fanbox", "https://t.co/gone", "https://www.pixiv.net/users/9"],
        }, [A("https://sample-a.example.com/"), A("https://www.pixiv.net/users/9")]);
        Assert.Equal(["https://www.pixiv.net/users/9", "https://x.com/sample_a"], read); // 同じプロフィールは 1 回だけ
        Assert.Equal(["https://x.com/sample_a", "https://sample-a.booth.pm/", "https://sample-a.fanbox.cc/", "https://www.pixiv.net/users/9"], links);
    }

    [Fact]
    public async Task ほかの作者のもの_ほかの人の名前_4つより先は読まない()
    {
        var x = "https://x.com/sample_a";
        var (_, others) = await Read(new() { [x] = ["https://www.pixiv.net/users/9", "https://x.com/friend#" + Uri.EscapeDataString("アイコンは @friend さん")] }, [A(x)], "https://www.pixiv.net/users/9");
        Assert.Equal([x], others);
        var (_, many) = await Read(new() { [x] = [.. Enumerable.Range(1, 9).Select(i => $"https://www.pixiv.net/users/{i}")] }, [A(x)]);
        Assert.Equal(CreatorProfiles.Limit, many.Count);
    }

    [Fact]
    public void Pixiv_のプロフィールから_アイコンとリンクを読む()
    {
        var (avatar, links) = Pixiv.ParseUser("""
            {"error":false,"body":{"userId":"9","name":"架空の作者","imageBig":"https://i.pximg.net/user-profile/img/2026/01/01/00/00/00/9_abc_170.jpg",
             "webpage":"https://sample-a.example.com/","social":{"twitter":{"url":"https://twitter.com/sample_a"},"instagram":{"url":"https://www.instagram.com/sample_a"}},
             "comment":"描いています。\nFANBOX（https://sample-a.fanbox.cc）\n参加した本：https://example.com/book/1"}}
            """);
        Assert.EndsWith("9_abc_170.jpg", avatar);
        Assert.Equal(["https://sample-a.example.com/", "https://twitter.com/sample_a", "https://www.instagram.com/sample_a", "https://sample-a.fanbox.cc"], links);
        // 何も書いていない人：social は空の配列、アイコンは共通の絵
        var (none, empty) = Pixiv.ParseUser("""{"error":false,"body":{"userId":"9","image":"https://s.pximg.net/common/images/no_profile.png","webpage":null,"social":[],"comment":""}}""");
        Assert.Null(none);
        Assert.Empty(empty);
    }
}
