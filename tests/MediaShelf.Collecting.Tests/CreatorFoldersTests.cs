namespace MediaShelf.Collecting.Tests;

public class CreatorFoldersTests
{
    static string Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "x");
        return path;
    }

    static void Register(Store store) =>
        store.SaveCreator(null, new CreatorDraft("サンプル作者", null, false, [],
            [CreatorAccounts.Parse("https://www.pixiv.net/users/9")!, CreatorAccounts.Parse("https://pawchive.pw/patreon/user/1")!]));

    [Fact]
    public void 登録した作者の作品は_そのサイトの保存先の作者名のフォルダに保存する()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pawchive), Path.Combine(db.Folder, "pw"));
        Register(db.Store);
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null), ("6", "10", null, null, null)]);
        db.Store.MarkReviewed(Sources.Pawchive, [("patreon.1.100", null, null)]);

        Assert.Equal(Path.Combine(root, "作者^サンプル作者"), CreatorFolders.FolderOf(db.Store, Sources.Pixiv, "5"));
        // サイトでの作者名より、登録した作者の名前を使う
        Assert.Equal(Path.Combine(root, "作者^サンプル作者"), CreatorFolders.FolderOf(db.Store, Sources.Pixiv, "5", "サイトでの名前"));
        // Pawchive だけ別の保存先にしていれば、その下の作者のフォルダ
        Assert.Equal(Path.Combine(db.Folder, "pw", "作者^サンプル作者"), CreatorFolders.FolderOf(db.Store, Sources.Pawchive, "patreon.1.100"));
        // 登録していない作者は「保存先\@tmp\サイトでの作者名」。名前も分からなければ null（「保存先\@tmp\サイト名」）
        Assert.Equal(Path.Combine(root, "@tmp", "架空の投稿者"), CreatorFolders.FolderOf(db.Store, Sources.Pixiv, "6", "架空の投稿者"));
        Assert.Equal(Path.Combine(root, "@tmp", "hitomi.la"), CreatorFolders.UnknownFolder(db.Store, Sources.Hitomi));
        Assert.Equal(Path.Combine(db.Folder, "pw", "@tmp"), CreatorFolders.TmpRoot(db.Store, Sources.Pawchive));
        Assert.Null(CreatorFolders.FolderOf(db.Store, Sources.Pixiv, "6"));
        Assert.Null(CreatorFolders.FolderOf(db.Store, Sources.Pixiv, "7", " "));
        Assert.Null(CreatorFolders.FolderOf(db.Store, Sources.YouTube, "8", "架空の投稿者")); // 対象外のサイト
    }

    [Fact]
    public void 保存した場所から_投稿者のアカウントを引く()
    {
        using var db = new TestDb();
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "絵", @"E:\@tmp\架空の投稿者\20260101-絵_p0.png");

        var account = Assert.Single(db.Store.AccountsOfFiles([@"E:\@tmp\架空の投稿者\20260101-絵", @"e:\@tmp\架空の投稿者\20260101-絵_P0.png"]));
        Assert.Equal((Sources.Pixiv, "9", "https://www.pixiv.net/users/9"), (account.Source, account.AccountId, account.Url));
        Assert.Empty(db.Store.AccountsOfFiles([@"E:\@tmp\架空の投稿者\ほかの絵.png"]));
    }

    [Fact]
    public void 保存済みの作品を_作品のファイルごと作者のフォルダに移し_場所の記録も書き換える()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        var pw = Path.Combine(db.Folder, "pw");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        db.Store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pawchive), pw);
        Register(db.Store);

        // pixiv：複数ページ（似た作品IDのファイルは別の作品）
        var p0 = Touch(Path.Combine(root, "pixiv", "サイトの名前", "20260101-絵 [pixiv-5]_p0.png"));
        Touch(Path.Combine(root, "pixiv", "サイトの名前", "20260101-絵 [pixiv-5]_p1.jpg"));
        var similar = Touch(Path.Combine(root, "pixiv", "サイトの名前", "20260101-絵 [pixiv-50]_p0.jpg"));
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "絵", p0);
        db.Store.AddDownloadLog(Sources.Pixiv, "5", "絵", null, p0);
        // Pawchive：添付が2つ。同じフォルダの別の投稿は動かさない
        var w1 = Touch(Path.Combine(pw, "pawchive", "投稿者", "20260101-投稿_1.jpg"));
        Touch(Path.Combine(pw, "pawchive", "投稿者", "20260101-投稿_2.png"));
        var other = Touch(Path.Combine(pw, "pawchive", "投稿者", "20260102-別の投稿_1.jpg"));
        db.Store.RecordSaved(Sources.Pawchive, "patreon.1.100", null, "投稿", w1);
        // 作者につながらない作品・保存先の外に置いた作品は動かさない
        var free = Touch(Path.Combine(root, "hitomi.la", "本 [hitomi-1].zip"));
        db.Store.RecordSaved(Sources.Hitomi, "1", null, "本", free);
        var outside = Touch(Path.Combine(db.Folder, "elsewhere", "20260101-絵 [pixiv-8].png"));
        db.Store.RecordItemAccounts(Sources.Pixiv, [("8", "9", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "8", null, "絵", outside);

        var moves = CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets());
        Assert.Equal(2, moves.Count);
        var (moved, errors) = CreatorFolders.Apply(db.Store, moves);
        Assert.Equal(2, moved);
        Assert.Empty(errors);

        var pixivDir = Path.Combine(root, "作者^サンプル作者");
        Assert.True(File.Exists(Path.Combine(pixivDir, "20260101-絵 [pixiv-5]_p0.png")));
        Assert.True(File.Exists(Path.Combine(pixivDir, "20260101-絵 [pixiv-5]_p1.jpg")));
        Assert.True(File.Exists(similar));
        Assert.True(Directory.Exists(Path.Combine(root, "pixiv")));                // サイト名のフォルダは残す
        var pawDir = Path.Combine(pw, "作者^サンプル作者");
        Assert.True(File.Exists(Path.Combine(pawDir, "20260101-投稿_1.jpg")));
        Assert.True(File.Exists(Path.Combine(pawDir, "20260101-投稿_2.png")));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(free));
        Assert.True(File.Exists(outside));

        var works = db.Store.GetCreatorWorks(db.Store.GetCreators()[0].Id);
        Assert.Equal(Path.Combine(pixivDir, "20260101-絵 [pixiv-5]_p0.png"), works.Single(w => w.ExternalId == "5").Path);
        Assert.Equal(Path.Combine(pawDir, "20260101-投稿_1.jpg"), works.Single(w => w.ExternalId == "patreon.1.100").Path);
        Assert.Equal(Path.Combine(pixivDir, "20260101-絵 [pixiv-5]_p0.png"), db.Store.GetDownloadLog(10).Single().Path);

        // 何度押しても、移したものはもう動かさない
        Assert.Empty(CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets()));
    }

    [Fact]
    public void 同じファイルを指す2つの作品は_ファイルを1度だけ動かして両方の場所を書き換える()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        Register(db.Store);
        // 同じ日付・題名の投稿（あとの投稿は「同じ名前のファイルがあった」として同じファイルを指している）
        var w1 = Touch(Path.Combine(root, "pawchive", "投稿者", "20260101-投稿_1.jpg"));
        Touch(Path.Combine(root, "pawchive", "投稿者", "20260101-投稿_2.jpg"));
        db.Store.RecordSaved(Sources.Pawchive, "patreon.1.100", null, "投稿", w1);
        db.Store.RecordSaved(Sources.Pawchive, "patreon.1.101", null, "投稿", w1);

        var (moved, errors) = CreatorFolders.Apply(db.Store, CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets()));
        Assert.Equal(2, moved);
        Assert.Empty(errors);
        var to = Path.Combine(root, "作者^サンプル作者", "20260101-投稿_1.jpg");
        Assert.All(db.Store.GetCreatorWorks(db.Store.GetCreators()[0].Id), w => Assert.Equal(to, w.Path));
        Assert.True(File.Exists(Path.Combine(root, "作者^サンプル作者", "20260101-投稿_2.jpg")));
    }

    [Theory]
    [InlineData("20260101-絵_p0.png", new[] { "20260101-絵_p0.png", "20260101-絵_p1.jpg" }, new[] { "20260101-絵 (2)_p0.png", "20260101-絵_px.png", "20260101-絵2_p0.png" })]
    [InlineData("20260101-絵 (2)_p0.png", new[] { "20260101-絵 (2)_p0.png", "20260101-絵 (2)_p1.jpg" }, new[] { "20260101-絵_p0.png" })]
    [InlineData("20260101-絵.png", new[] { "20260101-絵.png" }, new[] { "20260101-絵 (2).png" })]
    public void pixivの作品のファイルは_ファイル名の元が同じページを集める(string first, string[] mine, string[] others)
    {
        using var db = new TestDb();
        var dir = Path.Combine(db.Folder, "w");
        foreach (var f in mine.Concat(others)) Touch(Path.Combine(dir, f));
        var files = CreatorFolders.WorkFiles(Sources.Pixiv, "5", Path.Combine(dir, first)).Select(Path.GetFileName);
        Assert.Equal(mine.Order(StringComparer.OrdinalIgnoreCase), files);
    }

    [Fact]
    public void 登録していない作者のtmpのフォルダにある作品は_作者を登録すると作者名のフォルダに移し_tmpは残す()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        Register(db.Store);
        var old = Touch(Path.Combine(root, "@tmp", "サイトの名前", "20260101-絵.png"));
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "絵", old);
        var (moved, _) = CreatorFolders.Apply(db.Store, CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets()));
        Assert.Equal(1, moved);
        Assert.True(File.Exists(Path.Combine(root, "作者^サンプル作者", "20260101-絵.png")));
        Assert.False(Directory.Exists(Path.Combine(root, "@tmp", "サイトの名前")));
        Assert.True(Directory.Exists(Path.Combine(root, "@tmp")));
    }

    [Fact]
    public void 作者名のサイト別のフォルダにある作品も_作者名のフォルダに移す()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        Register(db.Store);
        var old = Touch(Path.Combine(root, "作者^サンプル作者", "pixiv", "a [pixiv-5].png"));
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "a", old);
        var assets = db.Store.GetCreatorAssets();
        Assert.Equal(db.Store.GetCreators()[0].Id, assets.Single().CreatorId);
        var (moved, _) = CreatorFolders.Apply(db.Store, CreatorFolders.Plan(db.Store, assets));
        Assert.Equal(1, moved);
        Assert.True(File.Exists(Path.Combine(root, "作者^サンプル作者", "a [pixiv-5].png")));
        Assert.False(Directory.Exists(Path.Combine(root, "作者^サンプル作者", "pixiv")));
    }

    [Theory]
    [InlineData("hitomi", "https://hitomi.la/group/sample%20circle-all.html|サンプル サークル;https://hitomi.la/artist/sample%20artist-all.html|sample artist", "sample artist", 2)]
    [InlineData("hitomi", "https://hitomi.la/group/sample%20circle-all.html|", "sample circle", 1)]
    [InlineData("rule34video", "https://rule34video.com/members/123/|uploader;https://rule34video.com/models/sample-model/|Sample Model", "Sample Model", 2)]
    [InlineData("rule34video", "", null, 0)]
    public void 作品のページの作者のリンクから_作者とフォルダの名前を選ぶ(string source, string links, string? name, int count)
    {
        var list = links.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Split('|')).Select(p => (p[0], p[1]));
        var (accounts, picked) = CreatorFolders.PickAuthor(source, list);
        Assert.Equal(name, picked);
        Assert.Equal(count, accounts.Count);
    }

    [Fact]
    public void まとめて保存した作品は_共作でも頼んだ作者のフォルダーに入れる()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        const string mine = "artist/sample%20artist", other = "artist/other%20artist";
        string Url(string id) => $"https://hitomi.la/{id}-all.html";
        db.Store.SaveCreator(null, new CreatorDraft("架空の相手", null, false, [], [CreatorAccounts.Parse(Url(other))!]));
        var asked = CreatorAccounts.Parse(Url(mine))!.AccountId;
        var links = new[] { (Url(other), "other artist"), (Url(mine), "Sample Artist") };

        // 1 つずつ保存した共作は、登録した相手のフォルダー
        db.Store.RecordItemAccounts(Sources.Hitomi, [.. new[] { "1", "2", "3" }.SelectMany(id => links.Select(l => (id, CreatorAccounts.Parse(l.Item1)!.AccountId, (string?)null, (string?)null, (string?)null)))]);
        Assert.Equal(Path.Combine(root, "作者^架空の相手"), CreatorFolders.FolderOf(db.Store, Sources.Hitomi, "1", "Sample Artist"));

        // まとめて保存したものは、頼んだ作者（名前は、作品のページにあればその文字）
        db.Store.RecordBulkAuthor(Sources.Hitomi, asked, "sample artist", ["2", "3"]);
        Assert.Null(db.Store.BulkAuthorOf(Sources.Hitomi, "1"));
        var bulk = db.Store.BulkAuthorOf(Sources.Hitomi, "2");
        Assert.Equal(new BulkAuthor(asked, "sample artist"), bulk);
        var (accounts, name) = CreatorFolders.PickAuthor(Sources.Hitomi, links, bulk);
        Assert.Equal((2, "Sample Artist"), (accounts.Count, name));
        Assert.Equal("sample artist", CreatorFolders.PickAuthor(Sources.Hitomi, [links[0]], bulk).Name);
        Assert.Equal(Path.Combine(root, "@tmp", "Sample Artist"), CreatorFolders.FolderOf(db.Store, Sources.Hitomi, "2", name));
        Assert.Equal(Path.Combine(root, "@tmp", "sample artist"), CreatorFolders.FolderOf(db.Store, Sources.Hitomi, "2")); // ページを読めなかったとき

        // 保存したあとも、相手のフォルダーへは移さない。頼んだ作者を登録すると、その作者のフォルダーへ移す
        var saved = Touch(Path.Combine(root, "@tmp", "Sample Artist", "架空の本 2.pdf"));
        db.Store.RecordSaved(Sources.Hitomi, "2", null, "架空の本 2", saved);
        Assert.Empty(CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets()));
        db.Store.SaveCreator(null, new CreatorDraft("架空の作者", null, false, [], [CreatorAccounts.Parse(Url(mine))!]));
        Assert.Equal(Path.Combine(root, "作者^架空の作者", "架空の本 2.pdf"), Assert.Single(CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets())).NewPath);
        Assert.Equal(Path.Combine(root, "作者^架空の作者"), CreatorFolders.FolderOf(db.Store, Sources.Hitomi, "3", "Sample Artist"));

        // あとから別の作者で頼んだら、そちらに替える
        db.Store.RecordBulkAuthor(Sources.Hitomi, CreatorAccounts.Parse(Url(other))!.AccountId, "other artist", ["3"]);
        Assert.Equal(Path.Combine(root, "作者^架空の相手"), CreatorFolders.FolderOf(db.Store, Sources.Hitomi, "3"));

        // 作者が 1 人に決まるサイトでは覚えない（表示名のフォルダーのまま）
        db.Store.RecordBulkAuthor(Sources.X, "sample", "sample", ["9"]);
        Assert.Null(db.Store.BulkAuthorOf(Sources.X, "9"));
    }

    [Fact]
    public void 作者のリンクを集めるスクリプトは_横の欄の人気の作者を拾わない()
    {
        // Rule34Video の「Top Artists」は aside 要素ではなく div.aside_wrap の中にある（2026-11-26 までこれを拾っていた）。
        var script = CreatorFolders.AuthorLinksScript(BulkCollect.UserPattern(Sources.Rule34Video)!);
        Assert.Contains("[class*=", CreatorFolders.AuthorLinkExclusions);
        Assert.Contains("aside", CreatorFolders.AuthorLinkExclusions);
        Assert.Contains("sidebar", CreatorFolders.AuthorLinkExclusions);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(CreatorFolders.AuthorLinkExclusions), script);
        Assert.DoesNotContain("__EXCLUDE__", script);
        // JavaScript の正規表現の書き損じ（\. と \s）がないこと。前は表示名の「s」が消えていた。
        Assert.Contains(@"replace(/^www\./, '')", script);
        Assert.Contains(@"replace(/\s+/g, ' ')", script);
    }

    [Fact]
    public void 移す先に同じ名前のファイルがある作品は動かさない()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "save");
        db.Store.SetSetting(SettingKeys.SaveFolder, root);
        Register(db.Store);
        var p0 = Touch(Path.Combine(root, "pixiv", "サイトの名前", "a [pixiv-5].png"));
        Touch(Path.Combine(root, "作者^サンプル作者", "a [pixiv-5].png"));
        db.Store.RecordItemAccounts(Sources.Pixiv, [("5", "9", null, null, null)]);
        db.Store.RecordSaved(Sources.Pixiv, "5", null, "a", p0);
        Assert.Empty(CreatorFolders.Plan(db.Store, db.Store.GetCreatorAssets()));
    }

    [Fact]
    public void Xの作者の作品はユーザー名のフォルダを作らない()
    {
        Assert.StartsWith("%(uploader,uploader_id|unknown)s/", XDownload.Template("1"));
        Assert.Equal("%(upload_date|00000000)s-1%(playlist_index&_{}|)s.%(ext)s", XDownload.Template("1", userFolder: false));
    }
}
