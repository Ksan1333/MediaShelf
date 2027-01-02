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

    /// <summary>2026-11-29 ユーザー希望「Dlsite を親フォルダとして、フォルダ名にサークル名を付けてほしい」（ADR 0011）。</summary>
    [Fact]
    public void 保存先の中の_Dlsite_のフォルダに_サークル名を付けた作品のフォルダで保存する()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "voice");
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), root);
        // サークルを作者に登録していても、フォルダの名前は DLsite のサークル名（ユーザーの回答「サークルも作者として出す」）
        db.Store.SaveCreator(null, new CreatorDraft("登録した名前", null, false, [],
            [CreatorAccounts.Parse("https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00001.html")!]));
        var work = Work("RJ01000001", "RG00001", "架空サークル");
        Assert.Equal(Path.Combine(root, "Dlsite"), CreatorFolders.DlsiteFolder(db.Store, work));
        Assert.Equal("[架空サークル] 作品", CreatorFolders.DlsiteWorkName(work));
        // サークル名がなければサークルの ID、どちらもなければ作品名だけ。[ ] は全角にする（ライブラリは初めの ] までをサークル名として読む）
        Assert.Equal("[RG00009] 作品", CreatorFolders.DlsiteWorkName(Work("RJ01000009", "RG00009", " ")));
        Assert.Equal("作品", CreatorFolders.DlsiteWorkName(new DlsiteWork("RJ01000008", "作品", "maniax", null, null, "RJ01000008", 0, null)));
        Assert.Equal("[架空［サークル］_] 作品", CreatorFolders.DlsiteWorkName(Work("RJ01000007", "RG7", "架空[サークル]?")));
        // 保存先そのものが Dlsite のフォルダなら二重にしない
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), Path.Combine(root, "dlsite"));
        Assert.Equal(Path.Combine(root, "dlsite"), CreatorFolders.DlsiteFolder(db.Store, work));
    }

    [Fact]
    public void 作品の種類ごとの保存先_なければ音声の保存先()
    {
        using var db = new TestDb();
        var voice = Path.Combine(db.Folder, "voice");
        var manga = Path.Combine(db.Folder, "manga");
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), voice);
        Assert.Equal(Path.Combine(voice, "Dlsite"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000001", "RG1", "サ", "MNG")));
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Dlsite.SettingSource(Dlsite.Manga)), manga);
        Assert.Equal(Path.Combine(manga, "Dlsite"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000001", "RG1", "サ", "MNG")));
        Assert.Equal(Path.Combine(voice, "Dlsite"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000002", "RG1", "サ", "MOV")));
        Assert.Equal(Path.Combine(voice, "Dlsite"), CreatorFolders.DlsiteFolder(db.Store, Work("RJ01000003", "RG1", "サ", "SOU")));
    }

    /// <summary>今までの分を移す（2026-11-29 ユーザーの回答「新しい形に移す」・ASMR Online は今のまま）。</summary>
    [Fact]
    public void 前の形の作品だけを移す計画にし_ASMR_Online_見つからない作品_保存先の外_新しい形の作品は動かさない()
    {
        using var db = new TestDb();
        var voice = Path.Combine(db.Folder, "voice");
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), voice);
        string Saved(string source, string id, params string[] parts)
        {
            var folder = Path.Combine([.. parts]);
            db.Store.RecordSaved(source, id, null, id, folder);
            return folder;
        }
        var first = Saved(Sources.Dlsite, "RJ01000001", Folder(voice, "作者^架空サークルA", "架空の作品1"));
        var second = Saved(Sources.Dlsite, "RJ01000002", Folder(voice, "作者^架空サークルA", "架空の作品2"));
        Folder(voice, "Dlsite", "[架空サークルA] 架空の作品2"); // 移す先に同じ名前がある → (2)
        var asmr = Folder(voice, "作者^架空サークルB", "ASMR Online の作品");
        Saved(Sources.AsmrOne, "RJ01000003", asmr);
        Saved(Sources.Dlsite, "RJ01000003", asmr);
        Saved(Sources.Dlsite, "RJ01000004", voice, "作者^架空サークルC", "見つからない作品");
        Saved(Sources.Dlsite, "RJ01000005", Folder(db.Folder, "外", "作者^架空サークルD", "外の作品"));
        Saved(Sources.Dlsite, "RJ01000006", Folder(voice, "Dlsite", "[架空サークルE] 新しい形の作品"));

        var plan = DlsiteMoves.Plan(db.Store);

        Assert.Equal([first, second], plan.Select(m => m.From));
        Assert.Equal([Path.Combine(voice, "Dlsite", "[架空サークルA] 架空の作品1"), Path.Combine(voice, "Dlsite", "[架空サークルA] 架空の作品2 (2)")],
            plan.Select(m => m.To));
        Assert.Equal([("RJ01000001", first)], plan[0].Assets);
    }

    [Fact]
    public void 移すとフォルダの場所と名前が変わり_保存の記録と履歴も書き換わり_空になった作者のフォルダは消える()
    {
        using var db = new TestDb();
        var voice = Path.Combine(db.Folder, "voice");
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Dlsite), voice);
        var work = Folder(voice, "作者^架空サークルA", "架空の作品");
        File.WriteAllText(Path.Combine(Folder(work, "本編"), "01.mp3"), "架空の音");
        db.Store.RecordSaved(Sources.Dlsite, "RJ01000001", null, "架空の作品", work);
        db.Store.AddDownloadLog(Sources.Dlsite, "RJ01000001", "架空の作品", null, work);
        var kept = Folder(voice, "作者^架空サークルB", "ほかの作品");
        File.WriteAllText(Path.Combine(voice, "作者^架空サークルB", "自分で置いたファイル.txt"), "x");
        db.Store.RecordSaved(Sources.Dlsite, "RJ01000002", null, "ほかの作品", kept);
        var gone = Folder(voice, "作者^架空サークルC", "消えた作品");
        db.Store.RecordSaved(Sources.Dlsite, "RJ01000003", null, "消えた作品", gone);

        var plan = DlsiteMoves.Plan(db.Store);
        Assert.Equal(3, plan.Count);
        Directory.Delete(gone); // 一覧を出したあとで消えた → 移せなかった作品として返す
        var (moved, errors) = DlsiteMoves.Apply(db.Store, plan);

        var to = Path.Combine(voice, "Dlsite", "[架空サークルA] 架空の作品");
        Assert.Equal(2, moved.Count);
        Assert.Equal("架空の音", File.ReadAllText(Path.Combine(to, "本編", "01.mp3")));
        Assert.False(Directory.Exists(Path.Combine(voice, "作者^架空サークルA"))); // 空になった作者のフォルダは消す
        Assert.True(File.Exists(Path.Combine(voice, "作者^架空サークルB", "自分で置いたファイル.txt"))); // 空でなければ残す
        Assert.Equal(to, db.Store.GetSavedPath(Sources.Dlsite, "RJ01000001"));
        Assert.Equal(to, Assert.Single(db.Store.GetDownloadLog()).Path);
        Assert.Equal(Path.Combine(voice, "Dlsite", "[架空サークルB] ほかの作品"), db.Store.GetSavedPath(Sources.Dlsite, "RJ01000002"));
        Assert.Equal(gone, db.Store.GetSavedPath(Sources.Dlsite, "RJ01000003"));
        Assert.StartsWith("消えた作品：", Assert.Single(errors));
        Assert.Empty(DlsiteMoves.Plan(db.Store)); // 移したあとは、もう移すものはない
    }

    /// <summary>
    /// 2026-11-29: アーティストの統合で Dlsite の「[名前] 作品名」の名前を変えたら、作品のフォルダーそのものを覚えている保存の記録も書き換える。
    /// 作者に登録していない作者の作品の記録も書き換え、名前の頭が同じだけの別のフォルダーは変えない。
    /// </summary>
    [Fact]
    public void フォルダを移したら_そのフォルダそのものと中の保存の記録を書き換え_移していないものは変えない()
    {
        using var db = new TestDb();
        var voice = Path.Combine(db.Folder, "voice");
        var from = Folder(voice, "Dlsite", "[架空サークルA] 架空の作品");
        db.Store.RecordSaved(Sources.Dlsite, "RJ01000001", null, "架空の作品", from);
        db.Store.AddDownloadLog(Sources.Dlsite, "RJ01000001", "架空の作品", null, from);
        var other = Folder(voice, "Dlsite", "[架空サークルA] 架空の作品2"); // 名前の頭が同じでも別のフォルダ
        db.Store.RecordSaved(Sources.Dlsite, "RJ01000002", null, "架空の作品2", other);
        var inAuthor = Folder(voice, "作者^架空作家X", "架空の作品3"); // 作者に登録していない作者のフォルダの中
        db.Store.RecordSaved(Sources.AsmrOne, "01000003", null, "架空の作品3", inAuthor);

        var to = Path.Combine(voice, "Dlsite", "[架空サークルB] 架空の作品");
        Directory.Move(from, to);
        Assert.Equal(1, db.Store.MoveAssetFolder(from, to));
        Assert.Equal(to, db.Store.GetSavedPath(Sources.Dlsite, "RJ01000001"));
        Assert.Equal(to, Assert.Single(db.Store.GetDownloadLog()).Path);
        Assert.Equal(other, db.Store.GetSavedPath(Sources.Dlsite, "RJ01000002"));

        Directory.Move(Path.Combine(voice, "作者^架空作家X"), Path.Combine(voice, "作者^架空作家Y"));
        Assert.Equal(1, db.Store.MoveAssetFolder(Path.Combine(voice, "作者^架空作家X"), Path.Combine(voice, "作者^架空作家Y")));
        Assert.Equal(Path.Combine(voice, "作者^架空作家Y", "架空の作品3"), db.Store.GetSavedPath(Sources.AsmrOne, "01000003"));
    }

    static string Folder(params string[] parts)
    {
        var path = Path.Combine(parts);
        Directory.CreateDirectory(path);
        return path;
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
        Assert.Equal(["声優:架空の声優A", "声優:架空の声優B", "イラスト:架空の絵師"], DlsiteLookup.AudioTagsOf(w));
        Assert.DoesNotContain("イラスト:架空の絵師", DlsiteLookup.TagsOf(w)); // 本では作者と同じ人
        Assert.Empty(Dlsite.ParseProduct("""[{"workno":"RJ01000001","creaters":[]}]""", "RJ01000001")!.Voices!);

        var a = CreatorAccounts.Parse("https://www.dlsite.com/maniax/fsr/=/keyword_creater/%22%E6%9E%B6%E7%A9%BA%E3%81%AE%E5%A3%B0%E5%84%AAA%22/ana_flg/all")!;
        Assert.Equal(Sources.Dlsite, a.Source);
        Assert.Equal(Dlsite.CreatorAccountId("架空の声優A"), a.AccountId);
        Assert.Equal(a.AccountId, CreatorAccounts.Parse(a.Url)!.AccountId);
    }

    /// <summary>DLsite は、空白を %20 で書いた検索を断る（403。2027-01-01 に確かめた）。「+」なら通る。</summary>
    [Fact]
    public void SearchAddresses_WriteSpacesAsPlus()
    {
        const string name = " 架空 花子　A+B ";
        var voice = CreatorAccounts.Parse(Dlsite.CreatorUrl(name))!;
        Assert.Equal(("a+b%2Bc", "%22a+b%22"), (Dlsite.SearchWords(" a b+c "), Dlsite.SearchPhrase("a \"b")));
        Assert.Equal(Dlsite.CreatorAccountId(name), voice.AccountId); // 全角の空白と「+」は、そのまま残す
        Assert.Equal(voice.AccountId, CreatorAccounts.Parse("https://www.dlsite.com/maniax/fsr/=/keyword_creater/%22架空%20花子%E3%80%80A%2BB%22/")!.AccountId); // 前に足したアドレスとも同じ
        string[] urls =
        [
            DlsiteLookup.SearchPage(DlsiteLookup.Query("【耳かき】架空の 屋台！～夜の部～"), "home").Url, Dlsite.CreatorUrl(name), voice.Url,
            .. Shops.PagesOf(voice.Url, adult: true).Select(p => p.Url), .. Shops.SearchPages(name, adult: true).Where(p => p.Shop == Shops.Dlsite).Select(p => p.Url),
            .. CreatorSearch.Links(name, adult: true).Where(l => l.Url.Contains("dlsite.com", StringComparison.Ordinal) && !l.Url.Contains("google", StringComparison.Ordinal)).Select(l => l.Url),
        ];
        Assert.Equal(8, urls.Length);
        Assert.All(urls, u => { Assert.DoesNotContain("%20", u); Assert.Contains("+", u); });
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
        db.Store.SaveCreator(null, new CreatorDraft("登録した名前", null, false, [], [web]));
        var again = new Store(Path.Combine(db.Folder, "test.db"));
        var acc = again.GetCreators().Single().Accounts.Single();
        Assert.Equal(Sources.Dlsite, acc.Source);
        Assert.Equal("RG00001", acc.AccountId);
    }
}
