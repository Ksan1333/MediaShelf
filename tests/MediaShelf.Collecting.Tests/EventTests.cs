using System.Net;
using System.Text;
using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>コミケ以外の即売会（2026-12-23）。名前・アカウントはすべて架空。</summary>
public class EventTests
{
    sealed class Site(Func<string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public Encoding Encoding { get; init; } = Encoding.UTF8;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            var (status, body) = answer(request.RequestUri.ToString());
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body, Encoding, "text/html"), RequestMessage = request });
        }
    }

    static ComikeCircle Circle(string name, string author = "", string? x = null, string? pixiv = null, string place = "A01a") =>
        new(CircleListReader.IdOf(name + author), 1, "all", place, name, author, "") { X = x, Pixiv = pixiv };

    // ───────────── 一覧を読む ─────────────

    [Fact]
    public void コミティアの形の表を読む()
    {
        var list = CircleListReader.Read("""
            <table><tr><th>スペース</th><th>サークル名（ペンネーム）</th></tr>
            <tr><td>む56b</td><td><a href="https://x.com/fic_one">架空工房（架空太郎）</a></td></tr>
            <tr><td>Ａ01ａ</td><td>かっこ（仮）の会（架空花子）</td></tr>
            <tr><td>に03a</td><td><a href="https://fiction.example/">さんぽ（架空次郎）</a></td></tr></table>
            """);
        Assert.Equal([("む56b", "架空工房", "架空太郎", "fic_one"), ("A01a", "かっこ（仮）の会", "架空花子", null), ("に03a", "さんぽ", "架空次郎", null)],
            list.Select(c => (c.Place, c.Name, c.Author, c.X)));
        Assert.Equal("https://fiction.example/", list[2].Url);
    }

    [Fact]
    public void 例大祭の形のデータを読む()
    {
        var list = CircleListReader.Read("""
            <script>var other = [{"a":1}]; const data = [
            {"space":"<span class='is-hidden'>001ab<\/span>アナログ01ab","circlename":"<span class='is-hidden'>0151<\/span>架空&amp;楽団","circlenamekana":"カクウ","penname":"架空太郎","pennamekana":"タロウ","web":"https:\/\/fiction.example\/","pixiv":"1234567","twitter":"@fic_two","":""},
            {"space":"へ28b","circlename":"架空の本棚","circlenamekana":"","penname":"","pennamekana":"","web":"","pixiv":"","twitter":"","":""}];</script>
            """);
        Assert.Equal([("アナログ01ab", "架空&楽団", "架空太郎", "fic_two", "1234567", "https://fiction.example/"), ("へ28b", "架空の本棚", "", null, null, null)],
            list.Select(c => (c.Place, c.Name, c.Author, c.X, c.Pixiv, c.Url)));
    }

    [Fact]
    public void 並んだ文字と_写した表と_場所のない一覧を読む()
    {
        var lines = CircleListReader.Read("<dl><dt>A-01a</dt><dd>架空の音</dd><dd><a href='https://x.com/fic_three'>X</a></dd><dt>ク-03x</dt><dd>架空の弦</dd></dl>");
        Assert.Equal([("A01a", "架空の音", "fic_three"), ("ク03x", "架空の弦", null)], lines.Select(c => (c.Place, c.Name, c.X)));

        var copied = CircleListReader.Read("スペース\tサークル名\tペンネーム\tX\nA01a\t架空工房\t架空太郎\t@fic_one\nA01b\t架空の本棚\t架空花子\t");
        Assert.Equal([("A01a", "架空工房", "架空太郎", "fic_one"), ("A01b", "架空の本棚", "架空花子", null)], copied.Select(c => (c.Place, c.Name, c.Author, c.X)));

        // 表計算の書き出し: 「"」で囲んだ中の「,」では分けない
        var sheet = CircleListReader.Read("スペース,サークル名,ペンネーム\nA01a,\"架空工房, 別館\",架空太郎\nA01b,\"架空の\"\"本棚\"\"\",架空花子\nA02a, \"架空の灯, 本店\", 架空次郎\n");
        Assert.Equal([("A01a", "架空工房, 別館", "架空太郎"), ("A01b", "架空の\"本棚\"", "架空花子"), ("A02a", "架空の灯, 本店", "架空次郎")], sheet.Select(c => (c.Place, c.Name, c.Author)));
        var typed = CircleListReader.Read("A01a 架空工房\nA01b 架空の本棚");
        Assert.Equal([("A01a", "架空工房"), ("A01b", "架空の本棚")], typed.Select(c => (c.Place, c.Name)));

        var early = CircleListReader.Read("<table><tr><th>サークル名</th><th>フリガナ</th><th>twitter</th><th>Pixiv</th></tr><tr><td>架空工房</td><td>カクウ</td><td>@fic_one</td><td></td></tr></table>");
        Assert.Equal([("", "架空工房", "fic_one")], early.Select(c => (c.Place, c.Name, c.X)));

        Assert.Empty(CircleListReader.Read("<p>第3回 12 月に開催します。</p><p>お楽しみに</p>"));
        Assert.Empty(CircleListReader.Read(""));
    }

    [Fact]
    public void 番号は_場所が決まっても変わらず_同じ名前の別のサークルとは分ける()
    {
        var before = CircleListReader.Read("スペース\tサークル名\tペンネーム\n\t架空工房\t架空太郎\n\t架空工房\t架空太郎\tx\n");
        var after = CircleListReader.Read("スペース\tサークル名\tペンネーム\nA01a\t架空工房\t架空太郎\nB02b\t架空工房\t架空太郎\n");
        Assert.Equal(before[0].Id, after[0].Id);
        Assert.Equal(2, after.Select(c => c.Id).Distinct().Count());
        Assert.All(after, c => Assert.InRange(c.Id, 1, (1L << 53) - 1)); // スマホの画面（JavaScript）で崩れない
    }

    // ───────────── 地図 ─────────────

    [Fact]
    public void 場所の番号から_机の重ならない地図を描く()
    {
        ComikeCircle[] circles = [Circle("一", place: "A01a"), Circle("二", place: "A01b"), Circle("三", place: "A06ab"), Circle("四", place: "む03a"), Circle("五", place: "東ア02a"), Circle("六", place: "")];
        var map = EventMap.Of(circles)!;
        Assert.Equal(["A", "む", "東ア"], map.Labels.Select(l => l.Text));
        Assert.Equal(6 + 3 + 2, map.Desks.Count);
        var parts = circles.Take(5).Select(c => map.Find(ComikePlace.Parse(c.Place)!, 1)!.Value).ToList();
        for (var i = 0; i < parts.Count; i++)
            for (var j = i + 1; j < parts.Count; j++)
                Assert.False(parts[i].X < parts[j].X + parts[j].Width && parts[j].X < parts[i].X + parts[i].Width && parts[i].Y < parts[j].Y + parts[j].Height && parts[j].Y < parts[i].Y + parts[i].Height, $"{i} と {j} が重なる");
        Assert.All(map.Desks, d => Assert.True(d.Rect.X >= 0 && d.Rect.Y >= 0 && d.Rect.X + d.Rect.Width <= map.View.Width && d.Rect.Y + d.Rect.Height <= map.View.Height));
        Assert.Null(EventMap.Of([Circle("七", place: "")]));
    }

    // ───────────── 作者との結び付け ─────────────

    static CreatorSummary Saved(Store store, string name, string? url = null, string[]? circles = null, string[]? aliases = null)
    {
        var id = store.SaveCreator(null, new(name, null, false, [], url is null ? [] : [CreatorAccounts.Parse(url)!], false, circles ?? [], aliases ?? []));
        return store.GetCreators().Single(c => c.Id == id);
    }

    [Fact]
    public void アカウント_サークル名_ペンネームの順に結び付け_食い違うものと同じ名前の人は結び付けない()
    {
        using var db = new TestDb();
        var account = Saved(db.Store, "架空一郎", "https://x.com/fic_one");
        var circle = Saved(db.Store, "架空二郎", circles: ["架空の本棚"]);
        var name = Saved(db.Store, "架空三郎(架空書店)");
        var alias = Saved(db.Store, "架空四郎", aliases: ["別名の四郎"]);
        var other = Saved(db.Store, "架空五郎", "https://x.com/fic_five", circles: ["架空の五番館"]);
        Saved(db.Store, "短い");
        Saved(db.Store, "同じ名前の人", "https://x.com/fic_a");
        Saved(db.Store, "同じ名前の人", "https://x.com/fic_b");
        ComikeCircle[] circles =
        [
            Circle("ちがう名前", "だれか", x: "FIC_ONE"), Circle("架空の本棚", "二郎"), Circle("新しい店", "架空三郎"), Circle("四番", "だれか、別名の四郎"),
            Circle("架空の五番館", "架空五郎", x: "someone_else"), Circle("短い会", "短い"), Circle("同名", "同じ名前の人"),
        ];
        Assert.Equal([(account.Id, EventMatchKind.Account), (circle.Id, EventMatchKind.Circle), (name.Id, EventMatchKind.Name), (alias.Id, EventMatchKind.Name)],
            EventMatcher.Match(db.Store.GetCreators(), circles).Select(m => (m.CreatorId, m.How)));
        Assert.DoesNotContain(EventMatcher.Match(db.Store.GetCreators(), circles), m => m.CreatorId == other.Id);
    }

    /// <summary>作者の 2 つ目からの X は、自己紹介に書いてあったほかの人のことがある。名前も合うときだけ結び付ける（2026-12-30 ユーザー指摘）。</summary>
    [Fact]
    public void TheSecondXAccount_LinksOnlyWhenTheNamesAgree()
    {
        using var db = new TestDb();
        CreatorSummary Two(string name, params string[] x) =>
            db.Store.SaveCreator(null, new(name, null, false, [], [.. x.Select(a => CreatorAccounts.Parse("https://x.com/" + a)!)], false)) is var id ? db.Store.GetCreators().Single(c => c.Id == id) : null!;
        var wrong = Two("架空の一人", "fic_main", "fic_friend");
        var right = Two("架空またたび(架空出版)", "fic_new", "fic_old");
        ComikeCircle[] circles = [Circle("ほかの人の店", "ほかの人", x: "fic_friend"), Circle("架空出版", "架空またたび", x: "fic_old"), Circle("別の名前の店", "だれか", x: "fic_main")];
        var matches = EventMatcher.Match(db.Store.GetCreators(), circles);
        Assert.Equal([(right.Id, "架空出版"), (wrong.Id, "別の名前の店")], matches.Select(m => (m.CreatorId, m.Circle.Name))); // 1 つ目の X なら、名前が違っても本人
        Assert.Null(ComikeCreators.Find(db.Store.GetCreators(), circles[0]));
        Assert.Equal(wrong.Id, ComikeCreators.Find(db.Store.GetCreators(), circles[2])!.Id);
    }

    /// <summary>2 日とも出る人には、両方の日のタグを付ける。あとで外したタグは、付け直さない（2026-12-30）。</summary>
    [Fact]
    public void ACreatorOnTwoDays_GetsTheTagsOfBoth()
    {
        using var db = new TestDb();
        var creator = Saved(db.Store, "架空七郎", "https://x.com/fic_seven");
        ComikeCircle[] circles = [Circle("七番館", x: "fic_seven"), Circle("七番館プラス", x: "fic_seven") with { Id = 78, Day = 3 }];
        void Link() => db.Store.SaveEventLinks("C109", EventMatcher.Match(db.Store.GetCreators(), circles), c => ComikeCreators.EventTags("C109", c));
        IReadOnlyList<string> Tags() => [.. db.Store.GetCreators().Single(c => c.Id == creator.Id).Tags.Order(StringComparer.Ordinal)];
        Link();
        Assert.Equal(["C109", "C109-1日目", "C109-3日目"], Tags());
        db.Store.SaveCreator(creator.Id, new(creator.Name, null, false, ["C109"], creator.Accounts, false));
        Link();
        Assert.Equal(["C109"], Tags());
    }

    /// <summary>同じサークルが 2 日とも出ているのは、同じ名前の別の人ではない。</summary>
    [Fact]
    public void ACircleOnTwoDays_IsLinkedByTheName()
    {
        using var db = new TestDb();
        var creator = Saved(db.Store, "架空六郎");
        ComikeCircle[] circles = [Circle("六番館", "架空六郎"), Circle("六番館", "架空六郎") with { Id = 77, Day = 2 }];
        Assert.Equal([creator.Id, creator.Id], EventMatcher.Match(db.Store.GetCreators(), circles).Select(m => m.CreatorId));
        Assert.Empty(EventMatcher.Match(db.Store.GetCreators(), [circles[0], circles[1] with { Name = "べつの店" }]));
    }

    [Fact]
    public void 結び付けると回のタグが付き_外したタグは付け直さず_違う人は覚えておく()
    {
        using var db = new TestDb();
        var creator = Saved(db.Store, "架空一郎", "https://x.com/fic_one");
        var circle = Circle("架空工房", "架空一郎", x: "fic_one");
        List<EventLink> Link(params ComikeCircle[] list) => db.Store.SaveEventLinks("COMITIA999", EventMatcher.Match(db.Store.GetCreators(), list), c => ComikeCreators.EventTags("COMITIA999", c));
        List<string> Tags() => [.. db.Store.GetCreators().Single().Tags];

        Assert.Equal(creator.Id, Assert.Single(Link(circle)).CreatorId);
        Assert.Equal(["COMITIA999"], Tags());
        Assert.Empty(Link(circle with { Place = "B09b" })); // 新しくはないが、場所は新しくなる
        Assert.Equal("B09b", Assert.Single(db.Store.GetEventLinks()).Circle.Place);

        db.Store.RejectEventLink(db.Store.GetEventLinks()[0], ["comitia999"]);
        Assert.Empty(Tags());
        Assert.Empty(Link(circle));
        Assert.Empty(db.Store.GetEventLinks());
        Assert.Empty(Tags());

        Assert.Single(Link(Circle("二つ目", x: "fic_one")));
        Assert.Empty(Link()); // 取りやめ
        Assert.Empty(db.Store.GetEventLinks());
    }

    [Fact]
    public void 作者を消す_まとめると_結び付けも付いていく()
    {
        using var db = new TestDb();
        var (one, two) = (Saved(db.Store, "架空一郎", "https://x.com/fic_one"), Saved(db.Store, "架空二郎", "https://x.com/fic_two"));
        db.Store.SaveEventLinks("COMITIA999", EventMatcher.Match(db.Store.GetCreators(), [Circle("一", x: "fic_one"), Circle("二", x: "fic_two")]), _ => []);
        db.Store.MergeCreators(two.Id, one.Id);
        Assert.Equal([one.Id, one.Id], db.Store.GetEventLinks().Select(l => l.CreatorId));
        db.Store.DeleteCreator(one.Id);
        Assert.Empty(db.Store.GetEventLinks());
    }

    // ───────────── 見に行く ─────────────

    static string Table(int count) => "<table>" + string.Concat(Enumerable.Range(1, count).Select(i => $"<tr><td>A{i:00}a</td><td>架空サークル{i}（架空の作者{i}）</td></tr>")) + "</table>";

    [Fact]
    public async Task コミティアと例大祭の新しい回を覚え_公開されたら一覧を取る()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "comike");
        var now = new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.FromHours(9));
        var (published, broken) = (false, false);
        var site = new Site(url => url switch
        {
            "https://www.comitia.co.jp/html/999.html" when broken => (HttpStatusCode.OK, "<p>終了しました</p>"),
            "https://www.comiket.co.jp/" => (HttpStatusCode.OK, "<b>コミックマーケット９９９</b>は、架空の会場にて2020年1月1日の１日間開催です"),
            "https://www.comitia.co.jp/" => (HttpStatusCode.OK, "<a href='html/998.html'>前</a><a href='html/999.html'>次</a>"),
            "https://www.comitia.co.jp/html/999.html" => (HttpStatusCode.OK, "<b>日程</b>：2027年2月21日（日）11:00～16:00<br><b>場所</b>：架空の会場 東1ホール"),
            "https://www.comitia.co.jp/history/999list.html" when published => (HttpStatusCode.OK, Table(30)),
            "https://reitaisai.com/" => (HttpStatusCode.OK, "<a href=\"/rts98\"></a><a href=\"/rts99\"></a><a href=\"/arts88\"></a>"),
            "https://reitaisai.com/rts99/" => (HttpStatusCode.OK, "<dt>日付</dt><dd>2027年5月5日（水・祝）10:30〜15:30（予定）</dd><dt>会場</dt><dd>架空ホール</dd>"),
            "https://reitaisai.com/arts88/" => (HttpStatusCode.OK, "<dt>日付</dt><dd>2025年10月4日（日）</dd>"),
            _ => (HttpStatusCode.NotFound, ""),
        });
        Task<EventCheck> Check(bool force = false) => new EventFinder(root, site, () => now).CheckAsync(force, CancellationToken.None);

        Assert.Equal((0, 0), (await Check()) is var first ? (first.Listed.Count, first.Failed.Count) : default);
        var events = ComikeFiles.EventsIn(root, new(2026, 12, 23));
        Assert.Equal([("COMITIA999", "コミティア999", "2027/2/21", "架空の会場 東1ホール"), ("例大祭99", "例大祭99", "2027/5/5", "架空ホール")], events.Select(e => (e.Id, e.Name, e.DateSpan, e.Venue!)));
        Assert.All(events, e => Assert.Null(e.ListedAt)); // 1 年以上前の秋季例大祭は、覚えない

        var asked = site.Asked.Count;
        published = true;
        now = now.AddHours(5);
        await Check();
        Assert.Equal(asked, site.Asked.Count); // 1 日に 1 回だけ
        now = now.AddHours(20);
        Assert.Equal("COMITIA999", Assert.Single((await Check()).Listed).Id);
        var files = new ComikeFiles(root, "COMITIA999");
        Assert.Equal((30, "架空の作者1", 30), (files.LoadCircles().Count, files.LoadCircles()[0].Author, files.LoadMap("all")!.Desks.Count));

        published = false; // ページが消えても、前の一覧は残す
        broken = true; // 回のページの形が変わっても、日付と会場は残す
        now = now.AddDays(4);
        Assert.Empty((await Check()).Listed);
        Assert.Equal(30, new ComikeFiles(root, "COMITIA999").LoadCircles().Count);
        Assert.Equal(("2027/2/21", "架空の会場 東1ホール"), new ComikeFiles(root, "COMITIA999").Info is var kept ? (kept.DateSpan, kept.Venue) : default);
    }

    [Fact]
    public async Task つながらない催しは_次にまた見に行く()
    {
        using var db = new TestDb();
        var site = new Site(url => url.Contains("comitia") ? (HttpStatusCode.InternalServerError, "") : (HttpStatusCode.OK, "<p>工事中</p>"));
        var finder = new EventFinder(Path.Combine(db.Folder, "comike"), site);
        Assert.Equal(["コミケ", "コミティア", "例大祭"], (await finder.CheckAsync(false, CancellationToken.None)).Failed);
        var asked = site.Asked.Count;
        await finder.CheckAsync(false, CancellationToken.None);
        Assert.Equal(asked * 2 - 1, site.Asked.Count); // 形が変わって読めなかったもの（コミケ）は、次の日に
    }

    /// <summary>公式サイトのトップの、実際の並び（2026-12-30 に確かめた）。</summary>
    [Fact]
    public void コミケの公式サイトから_回と日付と会場を読む()
    {
        var found = EventFinder.ComiketsIn("\nコミックマーケット１０９\nは、\n東京ビッグサイト\nにて2026年12月29日〜31日の３日間開催です\nコミックマーケット１１０\nは、\n東京ビッグサイト全館\nにて2027年8月14日〜15日の２日間開催です\n■C109の入場について■");
        Assert.Equal([("C109", "2026/12/29〜12/31", "東京ビッグサイト"), ("C110", "2027/8/14〜8/15", "東京ビッグサイト全館")], found.Select(e => (e.Id, e.DateSpan, e.Venue!)));
    }

    /// <summary>コミケラボがなくなっても（2026-12-30 に、ドメインがなくなっていた）、公式サイト（ISO-2022-JP）の次の回は覚える。見に行くのは 1 日に 1 回だけ。</summary>
    [Fact]
    public async Task コミケラボにつながらなくても_次の回を覚える()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "comike");
        var now = new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.FromHours(9));
        var site = new Site(url => url == "https://www.comiket.co.jp/" ? (HttpStatusCode.OK, "<p>コミックマーケット１０９</p>は、<b>東京ビッグサイト</b>にて2026年12月31日開催です<p>コミックマーケット１１０</p>は、<b>東京ビッグサイト全館</b>にて2027年8月14日～15日の２日間開催です")
            : url.StartsWith(Comike.SiteRoot, StringComparison.Ordinal) ? throw new HttpRequestException("架空のエラー") : (HttpStatusCode.NotFound, "")) { Encoding = Encoding.GetEncoding("iso-2022-jp") };
        int Asked() => site.Asked.Count(u => u.Contains("comiket.co.jp") || u.StartsWith(Comike.SiteRoot, StringComparison.Ordinal));

        Assert.DoesNotContain("コミケ", (await new EventFinder(root, site, () => now).CheckAsync(false, CancellationToken.None)).Failed);
        Assert.Equal(("2027/8/14〜8/15", "東京ビッグサイト全館", 2), new ComikeFiles(root, "C110").Info is var info ? (info.DateSpan, info.Venue, Asked()) : default);
        Assert.Equal((3, false), (new ComikeFiles(root, "C109").Info.DayCount, new ComikeFiles(root, "C109").HasInfo)); // 開催中の回は、サイトの書き方が変わっても日付を変えない
        now = now.AddHours(5);
        await new EventFinder(root, site, () => now).CheckAsync(false, CancellationToken.None);
        Assert.Equal(2, Asked());
        now = now.AddHours(20);
        await new EventFinder(root, site, () => now).CheckAsync(false, CancellationToken.None);
        Assert.Equal(4, Asked());
    }

    [Fact]
    public async Task コミケの次の回を覚え_コミケラボが次の回に替わったら取る()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "comike");
        var now = new DateTimeOffset(DateTime.Today.AddHours(9));
        DateOnly Day(int days) => DateOnly.FromDateTime(DateTime.Today).AddDays(days);
        var first = Day(40) is { Month: 12, Day: 31 } last ? last.AddDays(1) : Day(40); // 年をまたぐ回はない
        var second = first.AddDays(1);
        const string map = """{"vb":[0,0,100,100],"S":10,"c":[[0,0,10,20,"ア",1,1,0,0,""]]}""";
        static string Rows(int from) => $$"""{"genres":[],"origins":[],"rows":[{{string.Join(',', Enumerable.Range(from, 10).Select(i => $"[{i},\"架空{i}\",\"\",\"東ア{i % 90 + 1:00}a\",0,0,0,[],0,0]"))}}]}""";
        var (top, start, halls) = ("<a href=\"/c109/\">", 100, new[] { "east123", "east7", "west12", "south12" });
        var site = new Site(url =>
        {
            if (url == "https://www.comiket.co.jp/") return (HttpStatusCode.OK, $"コミックマーケット１１０</b>は、<b>架空の会場</b>にて{first:yyyy年M月d日}・{second:M月d日}の２日間開催です");
            if (url == "https://comicmarket-labo.com/") return (HttpStatusCode.OK, top);
            var file = url.Split('/')[^1];
            var hall = Array.FindIndex(halls, h => file == h + ".json" || file.StartsWith(h + "-d", StringComparison.Ordinal));
            return !url.StartsWith("https://comicmarket-labo.com/data/", StringComparison.Ordinal) || hall < 0 ? (HttpStatusCode.NotFound, "")
                : url.Contains("/maps/") ? (HttpStatusCode.OK, map) : (HttpStatusCode.OK, Rows(start + hall * 100 + (file[^6] - '0') * 10));
        });
        await new ComikeFiles(root, "C109", site).FetchAsync(false, null, CancellationToken.None);
        async Task<IReadOnlyList<ComikeEvent>> Check(int days)
        {
            now = now.AddDays(days);
            return (await new EventFinder(root, site, () => now).CheckAsync(false, CancellationToken.None)).Listed;
        }
        int Data() => site.Asked.Count(u => u.Contains("/data/"));

        // コミケラボがまだ前の回: 回だけを覚え、データは取りに行かない
        var asked = Data();
        Assert.Empty(await Check(0));
        Assert.Equal(("架空の会場", 2, false, asked), (new ComikeFiles(root, "C110").Info.Venue, new ComikeFiles(root, "C110").Info.DayCount, new ComikeFiles(root, "C110").HasData, Data()));

        // トップだけが先に次の回になった: 前の回と同じ中身は、次の回のものにしない
        top = "<a href=\"/c109/\"></a><a href=\"/c110/\"></a>";
        Assert.Empty(await Check(1));
        Assert.False(new ComikeFiles(root, "C110").HasData);

        // 替わったら取る。ホールは、配置図のあるもの
        (start, halls) = (5000, ["east123", "east456", "west12", "west34", "south12"]);
        Assert.Equal(("C110", 100), Assert.Single(await Check(1)) is var got ? (got.Id, got.CircleCount) : default);
        var files = new ComikeFiles(root, "C110");
        Assert.Equal(["東1・2・3ホール", "東4・5・6ホール", "西1・2ホール", "西3・4ホール", "南1・2ホール", "企業ブース"], files.Info.Halls.Select(h => h.Name));
        Assert.Equal((true, 100, 2), (files.HasData, files.LoadCircles().Count, files.LoadCircles().Max(c => c.Day)));
        Assert.NotNull(files.LoadMap("west34"));

        // 前の回を取り直しても、次の回の中身で上書きしない
        var old = new ComikeFiles(root, "C109", site).LoadCircles().Select(c => c.Id).ToList();
        halls = ["east123", "east7", "west12", "south12"];
        await Assert.ThrowsAsync<ComikeNotReadyException>(() => new ComikeFiles(root, "C109", site).FetchAsync(true, null, CancellationToken.None));
        Assert.Equal(old, new ComikeFiles(root, "C109").LoadCircles().Select(c => c.Id));

        // 開催の直前からは、取り直さない（スマホに保存した一覧を、会場で古い版にしない）
        asked = Data();
        now = new DateTimeOffset(first.AddDays(-1).ToDateTime(new(9, 0)));
        Assert.Empty(await Check(0));
        Assert.Equal(asked, Data());
    }

    [Fact]
    public async Task どんな催しも_ページか写した文字から足せる()
    {
        using var db = new TestDb();
        var root = Path.Combine(db.Folder, "comike");
        var finder = new EventFinder(root, new Site(url => url.Contains("empty") ? (HttpStatusCode.OK, "<p>準備中</p>") : (HttpStatusCode.OK, "<h1>2027年3月6日（土）・7日（日）</h1>" + Table(3))));
        var id = finder.NewId("架空 オンリー/#5");
        Assert.Equal("架空オンリー5", id);
        var saved = await finder.AddFromPageAsync(new(id, []) { Name = "架空オンリー 5", ListUrl = "https://fiction.example/list" }, CancellationToken.None);
        Assert.Equal(("2027/3/6〜3/7", 3, 2), (saved.DateSpan, saved.CircleCount, saved.DayCount));
        Assert.Equal("架空オンリー5-2", finder.NewId("架空オンリー5"));
        Assert.StartsWith("催し", finder.NewId("C120")); // コミケの回とは混ぜない
        Assert.StartsWith("催し", finder.NewId("CON"));
        // 40 字で切った所が「.」や絵文字の真ん中だと、作ったフォルダーの名前と違ってしまう
        foreach (var name in new[] { new string('あ', 39) + ".5 春の回", new string('あ', 39) + "🍑春の回" })
        {
            var cut = finder.NewId(name);
            Directory.CreateDirectory(Path.Combine(root, cut));
            Assert.Contains(cut, new DirectoryInfo(root).EnumerateDirectories().Select(d => d.Name));
            Assert.Equal(cut, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(cut)));
        }
        Assert.StartsWith("催し", finder.NewId("../.."));

        await Assert.ThrowsAsync<FormatException>(() => finder.AddFromPageAsync(new("x", []) { ListUrl = "https://fiction.example/empty" }, CancellationToken.None));
        await Assert.ThrowsAsync<FormatException>(() => finder.AddFromPageAsync(new("x", []) { ListUrl = "https://webcatalog.circle.ms/list" }, CancellationToken.None));
        await Assert.ThrowsAsync<FormatException>(() => finder.AddFromPageAsync(new("x", []) { ListUrl = "file:///C:/secret.txt" }, CancellationToken.None));
        Assert.False(Directory.Exists(Path.Combine(root, "x")));
        Assert.Equal(2, finder.AddFromText(new("写した催し", []), "A01a 架空工房\nA01b 架空の本棚").CircleCount);
    }

    [Theory]
    [InlineData("日時 2026年12月13日（日）11:00～16:00", "2026/12/13")]
    [InlineData("2027/3/6(土)〜7(日)", "2027/3/6〜3/7")]
    [InlineData("2027年3月31日〜4月1日", "2027/3/31〜4/1")]
    [InlineData("2027-05-05", "2027/5/5")]
    [InlineData("未定", "")]
    public void 日付を読む(string text, string expected) => Assert.Equal(expected, new ComikeEvent("x", EventFinder.DatesIn(text)).DateSpan);

    [Fact]
    public void 古いサイトの文字コードも読む()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding("shift_jis").GetBytes("<meta charset=\"Shift_JIS\"><p>架空工房</p>");
        Assert.Contains("架空工房", EventFinder.Decode(bytes, null));
        Assert.Contains("架空工房", EventFinder.Decode(bytes, "\"shift_jis\""));
    }
}
