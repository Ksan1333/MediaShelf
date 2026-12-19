using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;
using Xunit;

namespace MediaShelf.Tests;

/// <summary>漫画の題名と作者の自動設定（調べる順・作品への入れ方・選び直し）。作品と作者の名前はすべて架空。外へは聞かない。</summary>
public sealed class SeriesInfoTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private DateTimeOffset _now = DateTimeOffset.Parse("2026-12-19T12:00:00+09:00");

    public void Dispose() => _temp.Dispose();

    private sealed class FakeWeb(Func<Uri, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        /// <summary>混んでいると答えるなら、待つよう言う時間。</summary>
        public Func<Uri, TimeSpan?> Busy { get; init; } = _ => null;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var query = Uri.UnescapeDataString(request.RequestUri!.Query);
            Asked.Add(request.RequestUri.Host + query);
            if (Busy(request.RequestUri) is { } wait)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                busy.Headers.RetryAfter = new(wait);
                return Task.FromResult(busy);
            }
            var (code, body) = answer(request.RequestUri, query);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
        }
    }

    private const string Nothing = """{"batchcomplete":true}""";
    private const string NoBooks = "<rss version=\"2.0\"><channel></channel></rss>";

    private static string Article(string title, string reading, string author) => JsonSerializer.Serialize(new
    {
        query = new
        {
            pages = new[] { new { title, index = 1, revisions = new[] { new { slots = new { main = new { content = "{{Infobox animanga/Manga\n| 作者 = " + author + "\n}}\n『'''" + title + "'''』（" + reading + "）" } } } } } },
        },
    });

    private static string Books(params (string Title, string Reading, int Volume, string Author)[] books) =>
        $"""
        <rss xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcndl="http://ndl.go.jp/dcndl/terms/" version="2.0"><channel>
        {string.Concat(books.Select(b => $"<item><link>https://ndlsearch.ndl.go.jp/books/{b.Volume}</link><category>図書</category><dc:title>{b.Title}</dc:title><dcndl:titleTranscription>{b.Reading}</dcndl:titleTranscription><dcndl:volume>{b.Volume}</dcndl:volume><dc:creator>{b.Author}</dc:creator><dc:publisher>架空社</dc:publisher></item>"))}
        </channel></rss>
        """;

    /// <summary>海は Wikipedia の読み、星は国立国会図書館の読み、英語の題名は候補だけ、ほかは見つからない。</summary>
    private static (HttpStatusCode, string) Answer(Uri url, string q)
    {
        if (url.Host.StartsWith("ndlsearch", StringComparison.Ordinal))
            return (HttpStatusCode.OK, q.Contains("ホシゾラ") ? Books(("星空の測量士", "ホシゾラ ノ ソクリョウシ", 5, "星野, 花子")) : NoBooks);
        if (url.Host.StartsWith("ja.", StringComparison.Ordinal))
            return (HttpStatusCode.OK, q.Contains("かくうのうみ") ? Article("架空の海", "かくうのうみ", "架空太郎") : q.Contains("titles=架空騎士") ? Article("架空騎士", "かくうきし", "月見次郎") : Nothing);
        return (HttpStatusCode.OK, q.Contains("Kakuu Quest") ? """{"query":{"pages":[{"title":"Kakuu Quests","index":1,"extract":"","langlinks":[{"lang":"ja","title":"架空騎士"}]}]}}""" : Nothing);
    }

    private SeriesInfoWatcher Watcher(FakeWeb web) => new(_temp.Combine("data"), new LookupWeb(web, () => _now, TimeSpan.Zero, TimeSpan.Zero));

    [Fact]
    public async Task Check_AsksWikipediaThenTheLibrary_AndRemembers()
    {
        var web = new FakeWeb(Answer);
        var watcher = Watcher(web);
        OwnedSeries[] owned = [new("KAKUUNOUMI", "Kakuu no Umi", 3), new("HOSHIZORANOSOKURYOUSHI", "Hoshizora no Sokuryoushi", 5), new("KAKUUQUEST", "Kakuu Quest", 2), new("NASHI", "Nashi", 1)];
        Assert.Equal(4, await watcher.CheckAsync(owned, null, CancellationToken.None));
        Assert.Equal(("架空の海", "架空太郎"), (watcher.Get("KAKUUNOUMI")!.Title, watcher.Get("KAKUUNOUMI")!.Authors[0]));
        Assert.Equal(("星空の測量士", "星野花子"), (watcher.Get("HOSHIZORANOSOKURYOUSHI")!.Title, watcher.Get("HOSHIZORANOSOKURYOUSHI")!.Authors[0]));
        var waiting = Assert.Single(watcher.Undecided);
        Assert.Equal(("KAKUUQUEST", "架空騎士", (string?)null), (waiting.Key, waiting.Candidates[0].Title, waiting.Title)); // 似ているだけ: 入れずに候補
        Assert.Equal(SeriesInfoState.NotFound, watcher.Get("NASHI")!.State);
        Assert.DoesNotContain(web.Asked, a => a.StartsWith("ndlsearch", StringComparison.Ordinal) && a.Contains("カクウ ノ ウミ")); // Wikipedia で決まれば、国会図書館には聞かない

        var asked = web.Asked.Count;
        var again = Watcher(web);
        // 入れたあとは日本語の題名で並ぶ。それも調べ直さない
        Assert.Empty(again.Due([.. owned, new(NewReleases.FoldTitle("架空の海"), "架空の海", 3)]));
        _now = _now.AddDays(30);
        Assert.Equal(["NASHI"], again.Due(owned).Select(s => s.Key));
        Assert.Equal(asked, web.Asked.Count);
    }

    [Fact]
    public async Task Check_WhenBusy_RemembersNothing_AndRests()
    {
        var busy = true;
        var web = new FakeWeb((url, q) => busy && url.Host.StartsWith("ndl", StringComparison.Ordinal) ? (HttpStatusCode.TooManyRequests, "") : Answer(url, q));
        var watcher = Watcher(web);
        OwnedSeries[] owned = [new("HOSHIZORANOSOKURYOUSHI", "Hoshizora no Sokuryoushi", 5)];
        Assert.Equal(0, await watcher.CheckAsync(owned, null, CancellationToken.None));
        Assert.Null(watcher.Get("HOSHIZORANOSOKURYOUSHI")); // 「見つからない」にしない
        busy = false;
        Assert.Equal(0, await watcher.CheckAsync(owned, null, CancellationToken.None)); // 1 時間は聞かない
        Assert.Single(web.Asked, a => a.StartsWith("ndl", StringComparison.Ordinal));
        _now = _now.AddHours(1);
        Assert.Equal(1, await watcher.CheckAsync(owned, null, CancellationToken.None));
    }

    [Fact]
    public async Task Check_WaitsAsLongAsAsked_ThenGoesOn()
    {
        var left = 2;
        var web = new FakeWeb(Answer) { Busy = url => url.Host.StartsWith("ja.", StringComparison.Ordinal) && left-- > 0 ? TimeSpan.Zero : null };
        var watcher = Watcher(web);
        Assert.Equal(1, await watcher.CheckAsync([new("KAKUUNOUMI", "Kakuu no Umi", 3)], null, CancellationToken.None)); // 2 回断られても、1 時間休まずに続ける
        Assert.Equal(3, web.Asked.Count);

        var refused = new FakeWeb(Answer) { Busy = _ => TimeSpan.FromMinutes(30) }; // 長く待つよう言われたら、その場では待たない
        var second = Watcher(refused);
        Assert.Equal(0, await second.CheckAsync([new("UMI", "Betsu no Umi", 3)], null, CancellationToken.None));
        Assert.Single(refused.Asked);
    }

    [Fact]
    public void Naming_KeepsTheVolumeMark_AndJapaneseTitles()
    {
        SeriesInfo Info(string key, SeriesInfoState state) => new(key, key, _now, state, "架空の海", ["架空太郎"], []);
        Assert.Equal("架空の海 v03", SeriesInfoWatcher.NamingOf("Kakuu_no_Umi_v03", k => Info(k, SeriesInfoState.Sure))?.Title);
        Assert.Equal("架空の海", SeriesInfoWatcher.NamingOf("Kakuu_no_Umi", k => Info(k, SeriesInfoState.Sure))?.Title);
        Assert.Equal(("架空の海! 第3巻", "架空太郎"), SeriesInfoWatcher.NamingOf("架空の海! 第3巻", k => Info(k, SeriesInfoState.Sure)) is { } n ? (n.Title, n.Authors[0]) : default);
        Assert.Null(SeriesInfoWatcher.NamingOf("Kakuu_no_Umi_v03", k => Info(k, SeriesInfoState.Undecided)));
        Assert.Null(SeriesInfoWatcher.NamingOf("Kakuu_no_Umi_v03", k => Info(k, SeriesInfoState.Declined)));
        Assert.Null(SeriesInfoWatcher.NamingOf("Kakuu_no_Umi_v03", _ => null));
    }

    [Fact]
    public void Series_AreNumberedOrBundled_AndIncludeFinishedOnes()
    {
        var owned = SeriesInfoWatcher.SeriesOf(
        [
            ("Kakuu_no_Umi_v01", null, false), ("Kakuu_no_Umi_v03", null, false),
            ("Ippen", null, false),                          // 1 冊だけ: 名前を送らない
            ("Owatta Hanashi 第2巻", null, false), ("Owatta Hanashi 最終巻", null, false),
            ("架空の町 第1巻", null, true),                    // 日本語の題名で作者もある: 足すものがない
            ("架空の山 第1巻", null, false),
        ]);
        Assert.Equal(["Kakuu no Umi:3", "Owatta Hanashi:2", "架空の山:1"], owned.Select(s => $"{s.Name}:{s.Last}"));
    }

    // ---- 作品への入れ方（本物の走査と DB） ----

    private CatalogStore Store()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        return new CatalogStore(database);
    }

    private static void WriteBook(string path)
    {
        using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
        for (var i = 1; i <= 3; i++)
            using (var page = zip.CreateEntry($"{i:000}.png").Open())
                page.Write([1, 2, 3, (byte)i]);
    }

    [Fact]
    public async Task Applied_SurvivesRescans_RespectsManualEdits_AndCanBeUndone()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var shelf = Directory.CreateDirectory(_temp.Combine("E", "漫画")).FullName;
        foreach (var name in new[] { "Kakuu_no_Umi_v01", "Kakuu_no_Umi_v02", "Kakuu_no_Umi_v03" })
            WriteBook(Path.Combine(shelf, name + ".zip"));
        var store = Store();
        var library = new LibraryService(store, volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(shelf);
        library.ScanRoot(library.GetRoots().Single());
        IReadOnlyList<WorkSummary> Works() => [.. library.ListWorks().OrderBy(w => w.SourcePath, StringComparer.Ordinal)];
        Assert.Equal(MediaKind.Manga, Works()[0].Kind);
        store.SetTitleManually(Works()[2].Id, "手で直した題名");
        store.SetFactsManually(Works()[2].Id, NameFields.Author, ["手で直した作者"]);

        var watcher = Watcher(new FakeWeb(Answer));
        library.SeriesNames = watcher.NamingOf;
        Assert.Empty(library.ApplySeriesNames(Works()));
        await watcher.CheckAsync([new("KAKUUNOUMI", "Kakuu no Umi", 3)], null, CancellationToken.None);
        Assert.Equal(2, library.ApplySeriesNames(Works()).Count);

        void Check(params (string, string?)[] expected) => Assert.Equal(expected, Works().Select(w => (w.Title, w.FirstFact(NameFields.Author))));
        (string, string?) manual = ("手で直した題名", "手で直した作者");
        Check(("架空の海 v01", "架空太郎"), ("架空の海 v02", "架空太郎"), manual);
        Assert.Empty(library.ApplySeriesNames(Works())); // もう同じ: 書かない
        library.ScanRoot(library.GetRoots().Single());
        Check(("架空の海 v01", "架空太郎"), ("架空の海 v02", "架空太郎"), manual); // 走査で名前に戻らない

        watcher.Decide(watcher.Get("KAKUUNOUMI")!, null); // 元の名前のまま
        library.ApplySeriesNames(Works());
        Check(("Kakuu_no_Umi_v01", null), ("Kakuu_no_Umi_v02", null), manual);
    }

    /// <summary>自分で足したメディアの作品の名前は、「巻をまとめる」を入れていても、書類のメディアにも入っていても、外へ送らない。</summary>
    [Fact]
    public void LookupWorks_LeaveOutMediaTheOwnerAdded()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var shelf = Directory.CreateDirectory(_temp.Combine("E", "漫画")).FullName;
        Directory.CreateDirectory(Path.Combine(shelf, "足した棚"));
        WriteBook(Path.Combine(shelf, "Kakuu_no_Umi_v01.zip"));
        WriteBook(Path.Combine(shelf, "足した棚", "Kakuu_no_Yama_v01.zip"));
        var library = new LibraryService(Store(), volumes, new DirectoryWalker(new ZipInspector()));
        library.AddRoot(shelf);
        var root = library.GetRoots().Single();
        library.ScanRoot(root);
        var added = library.AddMediaDefinition("架空の棚", "book", MediaKind.Manga, ["zip"], [new(root.Root.Id, "足した棚")], null);
        library.SetMediaMergeVolumes(added.Id, true);
        var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService());
        shell.Reload();
        Assert.Equal(["Kakuu_no_Umi_v01.zip"], shell.LookupWorks().Select(w => w.SourcePath));
    }

    [Fact]
    public void HomeCard_OnlyWhileSomethingIsUndecided()
    {
        var now = DateTime.UtcNow;
        Assert.Equal(4, HomeViewModel.Describe(HomeNumbers.Unknown, null, now).Count);
        var card = HomeViewModel.Describe(HomeNumbers.Unknown, null, now, null, 3)[4];
        Assert.Equal((ShellViewModel.SeriesCandidatesLabel, "3 シリーズ"), (card.Page, card.Title));
    }

    [Fact]
    public void Setting_IsRemembered()
    {
        ShellViewModel Shell() => new(new LibraryService(Store(), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())), new ShellFileOpener(_ => null), new WpfDialogService(),
            settings: new ViewSettingsStore(_temp.Combine("data", "view.json")), dataDirectory: _temp.Combine("data"));
        var shell = Shell();
        Assert.True(shell.LookUpSeriesNames);
        shell.LookUpSeriesNames = false;
        Assert.False(Shell().LookUpSeriesNames);
    }
}
