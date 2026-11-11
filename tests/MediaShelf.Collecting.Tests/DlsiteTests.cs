namespace MediaShelf.Collecting.Tests;

public class DlsiteTests
{
    const string Original = """
        [{"workno":"RJ01000001","work_name":"架空の音声作品","site_id":"maniax","maker_id":"RG00001","maker_name":"架空サークル",
          "is_split_content":false,"contents":[{"file_name":"RJ01000001.zip"}],"image_thum":"//img.dlsite.jp/a.jpg",
          "language_editions":[{"workno":"RJ01000001","label":"日本語","lang":"ENG,JPN"},{"workno":"RJ01000002","label":"英語","lang":"ENG"}],
          "translation_info":{"is_original":true,"original_workno":null}}]
        """;

    const string Translation = """
        [{"workno":"RJ01000002","work_name":"【英語版】架空の音声作品","site_id":"maniax","maker_id":"RG99999","maker_name":"翻訳の窓口",
          "is_split_content":true,"contents":[{"file_name":"a.part1.exe"},{"file_name":"a.part2.rar"}],
          "language_editions":[],"translation_info":{"is_original":false,"original_workno":"RJ01000001","lang":"ENG"}}]
        """;

    [Fact]
    public void 作品の情報を読み_日本語版の作品番号を選ぶ()
    {
        var w = Dlsite.ParseProduct(Original, "RJ01000001")!;
        Assert.Equal("架空の音声作品", w.Title);
        Assert.Equal("RG00001", w.MakerId);
        Assert.Equal("架空サークル", w.MakerName);
        Assert.Equal("RJ01000001", w.JapaneseId); // 言語に JPN が入っている版
        Assert.Equal(0, w.SplitCount);
        Assert.Equal("https://img.dlsite.jp/a.jpg", w.ThumbnailUrl);

        var t = Dlsite.ParseProduct(Translation, "RJ01000002")!;
        Assert.Equal("RJ01000001", t.JapaneseId); // 翻訳元
        Assert.Equal(2, t.SplitCount);
        Assert.Null(Dlsite.ParseProduct("[]", "RJ01000003"));
    }

    [Fact]
    public void 言語ごとの版に日本語版があれば_それを選ぶ()
    {
        var json = """[{"workno":"RJ01000005","work_name":"x","language_editions":[{"workno":"RJ01000004","lang":"JPN"},{"workno":"RJ01000005","lang":"CHI_HANS"}]}]""";
        Assert.Equal("RJ01000004", Dlsite.ParseProduct(json, "RJ01000005")!.JapaneseId);
    }

    [Theory]
    [InlineData("https://www.dlsite.com/maniax/work/=/product_id/RJ01000001.html", "dlsite", "RJ01000001")]
    [InlineData("https://www.dlsite.com/home/work/=/product_id/RJ01000001.html/?locale=ja_JP", "dlsite", "RJ01000001")]
    [InlineData("https://www.dlsite.com/maniax/announce/=/product_id/RJ01000001.html", "dlsite", "RJ01000001")]
    public void 作品のページのURLから作品番号を取り出す(string url, string source, string id)
    {
        Assert.True(Sources.TryParseUrl(url, out var s, out var i));
        Assert.Equal(source, s);
        Assert.Equal(id, i);
        Assert.False(Sources.TryParseUrl("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00001.html", out _, out _));
    }

    [Fact]
    public void ダウンロードのURL()
    {
        Assert.Equal("https://www.dlsite.com/maniax/download/=/product_id/RJ01000001.html", Dlsite.DownloadUrl("maniax", "RJ01000001"));
        Assert.Equal("https://www.dlsite.com/maniax/download/split/=/number/2/product_id/RJ01000001.html", Dlsite.DownloadUrl("maniax", "RJ01000001", 2));
    }

    [Fact]
    public void サークルのページはDLsiteのアカウントにする()
    {
        var a = CreatorAccounts.Parse("https://www.dlsite.com/home/circle/profile/=/maker_id/rg00001.html")!;
        Assert.Equal(Sources.Dlsite, a.Source);
        Assert.Equal("RG00001", a.AccountId);
        Assert.Equal("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00001.html", a.Url);
    }

    [Fact]
    public void zipの中が1つのフォルダならそのフォルダは作らない_外に出るパスは展開しない()
    {
        var paths = Dlsite.ExtractPaths(["RJ01000001/", "RJ01000001/mp3/01.mp3", "RJ01000001/readme.txt"]);
        Assert.Null(paths[0].Relative);
        Assert.Equal(Path.Combine("mp3", "01.mp3"), paths[1].Relative);
        Assert.Equal("readme.txt", paths[2].Relative);

        var flat = Dlsite.ExtractPaths(["a/1.wav", "b/2.wav", "../evil.txt", "c:/x.txt"]);
        Assert.Equal(Path.Combine("a", "1.wav"), flat[0].Relative);
        Assert.Null(flat[2].Relative);
        Assert.Null(flat[3].Relative);
    }

    static DlsiteWork Work(string id, string maker, string makerName, string type = "SOU") =>
        new(id, "作品", "maniax", maker, makerName, id, 0, null, type, []);

    [Fact]
    public void 登録した作者のサークルならその名前_ほかはサークル名の作者のフォルダ()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "voice");
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), root);
        db.Store.SaveCreator(null, new CreatorDraft("登録した名前", null, null, false, [],
            [CreatorAccounts.Parse("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00001.html")!]));
        // 声優として登録した作者は、フォルダに使わない（先に登録していても）
        db.Store.SaveCreator(null, new CreatorDraft("架空の声優", null, null, false, [],
            [CreatorAccounts.Parse("https://www.dlsite.com/maniax/fsr/=/keyword_creater/%22架空の声優%22/")!]));
        db.Store.RecordItemAccounts(Sources.Dlsite, [("RJ01000009", Dlsite.CreatorAccountId("架空の声優"), null, null, null)]);
        Assert.Equal(Path.Combine(root, "作者^登録した名前"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000001", "RG00001", "架空サークル")));
        Assert.Equal(Path.Combine(root, "作者^別のサークル"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000009", "RG00009", "別のサークル")));
    }

    [Fact]
    public void 作品の種類ごとの保存先_なければ音声の保存先()
    {
        using var db = new TestDb();
        var voice = Path.Combine(db.Folder, "voice");
        var manga = Path.Combine(db.Folder, "manga");
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), voice);
        Assert.Equal(Path.Combine(voice, "作者^サ"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000001", "RG1", "サ", "MNG")));
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Dlsite.SettingSource(Dlsite.Manga)), manga);
        Assert.Equal(Path.Combine(manga, "作者^サ"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000001", "RG1", "サ", "MNG")));
        Assert.Equal(Path.Combine(voice, "作者^サ"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000002", "RG1", "サ", "MOV")));
        Assert.Equal(Path.Combine(voice, "作者^サ"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000003", "RG1", "サ", "SOU")));
    }

    [Theory]
    [InlineData("SOU", "voice")]
    [InlineData("MUS", "voice")]
    [InlineData("MNG", "manga")]
    [InlineData("ICG", "manga")]
    [InlineData("MOV", "video")]
    [InlineData(null, "voice")]
    public void 作品の形式から種類を決める(string? type, string kind) => Assert.Equal(kind, Dlsite.KindOf(type));

    [Fact]
    public void 声優を読む_声優の検索ページは作者のアカウントにする()
    {
        var json = """[{"workno":"RJ01000001","work_name":"x","work_type":"SOU","creaters":{"voice_by":[{"id":"1","name":"架空の声優A"},{"id":"2","name":"架空の声優B"}],"illust_by":[{"id":"3","name":"架空の絵師"}]}}]""";
        var w = Dlsite.ParseProduct(json, "RJ01000001")!;
        Assert.Equal(["架空の声優A", "架空の声優B"], w.Voices);
        Assert.Equal("voice", w.Kind);
        Assert.Empty(Dlsite.ParseProduct("""[{"workno":"RJ01000001","creaters":[]}]""", "RJ01000001")!.Voices!);

        var a = CreatorAccounts.Parse("https://www.dlsite.com/maniax/fsr/=/keyword_creater/%22%E6%9E%B6%E7%A9%BA%E3%81%AE%E5%A3%B0%E5%84%AAA%22/ana_flg/all")!;
        Assert.Equal(Sources.Dlsite, a.Source);
        Assert.Equal(Dlsite.CreatorAccountId("架空の声優A"), a.AccountId);
        Assert.Equal(a.AccountId, CreatorAccounts.Parse(a.Url)!.AccountId);
    }

    [Theory]
    [InlineData("https://play.dlsite.com/work/RJ01000001/tree")]
    [InlineData("https://play.dlsite.com/#/work/RJ01000001")]
    public void DLsite_Playの作品の画面から作品番号を取り出す(string url)
    {
        Assert.True(Sources.TryParseUrl(url, out var s, out var i));
        Assert.Equal(Sources.Dlsite, s);
        Assert.Equal("RJ01000001", i);
        Assert.False(Sources.TryParseUrl("https://play.dlsite.com/library", out _, out _));
    }

    [Fact]
    public void 前にWebとして登録したDLsiteのサークルは_起動時にDLsiteのアカウントに直す()
    {
        using var db = new TestDb();
        var web = new AccountRef(Sources.Web, "dlsite.com/maniax/circle/profile/=/maker_id/rg00001.html",
            "https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00001.html");
        db.Store.SaveCreator(null, new CreatorDraft("登録した名前", null, null, false, [], [web]));
        var again = new Store(Path.Combine(db.Folder, "test.db"));
        var acc = again.GetCreators().Single().Accounts.Single();
        Assert.Equal(Sources.Dlsite, acc.Source);
        Assert.Equal("RG00001", acc.AccountId);
    }
}
