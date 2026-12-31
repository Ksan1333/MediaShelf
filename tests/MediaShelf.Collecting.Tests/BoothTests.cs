using Microsoft.Data.Sqlite;

namespace MediaShelf.Collecting.Tests;

/// <summary>BOOTH で買った商品（題名・ショップ・番号はすべて架空）。</summary>
public class BoothTests
{
    /// <summary>店のページでない URL でも、店の見分けと作者の見分けが、互いを呼び続けない（呼び続けると、アプリごと落ちる）。</summary>
    [Theory]
    [InlineData("https://www.dlsite.com/maniax/work/=/product_id/RJ01000001.html")]
    [InlineData("https://www.dlsite.com/")]
    [InlineData("https://dlsite.com/home/fsr/=/keyword/sample")]
    [InlineData("https://www.melonbooks.co.jp/")]
    [InlineData("https://ecs.toranoana.jp/tora/ec/")]
    [InlineData("https://accounts.booth.pm/library")]
    [InlineData("https://booth.pm/ja/items/1000001")]
    [InlineData("https://a.b.booth.pm/")]
    public void APageThatIsNotAShop_IsNeitherAShopNorABoothAccount(string url)
    {
        Assert.Null(Shops.Find(url));
        Assert.NotEqual(Sources.Booth, CreatorAccounts.Parse(url)?.Source);
    }

    static BoothItem Item(string title, params string[] files) => new("1000001", title, "架空の絵描き", "sample-artist", null, [.. files.Select((f, i) => new BoothFile($"{501 + i}", f))]);

    [Theory]
    [InlineData("https://booth.pm/ja/items/1000001")]
    [InlineData("https://sample-artist.booth.pm/items/1000001")]
    [InlineData("https://booth.pm/zh-tw/items/1000001/")]
    public void TheItemNumber_IsReadFromTheAddress(string url)
    {
        Assert.True(Sources.TryParseUrl(url, out var source, out var id));
        Assert.Equal((Sources.Booth, "1000001", "https://booth.pm/ja/items/1000001"), (source, id, Sources.CanonicalUrl(source, id)));
        Assert.False(Sources.TryParseUrl(url.Replace("items", "downloadables"), out _, out _));
        Assert.False(Sources.TryParseUrl(url.Replace("booth.pm", "booth.pm.example.com"), out _, out _));
    }

    [Theory]
    [InlineData("https://accounts.booth.pm/library", true)]
    [InlineData("https://accounts.booth.pm/library/gifts?page=2", true)]
    [InlineData("https://accounts.booth.pm/users/sign_in", false)]
    [InlineData("https://sample-artist.booth.pm/library", false)]
    [InlineData("https://accounts.booth.pm/orders", false)]
    public void OnlyTheLibrary_IsTheLibrary(string url, bool expected) => Assert.Equal(expected, Booth.IsLibrary(url));

    [Theory]
    [InlineData("架空の漫画 1巻", true, "kaku.zip")]
    [InlineData("架空の画集", true, "画集.pdf")]
    [InlineData("架空の環境音", true, "sound.wav", "おまけ.zip")]
    [InlineData("【VRChat想定】架空の3Dモデル", false, "model.zip")]
    [InlineData("架空の衣装", false, "wear.unitypackage", "read.zip")]
    [InlineData("手描き風ブラシ 10種", false, "brush.zip")]
    [InlineData("架空のフォント", false, "kaku.zip")]
    [InlineData("架空のアバター", false, "avatar.vrm", "texture.png")]
    [InlineData("架空の便利なソフト", false, "setup.exe")]
    public void WhatMediaShelfCannotOpen_IsNotChosenAtFirst(string title, bool opens, params string[] files) => Assert.Equal(opens, Item(title, files).Opens);

    [Fact]
    public void TheKind_ComesFromTheFiles_AndBeforeThatFromTheTitle()
    {
        Assert.Equal(Booth.Audio, Booth.KindOf(["本編/01.mp3", "本編/02.mp3", "表紙.jpg", "歌詞1.png", "歌詞2.png", "歌詞3.png"]));
        Assert.Equal(Booth.Video, Booth.KindOf(["本編.mp4", "表紙.jpg"]));
        Assert.Equal(Booth.Book, Booth.KindOf(["001.jpg", "002.jpg", "readme.txt"]));
        Assert.Null(Booth.KindOf(["a.zip", "readme.txt"]));
        Assert.Equal(Booth.Audio, Booth.GuessKind(Item("架空の音声作品", "a.zip")));
        Assert.Equal(Booth.Book, Booth.GuessKind(Item("架空の音声作品の設定画集", "a.pdf")));
        Assert.Equal(Booth.Book, Booth.GuessKind(Item("架空の漫画", "a.zip")));
    }

    [Fact]
    public void ThePage_IsNotTrusted()
    {
        const string json = """
            { "cards": [
              { "id": "1000001", "title": "  架空の漫画  ", "shop": "架空の絵描き", "shopUrl": "https://sample-artist.booth.pm/", "thumb": "https://booth.pximg.net/a.jpg",
                "files": [ { "id": "501", "name": "a.zip" }, { "id": "501", "name": "同じ番号" }, { "id": "../x", "name": "b.zip" }, { "id": 502 }, "x" ] },
              { "id": "1000001", "title": "同じ商品", "files": [ { "id": "503", "name": "c.zip" } ] },
              { "id": "abc", "title": "番号でない", "files": [ { "id": "504", "name": "d.zip" } ] },
              { "id": "1000002", "title": "", "shop": "", "shopUrl": "https://example.com/", "thumb": "javascript:alert(1)", "files": [ { "id": "505" } ] },
              { "id": "1000003", "title": "ファイルなし", "files": [] }, 3 ], "next": 2 }
            """;
        var page = Booth.ParsePage(json)!;
        Assert.Equal(2, page.Next);
        Assert.Equal(["1000001", "1000002"], page.Items.Select(i => i.Id));
        var first = page.Items[0];
        Assert.Equal(("架空の漫画", "架空の絵描き", "sample-artist", "https://booth.pximg.net/a.jpg"), (first.Title, first.Shop, first.ShopId, first.Thumb));
        Assert.Equal([new BoothFile("501", "a.zip")], first.Files);
        Assert.Equal(("1000002", null, null, null, ""), (page.Items[1].Title, page.Items[1].Shop, page.Items[1].ShopId, page.Items[1].Thumb, page.Items[1].Files[0].Name));
        Assert.Null(Booth.ParsePage("null"));
        Assert.Null(Booth.ParsePage("こわれた"));
    }

    [Fact]
    public void ReadingTheLibraryAgain_KeepsWhatWasAlreadyFetched()
    {
        using var db = new TestDb();
        db.Store.RecordBooth([Item("架空の漫画", "a.zip", "b.zip")]);
        Assert.Null(db.Store.BoothProgressOf("1000001"));
        db.Store.SetBoothProgress("1000001", new(@"X:\架空", new Dictionary<string, string> { ["501"] = "a.zip" }));
        db.Store.RecordBooth([Item("架空の漫画（改題）", "a.zip", "b.zip", "c.zip")]);
        var item = db.Store.FindBooth("1000001")!;
        Assert.Equal(("架空の漫画（改題）", "sample-artist", 3), (item.Title, item.ShopId, item.Files.Count));
        var progress = db.Store.BoothProgressOf("1000001")!;
        Assert.Equal((@"X:\架空", "a.zip"), (progress.Folder, progress.Files["501"]));
        db.Store.SetBoothProgress("1000001", null);
        Assert.Null(db.Store.BoothProgressOf("1000001"));
        Assert.Null(db.Store.FindBooth("1000009"));
    }

    [Fact]
    public void ThePlace_FollowsTheKind_UnlessTheOwnerChoseOne()
    {
        using var db = new TestDb();
        Assert.Null(CreatorFolders.BoothFolder(db.Store, Booth.Book));
        db.Store.MediaFolder = (source, media) => media is null ? @"X:\おまかせ\" + source : @"X:\" + media;
        Assert.Equal([@"X:\おまかせ\booth", @"X:\おまかせ\booth_audio\Booth", @"X:\おまかせ\booth_video\Booth"],
            new[] { Booth.Book, Booth.Audio, Booth.Video }.Select(k => CreatorFolders.BoothFolder(db.Store, k)));
        db.Store.SetSetting(SettingKeys.SaveFolder, @"X:\共通");
        Assert.Equal(@"X:\共通\Booth", CreatorFolders.BoothFolder(db.Store, Booth.Audio));
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.Booth), SettingKeys.AutoMedia);
        Assert.Equal(@"X:\おまかせ\booth_audio\Booth", CreatorFolders.BoothFolder(db.Store, Booth.Audio));
        db.Store.SetSetting(SettingKeys.SaveMediaFor(Sources.Booth), "本棚");
        Assert.Equal(@"X:\本棚\Booth", CreatorFolders.BoothFolder(db.Store, Booth.Audio));
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Booth), @"Y:\Booth");
        Assert.Equal(@"Y:\Booth", CreatorFolders.BoothFolder(db.Store, Booth.Video));
    }

    [Fact]
    public void TheFolderName_IsTheShopAndTheTitle()
    {
        using var db = new TestDb();
        Assert.Equal("[架空の絵描き] 架空の漫画_ 1巻", CreatorFolders.BoothWorkName(db.Store, Item("架空の漫画? 1巻", "a.zip")));
        Assert.Equal("架空の漫画", CreatorFolders.BoothWorkName(db.Store, Item("架空の漫画", "a.zip") with { Shop = null }));
        Assert.Equal("[架空の絵描き] 1000001", CreatorFolders.BoothWorkName(db.Store, Item("...", "a.zip")));
        // 店を登録してあれば、登録した作者の名前にする
        db.Store.SaveCreator(null, new CreatorDraft("架空の別名", null, false, [], [CreatorAccounts.Parse("https://sample-artist.booth.pm/")!]));
        Assert.Equal("[架空の別名] 架空の漫画", CreatorFolders.BoothWorkName(db.Store, Item("架空の漫画", "a.zip")));
    }

    [Theory]
    [InlineData("https://sample-artist.booth.pm/")]
    [InlineData("https://sample-artist.booth.pm/items/1000001")]
    [InlineData("sample-artist.booth.pm")]
    public void TheShop_IsTheAccountOfTheAuthor(string url)
    {
        var account = CreatorAccounts.Parse(url)!;
        Assert.Equal((Sources.Booth, "sample-artist", "https://sample-artist.booth.pm/"), (account.Source, account.AccountId, account.Url));
        Assert.Equal(account, CreatorAccounts.FromId(account.Source, account.AccountId));
        Assert.Equal("BOOTH", CreatorAccounts.SiteName(account.Source));
        Assert.Equal(Sources.Web, CreatorAccounts.Parse("https://accounts.booth.pm/library")!.Source);
    }

    [Fact]
    public void ShopsRegisteredAsAPlainLink_BecomeBoothAccounts()
    {
        using var db = new TestDb();
        db.Store.SaveCreator(null, new CreatorDraft("架空の絵描き", null, false, [], [CreatorAccounts.Parse("https://www.pixiv.net/users/101")!]));
        using (var c = new SqliteConnection($"Data Source={Path.Combine(db.Folder, "test.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO creator_account(creator_id, source, account_id, url) SELECT id, 'web', 'sample-artist.booth.pm', 'https://sample-artist.booth.pm/' FROM creator";
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        var again = new Store(Path.Combine(db.Folder, "test.db"), db.Clock);
        Assert.Equal("架空の絵描き", again.FindCreatorByAccount(Sources.Booth, "sample-artist")?.Name);
        Assert.Equal([Sources.Booth, Sources.Pixiv], again.GetCreators().Single().Accounts.Select(a => a.Source).Order());
    }
}
