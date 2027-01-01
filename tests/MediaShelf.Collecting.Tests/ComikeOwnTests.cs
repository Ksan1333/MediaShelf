using System.Net;
using System.Text;

namespace MediaShelf.Collecting.Tests;

/// <summary>コミケラボの一覧のない回（C110 から）：公式の地図のページと、自分で入れたサークル（名前・場所は架空）。</summary>
public class ComikeOwnTests
{
    sealed class Site(Func<string, string?> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.ToString());
            var body = answer(request.RequestUri.ToString());
            return Task.FromResult(new HttpResponseMessage(body is null ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body ?? "", Encoding.UTF8, "text/html"), RequestMessage = request });
        }
    }

    const string Top = "コミックマーケット１１０は、架空の会場にて2027年8月14日〜15日の２日間開催です";
    const string MapPage = "https://www.comiket.co.jp/info-a/C110/C110CtlgMap.html";
    const string Maps = """
        <a href="https://www.comiket.co.jp/info-a/C110/C110Map_e456_B4.pdf">東456</a> <a href='C110Map_w12_B4.pdf'>西12</a>
        <a href="https://www.comiket.co.jp/info-a/C110/C110Map_all_B4.pdf">全地区</a> <a href="https://example.com/C110Map_s12_B4.pdf">ほかのサイト</a> <a href="C110Map_n9_B4.pdf">知らないホール</a>
        """;

    static ComikeMap MapOf(params string[] blocks) => new(new(0, 0, 100, 100), 8,
        [.. blocks.SelectMany((b, i) => Enumerable.Range(1, 20).Select(n => new ComikeDesk(new(i * 20, n * 8, 12, 8), b, n, true, false, false, "")))], [], [], [], [], []) { Meter = 4.8 };

    static ComikeCircle Circle(long id, string place, string name, int day = 1) => new(id, day, "", place, name, "", "");

    [Fact]
    public async Task OfficialMaps_AreLookedForFrom40DaysBefore_OnceADay()
    {
        using var db = new TestDb();
        var now = new DateTimeOffset(2027, 7, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var published = false;
        var site = new Site(url => url == "https://www.comiket.co.jp/" ? Top : url == MapPage && published ? Maps : null);
        EventFinder Finder() => new(db.Folder, site, () => now);
        int Asked() => site.Asked.Count(u => u == MapPage);

        await Finder().CheckAsync(false, default);
        Assert.Equal(0, Asked()); // 44 日前
        now = now.AddDays(5);
        await Finder().CheckAsync(false, default);
        await Finder().CheckAsync(false, default);
        Assert.Equal(1, Asked());
        Assert.Null(new ComikeFiles(db.Folder, "C110").Info.MapUrl);
        (now, published) = (now.AddDays(1), true);
        await Finder().CheckAsync(false, default);
        Assert.Equal(MapPage, new ComikeFiles(db.Folder, "C110").Info.MapUrl);
        now = now.AddDays(1);
        await Finder().CheckAsync(false, default);
        Assert.Equal(2, Asked()); // 見つけたあとは、もう見に行かない
        Assert.DoesNotContain(site.Asked, u => u.EndsWith(".pdf", StringComparison.Ordinal)); // PDF は、押したときだけ

        var maps = await Finder().FindMapsAsync("C110", default);
        Assert.Equal([("east456", "https://www.comiket.co.jp/info-a/C110/C110Map_e456_B4.pdf"), ("west12", "https://www.comiket.co.jp/info-a/C110/C110Map_w12_B4.pdf")], maps.Select(m => (m.Hall.Key, m.Url)));
    }

    [Fact]
    public void OwnCircles_GoToTheHallOfTheirBlock_EvenIfTheMapComesLater()
    {
        using var db = new TestDb();
        ComikeFiles Files() => new(db.Folder, "C110");
        Assert.False(Files().HasData);
        Files().AddCircles([Circle(1, "東ア12a", "架空サークル"), Circle(2, "西け44b", "架空の海", day: 2), Circle(3, "場所なし", "入らない")]);

        Assert.True(Files() is { HasData: true, HasWholeList: false });
        Assert.Equal(["east", "west"], Files().Info.ListedHalls.Select(h => h.Key));
        Assert.Equal([("東ア12a", "east"), ("西け44b", "west")], Files().LoadCircles().Select(c => (c.Place, c.Hall)));
        Assert.True(Files().LoadMap("east") is { HasArea: true, Meter: null }); // 番号から描いた地図

        Files().SaveMaps([("east456", MapOf("ア", "イ")), ("south12", MapOf("a", "b"))]);
        Assert.Equal(["east456", "west", "south12"], Files().Info.ListedHalls.Select(h => h.Key));
        Assert.Equal([("東ア12a", "east456"), ("西け44b", "west")], Files().LoadCircles().Select(c => (c.Place, c.Hall)));
        Assert.Equal(4.8, Files().LoadMap("east456")!.Meter);
        Assert.NotNull(Files().LoadMap("east456")!.Find(ComikePlace.Parse("東ア12a")!, 1));
        Assert.Contains(ComikeFiles.EventsIn(db.Folder, new(2027, 7, 1)), e => e.Id == "C110");
    }

    [Fact]
    public void AddingTheSamePlaceAgain_KeepsTheNumber_AndFillsWhatIsWritten()
    {
        using var db = new TestDb();
        ComikeFiles Files() => new(db.Folder, "C110");
        Files().AddCircles([Circle(1, "東ア12a", "架空サークル") with { X = "fic_kaku" }]);
        var changed = Files().AddCircles([Circle(99, "東ア１２ａ", "") with { Author = "架空の人" }, Circle(5, "東ア12a", "ほかの日", day: 2)]);
        Assert.Equal([1, 5], changed.Select(c => c.Id));
        Assert.Equal([(1L, "架空サークル", "架空の人", "fic_kaku"), (5L, "ほかの日", "", null)], Files().LoadCircles().Select(c => (c.Id, c.Name, c.Author, c.X)));
        Assert.True(Files().IsOwn(5));
        Files().RemoveOwn(5);
        Assert.Equal([1], Files().LoadCircles().Select(c => c.Id));
    }

    /// <summary>会場の地図の絵：入れた順に並び、投稿から入れたものは投稿の日時と URL を持つ。消した番号は、もう使わない。</summary>
    [Fact]
    public void VenuePictures_KeepTheirPostAndNumber()
    {
        using var db = new TestDb();
        var files = new ComikeFiles(db.Folder, "C110");
        Assert.Empty(files.VenuePictures());
        string Add(string? url)
        {
            var path = files.NextVenuePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "絵");
            files.SetSource(path, url);
            return path;
        }
        var (first, second) = (Add(null), Add("https://x.com/fic_sample/status/2137879279220216168"));
        Assert.Equal([(1, null), (2, "https://x.com/fic_sample/status/2137879279220216168")], files.VenuePictures().Select(p => (p.Number, p.Url)));
        Assert.Equal(new PostLink(Sources.X, null, "2137879279220216168").PostedAt, files.VenuePictures()[1].At);
        Assert.True(files.HasSource("2137879279220216168")); // 同じ投稿を、もう一度開いたとき
        File.Delete(second);
        Assert.EndsWith("3.jpg", files.NextVenuePath(), StringComparison.Ordinal);
        Assert.Equal((first, null), (files.VenuePicture(1), files.VenuePicture(2)));
    }
}
