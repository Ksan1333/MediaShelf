using System.Net;
using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>撮影会の主催者の登録と、日程の保存。主催者・人はすべて架空。</summary>
public class ShootFinderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 12, 0, 0, TimeSpan.FromHours(9));

    private sealed class Site(Dictionary<string, string> pages) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Asked.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(pages.TryGetValue(request.RequestUri.AbsoluteUri, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) } : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private const string List = "<title>架空撮影会 | スケジュール</title><p>1/9(土) 架空 花子</p><p>1/10(日) 架空 月子</p>";

    private static ShootFinder Finder(Dictionary<string, string> pages) => new(new Site(pages), () => Now);

    private static Task<(string Name, string Statement, IReadOnlyList<ShootEntry> Entries)> Try(Dictionary<string, string> pages, string? rules = null) =>
        Finder(pages).TryAsync("https://example.com/s", null, rules, CancellationToken.None);

    [Fact]
    public async Task Try_ReadsTheListAndTheAgeRule_FromTheRecruitingPage()
    {
        var got = await Try(new() { ["https://example.com/s"] = List + "<a href='/model'>モデル募集</a>", ["https://example.com/model"] = "<p>18歳以上の方（高校生不可）</p>" });
        Assert.Equal(("架空撮影会", 2), (got.Name, got.Entries.Count));
        Assert.StartsWith("18歳以上の方", got.Statement);
    }

    [Theory]
    [InlineData("", "記載が見つかりません")]
    [InlineData("<p>参加者は18歳以上の方に限ります。</p>", "記載が見つかりません")]
    [InlineData("<p>出演モデルは18歳以上です。</p><p>ジュニアアイドル撮影会も開催中</p>", "18 歳未満の人が出る撮影会")]
    public async Task Try_RefusesOrganisersThatDoNotSayTheirModelsAreAdults(string text, string why) =>
        Assert.Contains(why, (await Assert.ThrowsAnyAsync<FormatException>(() => Try(new() { ["https://example.com/s"] = List + text }))).Message);

    /// <summary>登録したあとに変わっていても、毎日の読み取りで気づく。</summary>
    [Fact]
    public async Task Read_StopsWhenTheOrganiserStartsListingMinors()
    {
        ShootSource Source(ShootKind kind) => new(1, kind, "架空撮影会", "https://example.com/s", "モデルは18歳以上", Now);
        Dictionary<string, string> pages = new() { ["https://example.com/s"] = List + "<p>ジュニアアイドル撮影会も開催中</p>" };
        await Assert.ThrowsAsync<ShootAgeException>(() => Finder(pages).ReadAsync(Source(ShootKind.Studio), CancellationToken.None));
        Assert.Equal(2, (await Finder(pages).ReadAsync(Source(ShootKind.Cosplay), CancellationToken.None)).Count);
    }

    [Fact]
    public async Task Try_KeepsTheRobotsRules()
    {
        var site = new Site(new() { ["https://example.com/robots.txt"] = "User-agent: *\nDisallow: /s", ["https://example.com/s"] = List });
        var error = await Assert.ThrowsAsync<FormatException>(() => new ShootFinder(site, () => Now).TryAsync("https://example.com/s", null, null, CancellationToken.None));
        Assert.Contains("robots.txt", error.Message);
        Assert.Equal(["https://example.com/robots.txt"], site.Asked);
    }

    [Theory]
    [InlineData("User-agent: *\nDisallow: /admin/\nAllow: /admin/ajax", "/admin/ajax?x=1", true)]
    [InlineData("User-agent: *\nDisallow: /admin/", "/admin/x", false)]
    [InlineData("User-agent: OtherBot\nDisallow: /", "/x", true)]
    [InlineData("User-agent: *\nDisallow:", "/x", true)]
    [InlineData("User-agent: *\nDisallow: /\n\nUser-agent: MediaShelf\nAllow: /", "/x", true)]
    [InlineData("User-agent: *\nDisallow: /*.pdf$", "/a/b.pdf", false)]
    [InlineData("User-agent: *\nDisallow: /*.pdf$", "/a/b.pdf?x", true)]
    public void Robots_UsesTheLongestRule(string text, string path, bool allowed) => Assert.Equal(allowed, RobotsRules.Parse(text).Allows(new Uri("https://example.com" + path)));

    /// <summary>絵の列がない前の版（2026-12-23 の昼）のデータも、そのまま開けて、次に読むと絵が入る。</summary>
    [Fact]
    public void Store_AddsThePictureColumn_ToAnOlderDatabase()
    {
        using var db = new TestDb();
        var entry = new ShootEntry(new(2027, 1, 9), "架空 花子", "https://example.com/9", Image: "https://example.com/a.jpg");
        var id = db.Store.AddShootSource(ShootKind.Studio, "架空撮影会", "https://example.com/s", "モデルは18歳以上");
        db.Store.SaveShoots(id, [entry]);
        var path = Path.Combine(db.Folder, "test.db");
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            c.Open();
            using var drop = c.CreateCommand();
            drop.CommandText = "ALTER TABLE shoot DROP COLUMN image";
            drop.ExecuteNonQuery();
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var store = new Store(path, db.Clock);
        Assert.Equal("", Assert.Single(store.GetShoots(new(2027, 1, 1))).Entry.Image);
        store.SaveShoots(id, [entry]);
        Assert.Equal(entry, Assert.Single(store.GetShoots(new(2027, 1, 1))).Entry);
    }

    [Fact]
    public void Store_KeepsWhenAnEntryWasFirstSeen_AndKeepsTheOldListWhenNothingIsRead()
    {
        using var db = new TestDb();
        ShootEntry Entry(int day, string name) => new(new DateOnly(2027, 1, day), name, $"https://example.com/{day}");
        var id = db.Store.AddShootSource(ShootKind.Studio, "架空撮影会", "https://example.com/s", "モデルは18歳以上");
        db.Store.SaveShoots(id, [Entry(9, "架空 花子")]);
        var source = Assert.Single(db.Store.GetShootSources());
        Assert.Equal((id, "架空撮影会", source.AddedAt), (source.Id, source.Name, db.Store.GetShoots(new(2027, 1, 1))[0].FirstAt));
        db.Clock.Now += TimeSpan.FromHours(1);
        db.Store.SaveShoots(id, [Entry(9, "架空 花子"), Entry(10, "架空 月子")]);
        Assert.Equal([false, true], db.Store.GetShoots(new(2027, 1, 1)).Select(s => s.FirstAt > source.AddedAt));
        db.Store.SaveShoots(id, []);
        Assert.Equal(2, db.Store.GetShoots(new(2027, 1, 1)).Count);
        Assert.NotNull(db.Store.GetShootSources()[0].Error);
        Assert.Single(db.Store.GetShoots(new(2027, 1, 10)));
        db.Store.SaveShootError(id, "読めない");
        Assert.Equal((2, "読めない"), (db.Store.GetShoots(new(2027, 1, 1)).Count, db.Store.GetShootSources()[0].Error));
        db.Store.SaveShootError(id, "18 歳未満", clear: true);
        Assert.Empty(db.Store.GetShoots(new(2027, 1, 1)));
        db.Store.SaveShoots(id, [Entry(9, "架空 花子")]);
        db.Store.DeleteShootSource(id);
        Assert.Empty(db.Store.GetShoots(new(2027, 1, 1)));
    }

    [Fact]
    public void People_AreFoundByWholeWords_AndLongNamesAnywhere()
    {
        using var db = new TestDb();
        long Save(string name, params string[] aliases) => db.Store.SaveCreator(null, new CreatorDraft(name, null, false, [], [], Aliases: aliases));
        var (a, b, c) = (Save("あお"), Save("架空の花子"), Save("月子(架空堂)", "ルナルナ子"));
        var people = new ShootPeople(db.Store.GetCreators());
        Assert.Equal([a], people.In("あお 個人撮影会"));
        Assert.Empty(people.In("あおい 個人撮影会"));
        Assert.Equal([b], people.In("新春!架空の花子撮影会"));
        Assert.Equal([c], people.In("月子"));
        Assert.Equal([c], people.In("ルナルナ子さん"));
    }
}
