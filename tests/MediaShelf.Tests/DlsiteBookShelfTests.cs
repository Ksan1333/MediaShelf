using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>同人誌・CG 集のうち、名前を DLsite へ送ってよいものだけを調べる（docs/design/features/doujin-info.md）。作品・サークルはすべて架空。外へは聞かない。</summary>
public sealed class DlsiteBookShelfTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private sealed class FakeDlsite : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public int RefusesAfter { get; init; } = int.MaxValue;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri));
            return Task.FromResult(Asked.Count > RefusesAfter ? new HttpResponseMessage(HttpStatusCode.Forbidden) : new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    <li data-component="search-result-item" data-list_item_product_id="RJ01000001">
                    <a class="search-result-title-link" href="https://www.dlsite.com/home/work/=/product_id/RJ01000001.html" title="架空の本その100 &lt;b&gt;">x</a>
                    <dd class="maker_name"><a href="https://www.dlsite.com/home/circle/profile/=/maker_id/RG00001.html">架空サークル</a></dd></li>
                    """),
            });
        }
    }

    private static readonly MediaDefinition Doujin = Shelf("d", "架空の同人誌", "本棚"), Cg = Shelf("c", "架空のCG", "絵", MediaKind.Image), Work = Shelf("w", "架空の仕事", "仕事"),
        Secret = Shelf("h", "架空の隠し棚", "隠し") with { Hidden = true },
        Builtin = new("b", "書類", "book", MediaKind.Manga, BuiltinMedia.Document, 9, false, ["zip", "pdf"], [new MediaFolder("r", "漫画")]);

    private static MediaDefinition Shelf(string id, string name, string folder, MediaKind kind = MediaKind.Manga) =>
        new(id, name, "book", kind, null, 1, false, ["zip", "pdf", "png"], [new MediaFolder("r", folder)]);

    private static WorkSummary Book(string path, AgeRating age = AgeRating.Unrated, WorkUnit unit = WorkUnit.File, MediaKind kind = MediaKind.Manga, params NameFact[] facts) =>
        new(path, "r", path, unit, kind, Path.GetFileNameWithoutExtension(path), age, false, null, Availability.Online, 1, DateTime.UtcNow) { AgeRatingIsManual = age != AgeRating.Unrated, MainExtension = unit == WorkUnit.File ? null : "png", Facts = facts };

    private static List<DlsiteBookSubject> Subjects(IEnumerable<WorkSummary> works, bool adult, Func<WorkSummary, bool>? locked = null, Func<WorkSummary, string?>? savedId = null, params string[] picked) =>
        [.. DlsiteBookShelf.SubjectsOf(works, [Doujin, Cg, Work, Secret, Builtin], picked.Length > 0 ? picked.ToHashSet() : new HashSet<string> { "d", "c", "h" }, locked ?? (_ => false), adult, savedId)];

    /// <summary>送ってはいけない題名を、1 度も送らない：選んでいないメディア・鍵付き・隠したメディア・つながっていないドライブ・R-18 がオフのときの R15 と R18。</summary>
    [Fact]
    public async Task ForbiddenTitles_AreNeverSent()
    {
        WorkSummary[] works =
        [
            Book(@"本棚\[架空サークル] 送ってよい架空の本.zip"), Book(@"本棚\一般の架空の本.zip", AgeRating.General), Book(@"絵\架空の絵の本", unit: WorkUnit.Folder, kind: MediaKind.Image),
            Book(@"本棚\だめ成人の架空の本.zip", AgeRating.R18), Book(@"本棚\だめ十五の架空の本.zip", AgeRating.R15), Book(@"本棚\だめ自動で成人の架空の本.zip") with { AiAgeRating = AgeRating.R18 },
            Book(@"本棚\だめ鍵付きの架空の本.zip"), Book(@"仕事\だめ仕事の書類のまとめ.pdf"), Book(@"隠し\だめ隠した架空の本.zip"), Book(@"どこでもない\だめ棚の外の架空の本.zip"),
            Book(@"本棚\だめ外したドライブの架空の本.zip") with { Availability = Availability.Missing }, Book(@"本棚\だめ巻をまとめた架空の本", unit: WorkUnit.Folder) with { Reason = WorkDetector.VolumeFolderReason },
            Book(@"漫画\だめ商業の架空の漫画 第3巻.zip"), Book(@"絵\だめ束の架空の絵", unit: WorkUnit.Group, kind: MediaKind.Image), Book(@"絵\だめ一枚の架空の絵.png", kind: MediaKind.Image),
        ];
        bool Locked(WorkSummary w) => w.SourcePath.Contains("鍵付き", StringComparison.Ordinal);
        async Task<List<string>> AskedAsync(bool adult, params string[] picked)
        {
            var site = new FakeDlsite();
            using var http = new HttpClient(site);
            await DlsiteBookTrial.RunAsync(DlsiteBookTrial.Pick(Subjects(works, adult, Locked, null, picked), 100), new ShopReader(http, gap: TimeSpan.Zero), null, null);
            return site.Asked;
        }

        var off = await AskedAsync(adult: false);
        Assert.Equal(3, off.Count);
        Assert.All(off, u => Assert.True(u.Contains("/home/fsr/", StringComparison.Ordinal) && !u.Contains("だめ", StringComparison.Ordinal), u));

        // R-18 を見てよければ、R15・R18 も成人向けの売り場で探す。一般の本は全年齢の売り場だけ。ほかは変わらず送らない
        var on = await AskedAsync(adult: true);
        Assert.Equal(["だめ十五の架空の本", "だめ成人の架空の本", "だめ自動で成人の架空の本"], on.Where(u => u.Contains("だめ", StringComparison.Ordinal)).Select(u => u.Split("/keyword/")[1].Split('/')[0]).Order(StringComparer.Ordinal));
        Assert.Equal(["一般の架空の本"], on.Where(u => u.Contains("/home/fsr/", StringComparison.Ordinal)).Select(u => u.Split("/keyword/")[1].Split('/')[0]));

        // 選んでいないメディアの本は送らない
        Assert.Single(await AskedAsync(true, "c"));
        Assert.Empty(await AskedAsync(true, "だれも選んでいない"));
    }

    /// <summary>番号は、選んでいないメディアの本でも、R-18 がオフでも送ってよい。題名では探さない。</summary>
    [Fact]
    public void KnownNumbers_AreUsedFromAnyShelf()
    {
        WorkSummary[] works = [Book(@"仕事\[RJ01000001] 架空の書類.pdf"), Book(@"本棚\架空の本 RJ01000002.zip", AgeRating.R18), Book(@"仕事\記録で分かる架空の本.zip"), Book(@"隠し\RJ01000004.zip"), Book(@"仕事\RJ01000005 鍵.zip")];
        var subjects = Subjects(works, adult: false, w => w.SourcePath.Contains('鍵'), w => w.SourcePath.Contains("記録", StringComparison.Ordinal) ? "RJ01000003" : null);
        Assert.Equal([("RJ01000001", null), ("RJ01000002", null), ("RJ01000003", null)], subjects.Select(s => (s.Id, s.Title)));
        Assert.Empty(DlsiteBookTrial.Pick(subjects, 100));
    }

    [Fact]
    public void People_ComeFromTheName_TheFacts_AndTheFolder()
    {
        var works = new[]
        {
            Book(@"本棚\作者^架空の人\[架空サークル (架空作者)] 架空の本.zip", facts: [new(NameFields.Author, "架空作者", "x"), new(NameFields.Circle, "もとの架空サークル", "x")]),
            Book(@"本棚\架空の題名\画像", unit: WorkUnit.Folder),
        };
        var subjects = Subjects(works, adult: false);
        Assert.Equal(["架空サークル", "架空作者", "もとの架空サークル", "架空の人"], subjects[0].People);
        Assert.Equal(("架空の題名", 0), (subjects[1].Title, subjects[1].People.Count)); // 「画像」は題名ではない
    }

    /// <summary>鍵を開けている間も送らない。試しは、ライブラリに何も書かない。</summary>
    [Fact]
    public async Task OpenedLocks_StayPrivate_AndTheLibraryIsNotChanged()
    {
        var root = _temp.Combine("E", "棚");
        Directory.CreateDirectory(Path.Combine(root, "本棚"));
        foreach (var name in new[] { "ひみつの架空の本", "ふつうの架空の本" })
            using (var zip = ZipFile.Open(Path.Combine(root, "本棚", name + ".zip"), ZipArchiveMode.Create))
                using (var page = zip.CreateEntry("01.jpg").Open())
                    page.Write([0xFF, 0xD8, 0xFF]);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var data = _temp.Combine("data");
        var database = new CatalogDatabase(Path.Combine(data, "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(Path.Combine(data, "journal", "operations.jsonl")));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var media = library.AddMediaDefinition("架空の同人誌", "book", MediaKind.Manga, ["zip"], [new MediaFolder(library.ListWorks()[0].RootId, "本棚")], null);
        var lockId = library.CreateCollection("ひみつ");
        library.AddToCollection(lockId, [library.ListWorks().Single(w => w.Title.StartsWith("ひみつ", StringComparison.Ordinal)).Id]);
        library.LockCollection(lockId, "1234");
        Assert.True(library.OpenLock(lockId, "1234"));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        string[] Files() => [.. Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith("-shm", StringComparison.Ordinal) && !f.EndsWith("-wal", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).Select(f => $"{f} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f)))}")];
        var before = Files();

        var site = new FakeDlsite();
        using var http = new HttpClient(site);
        var subjects = DlsiteBookShelf.SubjectsOf(library.ListWorks(), library.GetMediaDefinitions(), new HashSet<string> { media.Id }, library.LockedWorks(evenOpened: true), adult: true).ToList();
        await DlsiteBookTrial.RunAsync(DlsiteBookTrial.Pick(subjects, 100), new ShopReader(http, gap: TimeSpan.Zero), null, null);
        Assert.Contains("ふつうの架空の本", Assert.Single(site.Asked), StringComparison.Ordinal);

        // 試しの起動も同じ：メディアを選ぶまでは何も聞かず、開いている間は始めない。選べば、鍵付きでない 1 冊だけを聞いて表を書く
        var table = _temp.Combine("表.html");
        var said = new List<string>();
        int Run(bool isOpen, params string[] media) => DlsiteBookTrial.Run([DlsiteBookTrial.Arg, table, .. media.SelectMany(m => new[] { "--media", m })], () => data, new ShopReader(http, gap: TimeSpan.Zero), () => isOpen, said.Add);
        Assert.Equal(2, Run(true));
        Assert.Contains(said, s => s.Contains("架空の同人誌（本 1 冊", StringComparison.Ordinal));
        Assert.Equal((1, 2), (Run(true, "架空の同人誌"), Run(false, "ない名前")));
        Assert.Single(site.Asked);
        Assert.False(File.Exists(table));
        Assert.Equal(0, Run(false, "架空の同人誌"));
        Assert.Contains("ふつうの架空の本", site.Asked[1], StringComparison.Ordinal);
        Assert.Equal(2, site.Asked.Count);
        Assert.Contains("ふつうの架空の本.zip", System.Text.RegularExpressions.Regex.Unescape(File.ReadAllText(table).Split("id=\"data\">")[1].Split("</script>")[0]), StringComparison.Ordinal);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Assert.Equal(before, Files());
    }

    [Fact]
    public async Task Trial_StopsAtTheCount_AndWhenItIsRefused()
    {
        var works = Enumerable.Range(1, 250).Select(i => Book($@"本棚\[架空サークル{i % 7}] 架空の本その{i:000}.zip")).ToList();
        var picked = DlsiteBookTrial.Pick(Subjects(works, adult: false), 100);
        Assert.Equal((100, 100), (picked.Count, picked.Select(p => p.Title).Distinct().Count()));
        Assert.Equal(7, picked.Select(p => p.People[0]).Distinct().Count()); // 頭の方だけに偏らない

        var site = new FakeDlsite { RefusesAfter = 4 };
        using var http = new HttpClient(site);
        var saved = 0;
        var (tries, isCut) = await DlsiteBookTrial.RunAsync(picked, new ShopReader(http, gap: TimeSpan.Zero), null, t => saved = t.Count);
        Assert.Equal((4, true, 4, 5), (tries.Count, isCut, saved, site.Asked.Count)); // 断られたら、もう聞かない

        // 表は 1 つの HTML で、題名に印が入っていても壊れない
        var html = DlsiteBookTrial.ToHtml(tries, "架空のメモ");
        Assert.Equal(2, html.Split("</script>").Length - 1);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        using var data = System.Text.Json.JsonDocument.Parse(html.Split("id=\"data\">")[1].Split("</script>")[0]);
        Assert.Equal("架空の本その100 <b>", data.RootElement.GetProperty("rows")[0].GetProperty("near")[0].GetProperty("title").GetString());
        Assert.DoesNotContain("{\"rows\":[]}", html, StringComparison.Ordinal);
    }
}
