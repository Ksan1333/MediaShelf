namespace MediaShelf.Collecting.Tests;

/// <summary>何度も保存しているのに、まだ登録していない作者（2026-12-16。作者別の画面の知らせ）。</summary>
public class UnregisteredCreatorTests
{
    static void Save(TestDb db, string source, string id, params string[] accounts)
    {
        db.Store.RecordItemAccounts(source, accounts.Select(a => (id, a, (string?)null, (string?)null, (string?)null)));
        db.Clock.Now = db.Clock.Now.AddMinutes(1);
        db.Store.RecordSaved(source, id, null, "作品" + id, $@"X:\架空\{id}");
    }

    [Fact]
    public void 三作品以上を保存した未登録の作者を_保存した数の多い順に出す()
    {
        using var db = new TestDb();
        foreach (var id in new[] { "1", "2", "3" })
            Save(db, Sources.Hitomi, id, "artist/sample%20one");
        foreach (var id in new[] { "11", "12", "13", "14" })
            Save(db, Sources.Pixiv, id, "900");
        Save(db, Sources.Pixiv, "21", "901"); // 1 作品だけ

        var found = db.Store.GetUnregisteredCreators(3);

        Assert.Equal([(Sources.Pixiv, "900", 4), (Sources.Hitomi, "artist/sample%20one", 3)], found.Select(u => (u.Source, u.AccountId, u.SavedCount)));
        Assert.Equal(["14", "13", "12", "11"], found[0].Items.Select(i => i.ExternalId)); // 新しい順
        Assert.Equal(db.Clock.Now.AddMinutes(-1), found[0].LastSavedAt);
        Assert.Equal(@"X:\架空\14", found[0].Items[0].Path);
    }

    [Fact]
    public void アカウントがいくつもある作品は_作者らしい一人の分として一回だけ数える()
    {
        using var db = new TestDb();
        foreach (var id in new[] { "1", "2", "3" })
            Save(db, Sources.Rule34Video, id, "members/55", "models/guest-" + id, "models/main-one");

        // 投稿者（members）ではなくモデル。モデルが何人もいれば、保存した作品の多い人
        Assert.Equal([("models/main-one", 3)], db.Store.GetUnregisteredCreators(1).Select(u => (u.AccountId, u.SavedCount)));
    }

    [Fact]
    public void DLsiteは声優よりサークルの分にする()
    {
        using var db = new TestDb();
        foreach (var id in new[] { "RJ1", "RJ2", "RJ3" })
            Save(db, Sources.Dlsite, id, "creater/架空の声", "RG100");
        Assert.Equal(["RG100"], db.Store.GetUnregisteredCreators(3).Select(u => u.AccountId));
    }

    [Fact]
    public void 登録した作者のアカウントが付いた作品は数えない()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new CreatorDraft("サンプル作者", null, null, false, [], [CreatorAccounts.FromId(Sources.Rule34Video, "models/known")!]));
        foreach (var id in new[] { "1", "2", "3" })
            Save(db, Sources.Rule34Video, id, "models/known", "models/guest"); // 登録した作者との合作
        Assert.Empty(db.Store.GetUnregisteredCreators(3));
        foreach (var id in new[] { "4", "5", "6" })
            Save(db, Sources.Rule34Video, id, "models/guest");
        var guest = Assert.Single(db.Store.GetUnregisteredCreators(3));
        Assert.Equal(3, guest.SavedCount);

        // 登録したら出なくなる
        db.Store.SaveCreator(null, new CreatorDraft("見本の客", null, null, false, [], [CreatorAccounts.FromId(guest.Source, guest.AccountId)!]));
        Assert.Empty(db.Store.GetUnregisteredCreators(3));
    }

    [Theory]
    [InlineData("https://x.com/some_user")]
    [InlineData("https://www.pixiv.net/users/123456")]
    [InlineData("https://pawchive.pw/patreon/user/12345")]
    [InlineData("https://rule34video.com/models/some-name/")]
    [InlineData("https://rule34video.com/members/123/")]
    [InlineData("https://hitomi.la/artist/some%20name-japanese.html")]
    [InlineData("https://hitomi.la/group/a-b-japanese.html")]
    [InlineData("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG12345.html")]
    public void 記録した識別子から作者のページのアカウントに戻せる(string url)
    {
        var account = CreatorAccounts.Parse(url)!;
        Assert.Equal(account, CreatorAccounts.FromId(account.Source, account.AccountId));
    }

    [Fact]
    public void DLsiteの声優の名前も戻せる_分からない形はnull()
    {
        var voice = CreatorAccounts.Parse(Dlsite.CreatorUrl("架空 の声"))!;
        Assert.Equal(voice, CreatorAccounts.FromId(voice.Source, voice.AccountId));
        Assert.Null(CreatorAccounts.FromId(Sources.Web, "example.com/a"));
        Assert.Null(CreatorAccounts.FromId(Sources.Hitomi, "名前だけ"));
        Assert.Null(CreatorAccounts.FromId(Sources.Pixiv, "番号でない"));
    }

    [Theory]
    [InlineData(Sources.Rule34Video, "models/some-name", "some name")]
    [InlineData(Sources.Rule34Video, "members/123", "")]
    [InlineData(Sources.Hitomi, "artist/some%20name", "some name")]
    [InlineData(Sources.Dlsite, "creater/架空の声", "架空の声")]
    [InlineData(Sources.Dlsite, "RG123", "")]
    [InlineData(Sources.Pawchive, "patreon.123", "")]
    [InlineData(Sources.X, "some_user", "some_user")]
    public void 識別子の中の名前(string source, string id, string expected) => Assert.Equal(expected, CreatorAccounts.NameInId(source, id));
}
