using System.Net;

namespace MediaShelf.Collecting.Tests;

/// <summary>コミケの配置図と、データの置き場所（2026-12-15）。配置図・サークルは架空。</summary>
public class ComikeFilesTests
{
    const string Map = """
        {"vb":[10,20,1000,800],"S":20,"L":28,"area":"東",
         "c":[[100,100,20,60,"ア",1,1,-1,0,""],[130,100,60,20,"ア",2,0,1,1,"3"]],
         "lab":[[90,90,52,"ア"]],"dk":[[[0,0],[10,0],[10,10]],[[[20,20],[30,20],[30,30]],[[22,22],[24,22],[24,24]]]],"gy":[],
         "ln":[[2.5,[[1,2],[3,4]]]],"wc":[[500,400,"f"]]}
        """;

    [Fact]
    public void 配置図を読む()
    {
        var map = ComikeMap.Parse(Map);
        Assert.Equal(new(10, 20, 1000, 800), map.View);
        Assert.Equal(2, map.Desks.Count);
        Assert.Equal("ア", map.Labels.Single().Text);
        Assert.Equal([1, 2], map.Buildings.Select(b => b.Count)); // 輪が 1 つの建物と、穴のある建物
        Assert.Equal(2.5, map.Lines.Single().Width);
        Assert.Equal("f", map.Toilets.Single().Text);
        Assert.Throws<FormatException>(() => ComikeMap.Parse("{}"));
    }

    [Fact]
    public void 場所から机の四角を探す_aとbは半分_向きと使わない日に従う()
    {
        var map = ComikeMap.Parse(Map);
        MapRect? At(string place, int day) => map.Find(ComikePlace.Parse(place)!, day);
        // 上下に並び、b が上
        Assert.Equal(new MapRect(100, 130, 20, 30), At("東ア01a", 1));
        Assert.Equal(new MapRect(100, 100, 20, 30), At("東ア01b", 1));
        Assert.Equal(new MapRect(100, 100, 20, 60), At("東ア01ab", 1));
        // 左右に並び、a が左。3 日目は置かない
        Assert.Equal(new MapRect(130, 100, 30, 20), At("東ア02a", 2));
        Assert.Equal(new MapRect(160, 100, 30, 20), At("東ア02b", 2));
        Assert.Null(At("東ア02a", 3));
        Assert.Null(At("東イ01a", 1));
    }

    sealed class Site(Func<string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Urls.Add(request.RequestUri!.ToString());
            var (code, body) = answer(request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    static string Circles(string place, int id) => $$"""{"genres":["東方Project"],"origins":[],"rows":[[{{id}},"架空の店","","{{place}}",0,0,0,[],0,0]]}""";

    static (HttpStatusCode, string) Answer(string path) => path.Contains("/maps/") ? (HttpStatusCode.OK, Map)
        : (HttpStatusCode.OK, Circles("東ア01a", Math.Abs(path.GetHashCode()) % 100_000 + 1));

    [Fact]
    public async Task コミケラボから1回だけ取って置いておく()
    {
        using var db = new TestDb();
        var site = new Site(Answer);
        var files = new ComikeFiles(Path.Combine(db.Folder, "comike"), "C109", site);
        Assert.False(files.HasData);
        Assert.Null(files.FetchedAt);
        Assert.Null(files.LoadMap("east123"));
        Assert.Empty(files.LoadCircles());

        await files.FetchAsync(refresh: false, null, CancellationToken.None);

        Assert.True(files.HasData);
        Assert.NotNull(files.FetchedAt);
        Assert.Equal(4 + 12, site.Urls.Count); // 配置図 4 枚と、3 日 × 4 ホールの一覧
        Assert.All(site.Urls, u => Assert.StartsWith("https://comicmarket-labo.com/data/", u));
        Assert.Equal(2, files.LoadMap("east123")!.Desks.Count);
        Assert.Equal(12, files.LoadCircles().Count);
        Assert.Equal([1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3], files.LoadCircles().Select(c => c.Day));

        // 2 回目は取りに行かない。取り直すときだけ全部
        await files.FetchAsync(refresh: false, null, CancellationToken.None);
        Assert.Equal(16, site.Urls.Count);
        await files.FetchAsync(refresh: true, null, CancellationToken.None);
        Assert.Equal(32, site.Urls.Count);
    }

    [Theory]
    [InlineData("https://x.com/Fic_Artist", "Fic_Artist", null)]
    [InlineData("これです→https://twitter.com/fic_artist/media?s=20、よろしく", "fic_artist", null)]
    [InlineData("www.pixiv.net/en/users/12345/artworks", null, "12345")]
    [InlineData("https://touch.pixiv.net/member.php?id=12345", null, "12345")]
    [InlineData("https://x.com/fic_artist?s=21&t=a\nhttps://www.pixiv.net/users/12345", "fic_artist", "12345")]
    public void アカウントのページから_X_と_pixiv_を読む(string text, string? x, string? pixiv) => Assert.Equal(new ComikeAccounts(x, pixiv), ComikeAccounts.Find(text));

    [Theory]
    [InlineData(null)]
    [InlineData("どこにもない文字")]
    [InlineData("https://x.com/fic_artist/status/2000000001")] // 投稿と作品は、だれのものかを決めたことにしない
    [InlineData("https://www.pixiv.net/artworks/12345678")]
    [InlineData("https://x.com/search?q=a https://x.com/home https://netflix.com/fic_artist https://example.com/users/1")]
    public void アカウントのページでなければ読まない(string? text) => Assert.Null(ComikeAccounts.Find(text));

    [Fact]
    public async Task 自分で入れた_X_と_pixiv_は取り直しても残り_外せば一覧のものに戻る()
    {
        using var db = new TestDb();
        var files = new ComikeFiles(Path.Combine(db.Folder, "comike"), "C109", new Site(Answer));
        await files.FetchAsync(false, null, CancellationToken.None);
        var (circle, at) = (files.LoadCircles()[0], files.ChangedAt);
        ComikeCircle Now() => files.LoadCircles().Single(c => c.Id == circle.Id && c.Day == circle.Day && c.Hall == circle.Hall);

        files.SetAccounts(circle.Id, new(X: "fic_artist"));
        files.SetAccounts(circle.Id, new(Pixiv: "12345")); // もう片方は残る
        Assert.Equal(("fic_artist", "12345"), (Now().X, Now().Pixiv));
        Assert.True(files.ChangedAt >= at);
        await files.FetchAsync(true, null, CancellationToken.None);
        Assert.Equal("https://x.com/fic_artist", Now().XUrl);

        files.SetAccounts(circle.Id, null);
        Assert.Equal((circle.X, circle.Pixiv), (Now().X, Now().Pixiv));
        Assert.Empty(files.ReadAccounts());

        // スマホで登録した投稿は、告知のページに足し、PC で開くまで待つ。同じ投稿は 1 つ
        var list = files.ListChangedAt;
        files.AddPosts(circle.Id, PostLink.Find("https://x.com/a/status/2000000001 https://www.pixiv.net/artworks/55"));
        files.AddPosts(circle.Id, PostLink.Find("https://twitter.com/b/status/2000000001?s=20"));
        Assert.Equal([.. circle.Menus, "https://x.com/a/status/2000000001", "https://www.pixiv.net/artworks/55"], Now().Menus);
        Assert.Equal(Now().Menus, files.WithMine(circle).Menus);
        files.PostOpened("2000000001");
        Assert.Equal([("https://x.com/a/status/2000000001", false), ("https://www.pixiv.net/artworks/55", true)], files.ReadPosts()[circle.Id].Select(p => (p.Key, p.Value)));
        Assert.Equal(list, files.ListChangedAt); // 自分で入れたもので、スマホに一覧を取り直させない
        files.RemovePosts(circle.Id);
        Assert.Equal(circle.Menus, Now().Menus);
    }

    [Fact]
    public async Task 取り直しに失敗しても前のファイルを残す()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "comike");
        await new ComikeFiles(root, "C109", new Site(Answer)).FetchAsync(false, null, CancellationToken.None);

        await Assert.ThrowsAsync<FormatException>(() => new ComikeFiles(root, "C109", new Site(_ => (HttpStatusCode.OK, "<html>"))).FetchAsync(true, null, CancellationToken.None));
        await Assert.ThrowsAsync<ComikeNotReadyException>(() => new ComikeFiles(root, "C109", new Site(_ => (HttpStatusCode.NotFound, ""))).FetchAsync(true, null, CancellationToken.None));

        var files = new ComikeFiles(root, "C109");
        Assert.True(files.HasData);
        Assert.Equal(2, files.LoadMap("east123")!.Desks.Count);
        Assert.Equal(12, files.LoadCircles().Count);
    }

    [Fact]
    public void 絵は種類ごとに番号を付けて置き_投稿の_URL_は移しても付いてくる()
    {
        var root = Directory.CreateTempSubdirectory("comike").FullName;
        try
        {
            var files = new ComikeFiles(root, "C109");
            string Put(ComikePictureKind kind, long id, string? source = null)
            {
                var path = files.NextPicturePath(kind, id);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
                files.SetSource(path, source);
                return path;
            }
            Assert.Empty(files.CountPictures());
            Put(ComikePictureKind.Cut, 7);
            var one = Put(ComikePictureKind.Menu, 7, "https://x.com/fic/status/1234567890");
            var two = Put(ComikePictureKind.Menu, 7);
            Put(ComikePictureKind.Menu, 70); // 番号の頭が同じ、別のサークル
            Assert.Equal([one, two], files.PicturesOf(ComikePictureKind.Menu, 7));
            Assert.Equal(["7-1.jpg", "7-2.jpg"], files.PicturesOf(ComikePictureKind.Menu, 7).Select(Path.GetFileName));

            var moved = files.MovePicture(one, ComikePictureKind.New, 7);
            Assert.Equal(("7-1.jpg", "new", "https://x.com/fic/status/1234567890", null), (Path.GetFileName(moved), Path.GetFileName(Path.GetDirectoryName(moved)), files.SourceOf(moved), files.SourceOf(one)));
            Assert.Equal(new() { [(ComikePictureKind.Cut, 7)] = 1, [(ComikePictureKind.Menu, 7)] = 1, [(ComikePictureKind.New, 7)] = 1, [(ComikePictureKind.Menu, 70)] = 1 }, files.CountPictures());
            Assert.True(files.HasSource("1234567890"));
            File.Delete(moved);
            Assert.False(files.HasSource("1234567890")); // 消した絵の投稿は、また入れられる
            Assert.EndsWith("7-3.jpg", files.NextPicturePath(ComikePictureKind.Menu, 7)); // 消した番号に、あとの絵を入れない
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    /// <summary>前に「サンプル」として入れた絵は、動かさずに新刊に続ける（2026-12-31 ユーザー希望「新刊とサンプルは一緒にして」）。</summary>
    [Fact]
    public void 前に入れたサンプルの絵は新刊に続ける()
    {
        var root = Directory.CreateTempSubdirectory("comike").FullName;
        try
        {
            var files = new ComikeFiles(root, "C109");
            string Put(string folder, string name)
            {
                var path = Path.Combine(root, "C109", folder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, folder);
                return path;
            }
            var old = new[] { Put("samples", "7-1.jpg"), Put("samples", "7-2.jpg") };
            Put("samples", "8-1.jpg");
            Assert.EndsWith(Path.Combine("new", "7-1.jpg"), files.NextPicturePath(ComikePictureKind.New, 7)); // 番号は、置き場所ごと
            var now = Put("new", "7-1.jpg");
            files.SetSource(old[1], "https://x.com/fic/status/1234567890");

            Assert.Equal([now, .. old], files.PicturesOf(ComikePictureKind.New, 7));
            Assert.Equal(new() { [(ComikePictureKind.New, 7)] = 3, [(ComikePictureKind.New, 8)] = 1 }, files.CountPictures());
            Assert.Equal((now, old[1], null), (files.PictureAt(ComikePictureKind.New, 7, 1), files.PictureAt(ComikePictureKind.Sample, 7, 2), files.PictureAt(ComikePictureKind.New, 7, 2)));
            Assert.All(new[] { ComikePictureKind.New, ComikePictureKind.Sample }, k => Assert.Equal("新刊", ComikeFiles.NameOf(k)));

            var moved = files.MovePicture(old[1], ComikePictureKind.Menu, 7);
            Assert.Equal(("menus", "https://x.com/fic/status/1234567890"), (Path.GetFileName(Path.GetDirectoryName(moved)), files.SourceOf(moved)));
            Assert.Equal([now, old[0]], files.PicturesOf(ComikePictureKind.New, 7));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void 投稿の_URL_は書き方が違っても読める()
    {
        var found = PostLink.Find("""
            https://x.com/fic_a/status/1000000001?s=20 と https://twitter.com/fic_b/status/1000000002/photo/2
            mobile.twitter.com/fic_c/statuses/1000000003、https://x.com/i/web/status/1000000004 https://fxtwitter.com/fic_d/status/1000000005
            https://x.com/fic_a/status/1000000001/photo/1 https://x.com/fic_a https://notx.com/fic_e/status/1000000009 https://example.com/status/1000000010
            """);
        Assert.Equal([("fic_a", "1000000001"), ("fic_b", "1000000002"), ("fic_c", "1000000003"), (null, "1000000004"), ("fic_d", "1000000005")], found.Select(t => (t.User, t.Id)));
        Assert.Equal(["https://x.com/fic_a/status/1000000001", "https://x.com/i/status/1000000004"], new[] { found[0].Url, found[3].Url });
        Assert.Empty(PostLink.Find(null));
    }

    [Fact]
    public void pixiv_の作品の_URL_も_X_の投稿と混ぜて読める()
    {
        var found = PostLink.Find("""
            https://www.pixiv.net/artworks/1000001#3 https://x.com/fic_a/status/1000000001 https://www.pixiv.net/en/artworks/1000002?p=1
            https://www.pixiv.net/member_illust.php?mode=medium&illust_id=1000003、pixiv.net/i/1000004 https://www.phixiv.net/artworks/1000005
            https://www.pixiv.net/artworks/1000001 https://www.pixiv.net/users/1000006/artworks https://www.pixiv.net/novel/show.php?id=1000007 https://notpixiv.net/artworks/1000008
            """);
        Assert.Equal(["pixiv:1000001", "1000000001", "pixiv:1000002", "pixiv:1000003", "pixiv:1000004", "pixiv:1000005"], found.Select(t => t.Key));
        Assert.Equal("https://www.pixiv.net/artworks/1000005", found[^1].Url);
        Assert.Equal([ComikePictureKind.New, ComikePictureKind.New], PostLink.GuessKinds("架空の絵", 2, ComikePictureKind.New));
        Assert.Equal([ComikePictureKind.Menu, ComikePictureKind.Menu], PostLink.GuessKinds("お品書き", 2, ComikePictureKind.New));
    }

    /// <summary>X の投稿の番号には日時が入っている。まとめて入れるのは、その回の前後の、お品書き・新刊の投稿だけ。</summary>
    [Theory]
    [InlineData("【C109】お品書きです", "2026-12-27", true)]
    [InlineData("新刊の表紙です", "2026-11-05", true)]
    [InlineData("サンプル（1/2）", "2027-01-05", true)]
    [InlineData("お品書きです", "2026-08-10", false)] // 前の回
    [InlineData("次の回のお品書き", "2027-02-01", false)]
    [InlineData("今日の落書き", "2026-12-27", false)]
    [InlineData("", "2026-12-27", false)]
    public void その回の投稿だけを選ぶ(string text, string day, bool expected)
    {
        var at = new DateTimeOffset(DateOnly.Parse(day, System.Globalization.CultureInfo.InvariantCulture), new(12, 0), TimeSpan.Zero);
        var post = PostLink.Find($"https://x.com/a/status/{(at.ToUnixTimeMilliseconds() - 1_288_834_974_657) << 22}")[0];
        Assert.Equal(at, post.PostedAt);
        Assert.Equal(expected, post.IsFor(Comike.Event("C109"), text));
        Assert.Null(PostLink.Find("https://www.pixiv.net/artworks/1000001")[0].PostedAt);
    }

    [Theory]
    [InlineData("C109 お品書きです！", "Menu,Menu")]
    [InlineData("【おしながき】新刊1、既刊2", "Menu,New")]
    [InlineData("新刊のサンプルです（1/2）", "New,New,New")]
    [InlineData("お品書きと新刊サンプル", "Menu,New,New,New")]
    [InlineData("本文サンプル", "New,New")]
    [InlineData("表紙ができました", "New")]
    [InlineData("よろしくお願いします", "Menu")]
    public void 投稿の文から絵の種類の見当を付ける(string text, string expected)
    {
        var kinds = expected.Split(',').Select(k => Enum.Parse<ComikePictureKind>(k)).ToList();
        Assert.Equal(kinds, PostLink.GuessKinds(text, kinds.Count));
    }
}
