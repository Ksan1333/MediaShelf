using System.Net;
using System.Net.Http;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Platform;
using System.IO;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Xunit;

namespace MediaShelf.Tests;

/// <summary>新刊の検知（持っている巻・調べ方・ホームのカード）。作品の名前はすべて架空。</summary>
public sealed class NewReleaseWatcherTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void OwnedSeries_FromVolumeNumbers_AndFromBundledZips()
    {
        var bundles = new Dictionary<string, IReadOnlyList<string>>
        {
            [@"D:\漫画\Kakuu_no_Umi.zip"] = ["Kakuu_no_Umi_v01.rar", "Kakuu_no_Umi_v02.rar", "Kakuu_no_Umi_v07.rar"],
            [@"D:\漫画\Tanpen.zip"] = ["001.jpg"],
        };
        var owned = NewReleaseWatcher.OwnedSeriesOf(
        [
            ("Hoshizora_no_Sokuryoushi_v03", @"D:\漫画\Hoshizora_no_Sokuryoushi_v03.rar"),
            ("Hoshizora_no_Sokuryoushi_v05", @"D:\漫画\Hoshizora_no_Sokuryoushi_v05.rar"),
            ("Kakuu_no_Umi", @"D:\漫画\Kakuu_no_Umi.zip"),
            ("Tanpen", @"D:\漫画\Tanpen.zip"),                       // 番号のない 1 冊
            ("Owatta Hanashi 第3巻", @"D:\漫画\a.rar"),
            ("Owatta Hanashi 最終巻", @"D:\漫画\b.rar"),            // 終わったシリーズ
        ], path => bundles.GetValueOrDefault(path, []));
        Assert.Equal(["Hoshizora no Sokuryoushi:5", "Kakuu no Umi:7"], owned.Select(s => $"{s.Name}:{s.Last}"));
    }

    [Fact]
    public void Newer_ShowsTheLatestVolumePastWhatIsOwned()
    {
        var at = DateTimeOffset.Parse("2026-12-18T12:00:00+09:00");
        ReleaseVolume V(double n, string issued) => new(n, "星空の測量士", issued, $"https://ndlsearch.ndl.go.jp/books/R{n}", null);
        var owned = new[] { new OwnedSeries("A", "Hoshizora", 5), new OwnedSeries("B", "Kakuu", 7), new OwnedSeries("C", "Nashi", 1) };
        var checks = new[]
        {
            new SeriesCheck("A", "q", at, "星空の測量士", [V(5, "2025-01"), V(6, "2026-06"), V(7, "2027-01-09")]),
            new SeriesCheck("B", "q", at, "架空の海", [V(7, "2026-01")]),
            new SeriesCheck("C", null, at, null, []),
        };
        var newer = NewReleaseWatcher.NewerOf(owned, checks);
        Assert.Equal(("星空の測量士", 7.0, 2, 5.0), (newer.Single().Title, newer[0].Volume, newer[0].Newer, newer[0].Owned));
    }

    [Theory]
    [InlineData("2026-12-11", "2026/12/11 発売")]
    [InlineData("2027-01-09", "2027/1/9 発売予定")]
    [InlineData("2026-12", "2026年12月 発売")]
    [InlineData("2027", "2027年 発売予定")]
    [InlineData(null, "発売日不明")]
    public void IssuedText(string? issued, string text) => Assert.Equal(text, NewReleaseWatcher.DescribeIssued(issued, new DateOnly(2026, 12, 18)));

    private static string Rss(params (string Title, string Reading, int Volume, string Issued)[] books) =>
        $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <rss xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcndl="http://ndl.go.jp/dcndl/terms/" xmlns:dcterms="http://purl.org/dc/terms/" version="2.0"><channel>
        {string.Concat(books.Select(b => $"<item><title>{b.Title}</title><link>https://ndlsearch.ndl.go.jp/books/{b.Volume}</link><category>図書</category><dc:title>{b.Title}</dc:title><dcndl:titleTranscription>{b.Reading}</dcndl:titleTranscription><dcndl:volume>{b.Volume}</dcndl:volume><dc:publisher>架空書房</dc:publisher><dcndl:publicationPlace>JP</dcndl:publicationPlace><dcterms:issued>{b.Issued}</dcterms:issued></item>"))}
        </channel></rss>
        """;

    /// <summary>頼まれた URL を覚え、決めた返事をする。</summary>
    private sealed class FakeWeb(Func<Uri, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<Uri> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!);
            var (code, body) = answer(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Check_ByReading_ThenWikipedia_AndRememberIt()
    {
        var now = DateTimeOffset.Parse("2026-12-18T12:00:00+09:00");
        var web = new FakeWeb(url =>
        {
            var q = Uri.UnescapeDataString(url.Query);
            if (url.Host.Contains("wikipedia")) return (HttpStatusCode.OK, """{"query":{"pages":[{"title":"Kakuu Hero","index":1,"langlinks":[{"lang":"ja","title":"架空ヒーロー (漫画)"}]}]}}""");
            if (q.Contains("ホシゾラ")) return (HttpStatusCode.OK, Rss(("星空の測量士", "ホシゾラ ノ ソクリョウシ", 6, "2027-01-09")));
            if (q.Contains("架空ヒーロー")) return (HttpStatusCode.OK, Rss(("架空ヒーロー", "カクウ ヒーロー", 12, "2026.11")));
            return (HttpStatusCode.OK, Rss());
        });
        var watcher = new NewReleaseWatcher(_temp.Combine("data"), web, () => now, TimeSpan.Zero);
        OwnedSeries[] owned = [new("HOSHIZORA", "Hoshizora no Sokuryoushi", 5), new("HERO", "Kakuu Hero", 10)];

        Assert.Equal(2, await watcher.CheckAsync(owned, null, CancellationToken.None));
        Assert.Contains(web.Asked, u => u.Query.Contains("from=2023-12"));   // 3 年前の月から
        Assert.Equal(["星空の測量士:6", "架空ヒーロー:12"], watcher.Newer(owned).Select(v => $"{v.Title}:{v.Volume}"));

        // 7 日たつまでは調べ直さない。覚えたものは開き直しても残る
        var asked = web.Asked.Count;
        var again = new NewReleaseWatcher(_temp.Combine("data"), web, () => now.AddDays(3), TimeSpan.Zero);
        Assert.Equal(0, await again.CheckAsync(owned, null, CancellationToken.None));
        Assert.Equal(asked, web.Asked.Count);
        Assert.Equal(2, again.Newer(owned).Count);
    }

    [Fact]
    public async Task Check_StopsAndRests_WhenTooManyRequests()
    {
        var now = DateTimeOffset.Parse("2026-12-18T12:00:00+09:00");
        var busy = true;
        var web = new FakeWeb(_ => busy ? (HttpStatusCode.TooManyRequests, "") : (HttpStatusCode.OK, Rss()));
        var watcher = new NewReleaseWatcher(_temp.Combine("data"), web, () => now, TimeSpan.Zero);
        OwnedSeries[] owned = [new("A", "Hoshizora", 5), new("B", "Kakuu", 3)];

        Assert.Equal(0, await watcher.CheckAsync(owned, null, CancellationToken.None));
        Assert.Single(web.Asked);   // 1 件目で止める
        busy = false;
        Assert.Equal(0, await watcher.CheckAsync(owned, null, CancellationToken.None));   // 1 時間は休む
        Assert.Single(web.Asked);
        now = now.AddHours(1);
        Assert.Equal(2, await watcher.CheckAsync(owned, null, CancellationToken.None));
    }

    [Fact]
    public void HomeCard_OnlyWhenThereAreNewVolumes()
    {
        var now = new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Local).ToUniversalTime();
        Assert.Equal(4, HomeViewModel.Describe(HomeNumbers.Unknown, null, now, []).Count);
        var cards = HomeViewModel.Describe(HomeNumbers.Unknown, null, now,
            [new NewVolume("A", "星空の測量士", 7, "2027-01-09", "https://ndlsearch.ndl.go.jp/books/R7", 5, 2), new NewVolume("B", "架空の海", 8, "2025-01", "x", 7, 1)]);
        var card = cards[4];
        Assert.Equal((ShellViewModel.NewReleasesLabel, "2 シリーズ", "「星空の測量士」7 巻", true), (card.Page, card.Title, card.Detail, card.NeedsAttention));
        Assert.False(HomeViewModel.Describe(HomeNumbers.Unknown, null, now, [new NewVolume("B", "架空の海", 8, "2025-01", "x", 7, 1)])[4].NeedsAttention);
    }

    [Fact]
    public void Setting_IsRemembered()
    {
        ShellViewModel Shell()
        {
            var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
            database.Migrate();
            var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
            return new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService(), settings: new ViewSettingsStore(_temp.Combine("data", "view.json")), dataDirectory: _temp.Combine("data"));
        }
        var shell = Shell();
        Assert.True(shell.CheckNewReleases);
        shell.CheckNewReleases = false;
        Assert.False(Shell().CheckNewReleases);
    }
}
