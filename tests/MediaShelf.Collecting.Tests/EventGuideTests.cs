using System.Text;

namespace MediaShelf.Collecting.Tests;

/// <summary>コミケのお役立ち情報：ページの本文の取り出しと、読んで残すところ（ページは架空）。</summary>
public sealed class EventGuideTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("guide").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private const string Nav = """
        <nav class="g-snav"><ul><li><a href="/comiket/">総合ガイド</a></li><li><a href="/demo-entry/">入場チケット</a></li><li><a href="/demo-cold/#top">寒さ対策</a></li>
        <li><a href="/demo-booth/">企業ブース</a></li></ul><a href="/comiket/my/">マイページ</a></nav>
        """;

    private static string Page(string title, string body, string nav = Nav) => $"""
        <!DOCTYPE html><html><head><title>{title} | 見本のサイト</title><meta property="article:modified_time" content="2026-12-01T09:00:00+09:00"></head>
        <body><nav><a href="/comiket/">特集</a><a href="/a/">あ</a><a href="/b/">い</a><a href="/c/">う</a><a href="/d/">え</a></nav>
        <main><article class="post">{nav}<h1>見本の<wbr><span class="nobr">{title}</span></h1>{body}
        <aside>宣伝の欄</aside><script>alert("<p>出してはいけない</p>")</script></article></main></body></html>
        """;

    private static GuidePage Read(string body) => EventGuideReader.Read(Page("題名", body), new Uri("https://akihabara-bc.jp/demo-entry/"));

    [Fact]
    public void Read_KeepsOnlyTheText()
    {
        var page = Read("""
            <!-- <p>書きかけ</p> --><p class="g-kicker">Guide</p><p>最終更新：<time datetime="2026-12-20T18:30+09:00">12月20日 18:30</time></p>
            <p id="first">入場は<strong>10:30</strong>から &amp; 当日は<a href="/demo-cold/#coat">寒さ対策</a>も。<span class="g-date-en">Dec 29</span><button>保存</button></p>
            <p hidden>隠した文</p><ul><li>券<ul><li>前売り</li></ul></li><li>身分証</li></ul><ol><li>並ぶ</li><li>入る</li></ol><img src="/ad.jpg" alt="">
            """);

        Assert.Equal("見本の題名", page.Title);
        Assert.Equal("demo-entry", page.Slug);
        Assert.Equal(new DateTimeOffset(2026, 12, 20, 18, 30, 0, TimeSpan.FromHours(9)), page.Updated);
        Assert.Equal(["p0:入場は10:30から & 当日は寒さ対策も。", "li0:券", "li1:前売り", "li0:身分証", "li0:1.並ぶ", "li0:2.入る"], page.Blocks.Select(b => $"{b.Kind}{b.Level}:{b.Mark}{b.Text}"));
        Assert.Equal(["first"], page.Blocks[0].Ids!);
        Assert.Contains(new GuideRun("10:30", null, true), page.Blocks[0].Runs!);
        Assert.Contains(new GuideRun("寒さ対策", "https://akihabara-bc.jp/demo-cold/#coat"), page.Blocks[0].Runs!);
    }

    [Fact]
    public void Read_MakesBoxesFoldsTablesAndPictures()
    {
        var page = Read("""
            <h2>ブース</h2><p class="g-warn">列に注意</p><div class="g-notice"><p>1 つ目</p><p>2 つ目</p></div>
            <div class="g-list"><article class="g-card" id="booth-a"><h3>見本の会社</h3><p><span>西3</span><span>1111番</span></p><p><span class="g-k">開演</span><span class="g-vh">：</span>舞台<span class="g-vh">：本人のページ</span></p>
              <div class="in-card"><details class="d"><summary>出演 2人</summary></details><div class="body"><ul><li>架空の人</li></ul></div></div></article></div>
            <details><summary>目次</summary><nav><a href="#x">あ</a></nav></details>
            <div class="scroll"><table><caption>時刻</caption><thead><tr><th colspan="2">券</th><th>時刻</th></tr></thead><tbody><tr><td>午前<td>A<td>11:00<br>から</tbody></table></div>
            <figure class="g-card"><img src="/pic/1.webp?w=800" alt="会場の写真"><figcaption>会場（参考）</figcaption></figure>
            <section id="walk"><figure><svg role="img"><title>駅からの図</title><text>やぐら橋</text></svg><figcaption>実線は歩道</figcaption></figure></section>
            """);

        Assert.Equal(["h", "note", "note", "card", "p", "table", "img", "map", "p"], page.Blocks.Select(b => b.Kind));
        Assert.Equal("列に注意", page.Blocks[1].Text);
        Assert.Equal(["1 つ目", "2 つ目"], page.Blocks[2].Blocks!.Select(b => b.Text));
        var card = page.Blocks[3];
        Assert.Equal(["booth-a"], card.Ids!);
        Assert.Equal(["h:見本の会社", "p:西3 1111番", "p:開演：舞台", "fold:出演 2人"], card.Blocks!.Select(b => $"{b.Kind}:{b.Text}"));
        Assert.Equal("架空の人", Assert.Single(card.Blocks![3].Blocks!).Text);
        Assert.Contains("架空の人", card.AllText());
        Assert.Equal("券2,時刻1|午前1,A1,11:00\nから1", string.Join('|', page.Blocks[5].Rows!.Select(r => string.Join(',', r.Select(c => $"{string.Concat(c.Runs.Select(x => x.Text))}{c.Across}")))));
        Assert.Equal(("https://akihabara-bc.jp/pic/1.webp?w=800", "会場の写真", "会場（参考）"), (page.Blocks[6].Image, page.Blocks[6].Alt, page.Blocks[6].Text));
        Assert.Equal(("駅からの図", "https://akihabara-bc.jp/demo-entry/#walk"), (page.Blocks[7].Text, page.Blocks[7].Url));
    }

    [Theory]
    [InlineData("")]
    [InlineData("<")]
    [InlineData("<main><p>とちゅう")]
    [InlineData("<main></p></div><a href=\"javascript:alert(1)\">押す</a><p title='x")]
    public void Read_SurvivesBrokenPages(string html)
    {
        var page = EventGuideReader.Read(html, new Uri("https://akihabara-bc.jp/x/"));

        Assert.DoesNotContain(page.Blocks.SelectMany(b => b.Runs ?? []), r => r.Url is not null);
    }

    [Fact]
    public void Read_SurvivesVeryDeepPages()
    {
        var page = EventGuideReader.Read("<main>" + string.Concat(Enumerable.Repeat("<div>", 50_000)) + "底", new Uri("https://akihabara-bc.jp/x/"));

        Assert.Equal("底", Assert.Single(page.Blocks).Text);
    }

    [Fact]
    public void Files_RejectNamesThatLeaveTheFolder()
    {
        var files = new EventGuideFiles(_folder);

        Assert.All(["../a", "a/b", "", "A", @"..\a", "a.json"], name => Assert.Null(files.PagePath(name)));
        Assert.All(["../a", "a", ""], name => Assert.Null(files.PicturePath(name)));
        Assert.Null(files.LoadPage("../guide"));
        Assert.Empty(files.Load().Pages);
    }

    private sealed class Site(Dictionary<string, string> pages) : IGuideWeb
    {
        public List<string> Asked { get; } = [];

        public Task<string> PageAsync(Uri url, CancellationToken ct)
        {
            Asked.Add(url.AbsolutePath);
            return pages.TryGetValue(url.AbsolutePath, out var body) ? Task.FromResult(body) : throw new FormatException("サイトが断りました。");
        }

        public Task<byte[]?> PictureAsync(Uri url, CancellationToken ct) => Task.FromResult(pages.TryGetValue(url.AbsolutePath, out var body) ? Encoding.UTF8.GetBytes(body) : null);
    }

    private static Dictionary<string, string> Guide() => new()
    {
        ["/comiket/"] = Page("総合", "<p>はじめに</p>"),
        ["/demo-entry/"] = Page("入場", "<p>券の話</p><figure><img src=\"/pic/a.webp\" alt=\"絵\"></figure>"),
        ["/demo-cold/"] = Page("寒さ", "<p>上着の話</p>"),
        ["/demo-booth/"] = Page("ブース", "<p>会社の話</p>"),
        ["/comiket-2025-summer-beginner-guide/"] = Page("夏", "<p>暑さの話</p>", nav: ""),
        ["/comiket-participation-akihabara-circle/"] = Page("本", "<p>本の話</p>", nav: ""),
        ["/vr-comiket/"] = Page("VR", "<p>呼び方の話</p>", nav: ""),
        ["/pic/a.webp"] = "絵の中身",
    };

    [Fact]
    public async Task Finder_KeepsEveryPageAndPicture_AndKeepsTheOldOneWhenAPageFails()
    {
        var site = new Site(Guide());
        var files = new EventGuideFiles(_folder);
        var at = new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.FromHours(9));

        var index = await new EventGuideFinder(files, site, () => at).ReadAsync(null, CancellationToken.None);

        Assert.Equal(["comiket:総合ガイド", "demo-entry:入場チケット", "demo-cold:寒さ対策", "demo-booth:企業ブース"], index.Pages.Where(p => !p.IsOld).Select(p => $"{p.Slug}:{p.Label}"));
        Assert.Equal(3, index.Pages.Count(p => p.IsOld));
        Assert.DoesNotContain("/comiket/my/", site.Asked);
        Assert.Equal(7, site.Asked.Count); // 同じページは 2 回読まない
        Assert.Equal((at, ""), (index.CheckedAt!.Value, index.Error));
        Assert.Equal("券の話", files.LoadPage("demo-entry")!.Blocks[0].Text);
        var picture = files.PicturePath(EventGuideFiles.PictureName("https://akihabara-bc.jp/pic/a.webp"))!;
        Assert.Equal("絵の中身", await File.ReadAllTextAsync(picture));

        var broken = Guide();
        broken.Remove("/demo-entry/");
        broken["/demo-cold/"] = Page("寒さ", "<p>新しい上着の話</p>");
        var next = await new EventGuideFinder(files, new Site(broken), () => at.AddDays(1)).ReadAsync(null, CancellationToken.None);

        Assert.Equal("券の話", files.LoadPage("demo-entry")!.Blocks[0].Text);
        Assert.Equal((at, "入場チケットを読めませんでした。"), (next.CheckedAt!.Value, next.Error));
        Assert.Equal(index.Pages[1], next.Pages[1]);
        Assert.NotEqual(index.Pages[2].Version, next.Pages[2].Version);
        Assert.True(File.Exists(picture));
        Assert.Equal(next.Pages, files.Load().Pages);
    }

    [Fact]
    public async Task Finder_WhenTheSiteRefuses_KeepsWhatItHas()
    {
        var files = new EventGuideFiles(_folder);
        files.SavePage(new("demo", "https://akihabara-bc.jp/demo/", "前の", null, [new(GuideKinds.Text) { Runs = [new("前の文")] }]));
        files.Save(new([new("demo", "https://akihabara-bc.jp/demo/", "前の", "前の", false, null, "1")]));

        var index = await new EventGuideFinder(files, new Site([])).ReadAsync(null, CancellationToken.None);

        Assert.Single(index.Pages);
        Assert.Equal("サイトが断りました。", index.Error);
        Assert.NotNull(files.LoadPage("demo"));
    }
}
