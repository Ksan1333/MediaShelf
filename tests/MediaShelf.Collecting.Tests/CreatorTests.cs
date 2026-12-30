namespace MediaShelf.Collecting.Tests;

public class CreatorAccountTests
{
    [Theory]
    [InlineData("https://x.com/Some_User", Sources.X, "some_user", "https://x.com/Some_User")]
    [InlineData("twitter.com/some_user/media", Sources.X, "some_user", "https://x.com/some_user")]
    [InlineData("https://x.com/some_user/status/123", Sources.X, "some_user", "https://x.com/some_user")]
    [InlineData("https://www.pixiv.net/users/123456", CreatorAccounts.Pixiv, "123456", "https://www.pixiv.net/users/123456")]
    [InlineData("https://www.pixiv.net/en/users/123456/artworks", CreatorAccounts.Pixiv, "123456", "https://www.pixiv.net/users/123456")]
    [InlineData("https://www.pixiv.net/member.php?id=99", CreatorAccounts.Pixiv, "99", "https://www.pixiv.net/users/99")]
    [InlineData("https://www.dmm.co.jp/digital/videoa/-/list/=/article=actress/id=1012345/", CreatorAccounts.Fanza, "actress.1012345", null)]
    [InlineData("https://video.dmm.co.jp/av/list/?actress=1012345", CreatorAccounts.Fanza, "actress.1012345", null)]
    [InlineData("https://pawchive.pw/patreon/user/12345", Sources.Pawchive, "patreon.12345", "https://pawchive.pw/patreon/user/12345")]
    [InlineData("https://pawchive.pw/fanbox/user/abc/post/9", Sources.Pawchive, "fanbox.abc", "https://pawchive.pw/fanbox/user/abc")]
    [InlineData("https://rule34video.com/models/Some-Name/", Sources.Rule34Video, "models/some-name", "https://rule34video.com/models/some-name/")]
    [InlineData("https://rule34video.com/members/123", Sources.Rule34Video, "members/123", "https://rule34video.com/members/123/")]
    [InlineData("https://hitomi.la/artist/some%20name-japanese.html", Sources.Hitomi, "artist/some%20name", "https://hitomi.la/artist/some%20name-japanese.html")]
    [InlineData("https://hitomi.la/group/a-b-all.html", Sources.Hitomi, "group/a-b", "https://hitomi.la/group/a-b-japanese.html")] // 2026-11-22: いつも日本語の一覧
    public void 対応サイトの作者ページを見分ける(string url, string source, string account, string? canonical)
    {
        var a = CreatorAccounts.Parse(url);
        Assert.NotNull(a);
        Assert.Equal((source, account), (a.Source, a.AccountId));
        if (canonical != null) Assert.Equal(canonical, a.Url);
    }

    [Fact]
    public void 対応していないページはWebとして_wwwと末尾のスラッシュと大小を無視して見分ける()
    {
        var a = CreatorAccounts.Parse("https://www.Example.com/Creator/abc/#top")!;
        var b = CreatorAccounts.Parse("example.com/creator/abc")!;
        Assert.Equal(Sources.Web, a.Source);
        Assert.Equal(a.AccountId, b.AccountId);
        // X の機能のページはユーザーではない
        Assert.Equal(Sources.Web, CreatorAccounts.Parse("https://x.com/home")!.Source);
    }

    [Theory]
    [InlineData("")]
    [InlineData("名前だけ")]
    [InlineData("ftp://example.com/a")]
    [InlineData("https://a b.com/")]
    public void URLでなければ受け付けない(string text) => Assert.Null(CreatorAccounts.Parse(text));

    [Theory]
    [InlineData(Sources.Pawchive, "patreon.123.456", null, "patreon.123")]
    [InlineData(Sources.X, "789", "https://x.com/Some_User/status/789", "some_user")]
    [InlineData(Sources.X, "789", "https://x.com/i/status/789", null)]
    [InlineData(Sources.Rule34Video, "1", "https://rule34video.com/video/1/", null)]
    public void 作品のIDやURLから投稿者が分かる(string source, string id, string? url, string? expected) =>
        Assert.Equal(expected, CreatorAccounts.AccountOfItem(source, id, url));

    [Theory]
    [InlineData("表示名 (@some_user) / X", "表示名")]
    [InlineData("表示名 - pixiv", "表示名")]
    [InlineData("", "some_user")]
    public void タイトルから名前の候補を作る(string title, string expected) =>
        Assert.Equal(expected, CreatorAccounts.GuessName(title, CreatorAccounts.Parse("https://x.com/some_user")!));
}

public class CreatorStoreTests
{
    static AccountRef A(string url) => CreatorAccounts.Parse(url)!;

    [Fact]
    public void 登録したアカウントの作品は_作者を登録する前に保存したものもつながる()
    {
        using var db = new TestDb();
        // 作者を登録する前に、Pawchive と X の作品を保存しておく
        db.Store.RecordSaved(Sources.Pawchive, "patreon.111.1", "https://pawchive.pw/patreon/user/111/post/1", "投稿1", @"C:\a.png");
        db.Store.RecordSaved(Sources.X, "500", "https://x.com/creator_a/status/500", "ポスト", @"C:\b.mp4");
        db.Store.RecordSaved(Sources.X, "501", "https://x.com/someone_else/status/501", "別の人", @"C:\c.mp4");
        // rule34video は作者ページで見つけた作品として記録（未保存）
        db.Store.RecordItemAccounts(Sources.Rule34Video, [("42", "models/a", "動画42", "https://rule34video.com/video/42/", null)]);

        var id = db.Store.SaveCreator(null, new("作者A", null, false, ["tag1", "#tag2", "tag1"],
            [A("https://pawchive.pw/patreon/user/111"), A("https://x.com/Creator_A"), A("https://rule34video.com/models/a/"), A("https://www.pixiv.net/users/1")]));

        var works = db.Store.GetCreatorWorks(id);
        // 別の人の投稿（501）は入らない。保存済みが先、見つけただけの作品が後
        Assert.Equal(["42", "500", "patreon.111.1"], works.Select(w => w.ExternalId).Order().ToList());
        Assert.Equal("42", works[^1].ExternalId);
        Assert.Equal(2, works.Count(w => w.Saved));
        Assert.False(works.Single(w => w.ExternalId == "42").Saved);
        Assert.Equal("動画42", works.Single(w => w.ExternalId == "42").Title);

        var summary = db.Store.GetCreators().Single();
        Assert.Equal((2, 3), (summary.SavedCount, summary.KnownCount));
        Assert.Equal(["tag1", "tag2"], summary.Tags);
        Assert.Equal(4, summary.Accounts.Count);
        Assert.Equal((id, "作者A"), db.Store.FindCreatorByAccount(Sources.X, "creator_a"));
    }

    /// <summary>2026-11-13 ユーザー希望「アーティストを統合できるようにしたい。（アーティストの紐づけも統合。）」</summary>
    [Fact]
    public void 作者を統合すると_アカウントとつながる作品とタグが移り_元の登録は消える()
    {
        using var db = new TestDb();
        db.Store.RecordSaved(Sources.X, "500", "https://x.com/creator_b/status/500", "ポスト", @"C:\b.mp4");
        var into = db.Store.SaveCreator(null, new("架空の作者A", "メモA", false, ["tagA"], [A("https://www.pixiv.net/users/1")]));
        var from = db.Store.SaveCreator(null, new("架空の作者A（別名）", "メモB", true, ["tagB", "tagA"], [A("https://x.com/creator_b"), A("https://www.pixiv.net/users/2")], Adult: true));

        db.Store.RecordCreatorViewed(from);

        db.Store.MergeCreators(from, into);

        var c = Assert.Single(db.Store.GetCreators());
        Assert.Equal((into, "架空の作者A"), (c.Id, c.Name));
        Assert.Equal(["https://www.pixiv.net/users/1", "https://x.com/creator_b", "https://www.pixiv.net/users/2"], c.Accounts.Select(a => a.Url));
        Assert.Equal(["tagA", "tagB"], c.Tags.Order());
        Assert.True(c.Favorite && c.Adult);
        Assert.Equal("メモA\nメモB", c.Memo);
        Assert.NotNull(c.ViewedAt); // 見た日時は、新しいほう
        Assert.Equal(1, c.SavedCount); // 移したアカウントの作品もつながる
        Assert.Equal((into, "架空の作者A"), db.Store.FindCreatorByAccount(Sources.X, "creator_b"));
        Assert.Throws<ArgumentException>(() => db.Store.MergeCreators(into, into));
    }

    [Fact]
    public void 同じアカウントをほかの作者に登録できない_自分の編集ではそのまま使える()
    {
        using var db = new TestDb();
        var a = db.Store.SaveCreator(null, new("作者A", null, false, [], [A("https://x.com/same")]));
        var ex = Assert.Throws<AccountTakenException>(() =>
            db.Store.SaveCreator(null, new("作者B", null, false, [], [A("https://twitter.com/SAME")])));
        Assert.Equal("作者A", ex.Owner);
        Assert.Single(db.Store.GetCreators()); // 途中まで登録されたりしない

        db.Store.SaveCreator(a, new("作者A（改名）", "メモ", true, ["x"], [A("https://x.com/same"), A("https://www.pixiv.net/users/5")]));
        var s = db.Store.GetCreators().Single();
        Assert.Equal(("作者A（改名）", "メモ", true, 2), (s.Name, s.Memo, s.Favorite, s.Accounts.Count));
    }

    [Fact]
    public void ほかの作者のアカウントは_移して登録するか_その作者に足せる()
    {
        using var db = new TestDb();
        var a = db.Store.SaveCreator(null, new("作者A", "メモA", true, ["絵"], [A("https://x.com/main"), A("https://x.com/moved")]));
        var draft = new CreatorDraft("作者B", "メモB", false, ["絵", "本"], [A("https://x.com/moved"), A("https://www.pixiv.net/users/5")], Circles: ["工房"], Aliases: ["別の名前"]);
        Assert.Equal([("moved", a, "作者A")], db.Store.TakenAccounts(draft.Accounts).Select(t => (t.Account.AccountId, t.OwnerId, t.Owner)));

        // 移して登録
        var b = db.Store.SaveCreator(null, draft, take: true);
        Assert.Equal(["main"], db.Store.GetCreators().Single(c => c.Id == a).Accounts.Select(x => x.AccountId));
        Assert.Equal(["moved", "5"], db.Store.GetCreators().Single(c => c.Id == b).Accounts.Select(x => x.AccountId));
        Assert.Empty(db.Store.AddFoundCreatorAccounts(a, [A("https://x.com/moved")])); // 外した人には、リンクから足し直さない

        // 前からの作者に足す：名前とお気に入りはそのまま、違う名前は別名義に
        db.Store.DeleteCreator(b);
        db.Store.JoinCreator(a, draft);
        var joined = db.Store.GetCreators().Single();
        Assert.Equal(("作者A", "メモA\nメモB", true), (joined.Name, joined.Memo, joined.Favorite));
        Assert.Equal(["main", "moved", "5"], joined.Accounts.Select(x => x.AccountId));
        Assert.Equal(["本", "絵"], joined.Tags.Order(StringComparer.Ordinal));
        Assert.Equal(["工房"], joined.Circles);
        Assert.Equal(["作者B", "別の名前"], joined.Aliases);
    }

    [Fact]
    public void 作者を消してもアカウントとタグだけが消え_保存の記録は残る()
    {
        using var db = new TestDb();
        db.Store.RecordSaved(Sources.Pawchive, "patreon.1.2", null, "t", @"C:\x.png");
        var id = db.Store.SaveCreator(null, new("作者", null, false, ["t"], [A("https://pawchive.pw/patreon/user/1")]));
        db.Store.DeleteCreator(id);

        Assert.Empty(db.Store.GetCreators());
        Assert.Empty(db.Store.GetCreatorTags());
        Assert.Null(db.Store.FindCreatorByAccount(Sources.Pawchive, "patreon.1"));
        Assert.True(db.Store.GetItem(Sources.Pawchive, "patreon.1.2")!.Saved);
        // 同じアカウントで登録し直せば、作品もまたつながる
        var again = db.Store.SaveCreator(null, new("作者", null, false, [], [A("https://pawchive.pw/patreon/user/1")]));
        Assert.Single(db.Store.GetCreatorWorks(again));
    }

    [Fact]
    public void お気に入りが先で_名前の順に並ぶ()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new("b", null, false, [], []));
        var c = db.Store.SaveCreator(null, new("c", null, false, [], []));
        db.Store.SaveCreator(null, new("A", null, false, [], []));
        db.Store.SetCreatorFavorite(c, true);
        Assert.Equal(["c", "A", "b"], db.Store.GetCreators().Select(x => x.Name));
    }

    [Fact]
    public void R18かどうかを保存して読み直せる()
    {
        using var db = new TestDb();
        var id = db.Store.SaveCreator(null, new("作者A", null, false, [], [], Adult: true));
        var other = db.Store.SaveCreator(null, new("作者B", null, false, [], []));
        var list = db.Store.GetCreators();
        Assert.True(list.Single(c => c.Id == id).Adult);
        Assert.False(list.Single(c => c.Id == other).Adult);

        db.Store.SaveCreator(id, new("作者A", null, false, [], [], Adult: false));
        Assert.False(db.Store.GetCreators().Single(c => c.Id == id).Adult);
    }

    [Fact]
    public void R18の列がない前の版のデータベースにも列を足す()
    {
        var dir = Path.Combine(Path.GetTempPath(), "MediaPickTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "old.db");
        try
        {
            using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE creator(id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL, kind TEXT, memo TEXT,
                        favorite INTEGER NOT NULL DEFAULT 0, created_at TEXT NOT NULL, updated_at TEXT NOT NULL);
                    INSERT INTO creator(name, created_at, updated_at) VALUES('前からいる作者', '2026-11-01T00:00:00Z', '2026-11-01T00:00:00Z');
                    """;
                cmd.ExecuteNonQuery();
            }
            var store = new Store(path);
            var c1 = Assert.Single(store.GetCreators());
            Assert.Equal("前からいる作者", c1.Name);
            Assert.False(c1.Adult);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void アイコンを取りに行ったら記録し_アカウントを変えたら取り直す()
    {
        using var db = new TestDb();
        var x = A("https://x.com/sample_a");
        var id = db.Store.SaveCreator(null, new("作者A", null, false, [], [x]));
        Assert.False(db.Store.GetCreators().Single().AvatarChecked);

        db.Store.MarkCreatorAvatarChecked(id);
        Assert.True(db.Store.GetCreators().Single().AvatarChecked);

        // メモだけの編集では取り直さない
        db.Store.SaveCreator(id, new("作者A", "メモ", false, [], [x]));
        Assert.True(db.Store.GetCreators().Single().AvatarChecked);

        // 一番上のアカウントが変わったら取り直す
        db.Store.SaveCreator(id, new("作者A", "メモ", false, [], [A("https://www.pixiv.net/users/1"), x]));
        Assert.False(db.Store.GetCreators().Single().AvatarChecked);

        db.Store.MarkCreatorAvatarChecked(id);
        db.Store.ResetCreatorAvatar(id);
        Assert.False(db.Store.GetCreators().Single().AvatarChecked);
    }

    [Fact]
    public void 作者ページで見つけた作品のサムネイルを覚えて作品欄に出す()
    {
        using var db = new TestDb();
        var id = db.Store.SaveCreator(null, new("作者A", null, false, [], [A("https://rule34video.com/models/a/")]));
        db.Store.RecordItemAccounts(Sources.Rule34Video, [
            ("1", "models/a", "動画1", "https://rule34video.com/video/1/", "https://img.example/1.jpg"),
            ("2", "models/a", "動画2", "https://rule34video.com/video/2/", "javascript:alert(1)"),
        ]);
        // あとから見たときにサムネイルが分からなくても、前のものを残す
        db.Store.RecordItemAccounts(Sources.Rule34Video, [("1", "models/a", null, null, null)]);
        var works = db.Store.GetCreatorWorks(id).ToDictionary(w => w.ExternalId);
        Assert.Equal("https://img.example/1.jpg", works["1"].Thumb);
        Assert.Null(works["2"].Thumb);
    }

    [Fact]
    public void タグは空白やカンマで区切り_重複と先頭のシャープを除く() =>
        Assert.Equal(["イラスト", "3D", "動画"], Store.SplitTags("イラスト, 3D　#動画、イラスト"));
}

public class CreatorSearchTests
{
    [Fact]
    public void 全年齢の作者は成人向けのサイトを出さず_Googleは主要なサイトにしぼる()
    {
        var links = CreatorSearch.Links("作者 A", adult: false);
        Assert.DoesNotContain(links, l => l.Adult);
        Assert.DoesNotContain(links, l => l.Url.Contains("dmm.co.jp") || l.Url.Contains("hitomi.la"));
        Assert.StartsWith("Google", links[0].Label);
        var q = Uri.UnescapeDataString(links[0].Url[(links[0].Url.IndexOf("q=") + 2)..]);
        Assert.Equal("\"作者 A\" (site:x.com OR site:pixiv.net OR site:fantia.jp OR site:booth.pm OR site:youtube.com OR site:dlsite.com)", q);
        Assert.DoesNotContain("safe=off", links[0].Url);
        Assert.Contains(links, l => l.Url == "https://x.com/search?q=%E4%BD%9C%E8%80%85%20A&f=user");
        Assert.Contains(links, l => l.Url.StartsWith("https://www.dlsite.com/home/"));
    }

    [Fact]
    public void R18の作者は成人向けのサイトも出し_セーフサーチを外す()
    {
        var links = CreatorSearch.Links("作者 A", adult: true);
        Assert.Contains("safe=off", links[0].Url);
        Assert.Contains("site%3Admm.co.jp", links[0].Url);
        Assert.Contains(links, l => l.Label == "FANZA" && l.Url.StartsWith("https://www.dmm.co.jp/search/"));
        Assert.Contains(links, l => l.Label == "Rule34Video" && l.Url == "https://rule34video.com/search/%E4%BD%9C%E8%80%85-A/");
        Assert.Contains(links, l => l.Url.StartsWith("https://www.dlsite.com/maniax/"));
    }

    [Fact]
    public void 名前が空なら何も出さない() => Assert.Empty(CreatorSearch.Links("  ", adult: true));

    [Theory]
    [InlineData("https://x.com/some_user", "x", "https://abs.twimg.com/favicons/twitter.3.ico")]
    [InlineData("https://pawchive.pw/patreon/user/1", "pawchive", "https://pawchive.pw/favicon.ico")]
    [InlineData("https://www.pixiv.net/users/1", "pixiv", "https://www.pixiv.net/favicon.ico")]
    [InlineData("https://fantia.jp/fanclubs/1", "site-fantia.jp", "https://fantia.jp/favicon.ico")]
    public void 作者のアイコンはアカウントのサイトのアイコン(string url, string key, string iconUrl)
    {
        var a = CreatorAccounts.Parse(url)!;
        Assert.Equal(key, CreatorAccounts.IconKey(a));
        Assert.Equal(iconUrl, CreatorAccounts.IconUrl(a));
    }

    [Fact]
    public void 成人向けのサイトから登録するときはR18にしておく()
    {
        Assert.True(CreatorAccounts.IsAdultSite(CreatorAccounts.Parse("https://rule34video.com/models/a/")!.Source));
        Assert.False(CreatorAccounts.IsAdultSite(CreatorAccounts.Parse("https://www.pixiv.net/users/1")!.Source));
    }
}

public class CreatorAvatarTests
{
    [Theory]
    [InlineData("https://pbs.twimg.com/profile_images/1/abc_normal.jpg", "https://pbs.twimg.com/profile_images/1/abc_400x400.jpg")]
    [InlineData("https://pbs.twimg.com/profile_images/1/abc_x96.png", "https://pbs.twimg.com/profile_images/1/abc_400x400.png")]
    [InlineData("https://pbs.twimg.com/profile_images/1/abc_200x200.jpg", "https://pbs.twimg.com/profile_images/1/abc_400x400.jpg")]
    [InlineData("https://i.pximg.net/user-profile/img/2020/01/01/00/00/00/123_abc_50.jpg", "https://i.pximg.net/user-profile/img/2020/01/01/00/00/00/123_abc_170.jpg")]
    [InlineData("https://example.com/avatar.png", "https://example.com/avatar.png")]
    public void アイコンの画像を使う大きさに直す(string found, string expected) => Assert.Equal(expected, CreatorAvatar.Normalize(found));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("javascript:alert(1)")]
    public void 画像のURLでなければ使わない(string? found) => Assert.Null(CreatorAvatar.Normalize(found));
}
