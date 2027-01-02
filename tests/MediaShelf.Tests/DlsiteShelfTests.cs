using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>音声作品の情報を DLsite で調べて入れる（番号・題名・候補・まとめる・元に戻す）。作品・サークル・声優はすべて架空。外へは聞かない。</summary>
public sealed class DlsiteShelfTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    // ---- 架空の DLsite ----

    private sealed record Item(string Id, string Title, string Maker, bool Adult = false);

    private static readonly Item[] Items =
    [
        new("RJ01000001", "番号で分かる架空の作品", "架空サークル"),
        new("RJ01000002", "【バイノーラル】架空の海の子守歌【耳かき】", "架空サークル"),
        new("RJ01000003", "架空の森のささやき", "別の架空サークル"),
        new("RJ01000004", "架空の森のささやき 夜の部", "別の架空サークル"),
        new("RJ01000005", "大人のための架空の夜話", "夜の架空サークル", Adult: true),
        new("RJ01000006", "朝の架空！　鳥の声と 目覚まし", "架空サークル"),
        new("RJ01000007", "【音声版】灯台守と約○の鐘 ふたりで数える星の数～冬の章～", "架空サークル"),
    ];

    private sealed class FakeDlsite : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        public bool IsBusy { get; set; }
        /// <summary>この言葉の入った検索だけを断る。</summary>
        public string? Refuses { get; set; }
        /// <summary>この言葉の入った検索を 0 件にする（本物も「調教」などでそうなる）。</summary>
        public string? Hides { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
            lock (Asked) Asked.Add(url);
            if (IsBusy)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests));
            if (request.RequestUri.AbsoluteUri.Contains("%20", StringComparison.Ordinal) || Refuses is { } word && url.Contains("/keyword/" + word, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)); // 本物も、空白を %20 で書いた検索を断る
            if (request.RequestUri.Host == "img.dlsite.jp")
            {
                var picture = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                picture.Content.Headers.ContentType = new("image/jpeg");
                return Task.FromResult(picture);
            }
            string body;
            if (url.Contains("product.json", StringComparison.Ordinal))
                body = Items.FirstOrDefault(i => url.EndsWith(i.Id, StringComparison.Ordinal)) is { } one ? $$$"""
                    [{"workno":"{{{one.Id}}}","work_name":"{{{one.Title}}}","site_id":"home","maker_id":"RG0000{{{one.Maker.Length}}}","maker_name":"{{{one.Maker}}}","work_type":"SOU",
                      "age_category":{{{(one.Adult ? 3 : 1)}}},"regist_date":"2026-10-11 00:00:00","series_name":"架空のシリーズ","genres":[{"id":56,"name":"癒し"}],
                      "creaters":{"voice_by":[{"name":"架空 花子"}],"illust_by":[{"name":"架空絵師"}]},"image_main":{"url":"//img.dlsite.jp/work/{{{one.Id}}}_img_main.jpg"}}]
                    """ : "[]";
            else if (Hides is { } hidden && url.Contains(hidden, StringComparison.Ordinal))
                body = "";
            else
                body = string.Concat(Items.Where(i => i.Adult ? url.Contains("/maniax/", StringComparison.Ordinal) : true).Select(i => $"""
                    <li data-component="search-result-item" data-list_item_product_id="{i.Id}">
                    <a class="search-result-title-link" href="https://www.dlsite.com/home/work/=/product_id/{i.Id}.html" title="{i.Title}">x</a>
                    <dd class="maker_name"><a href="https://www.dlsite.com/home/circle/profile/=/maker_id/RG0000{i.Maker.Length}.html">{i.Maker}</a></dd></li>
                    """));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class Picking : IDialogService
    {
        public Func<IReadOnlyList<string>, string?> Choice { get; set; } = _ => null;
        public Func<IReadOnlyList<AlbumChoice>, AlbumAnswer?> Albums { get; set; } = _ => null;
        public string? Typed { get; set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText) => Choice(options);

        public AlbumAnswer? PickAlbums(IReadOnlyList<AlbumChoice> albums) => Albums(albums);

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            Typed is { } text && validate(text) is null ? text : null;
    }

    private const string ById = @"音声\[RJ01000001] 手元の名前", ByTitle = @"音声\架空の海の子守歌.zip", Similar = @"音声\架空の森のささやく声.zip", Adult = @"音声\大人のための架空の夜話.zip";
    private const string Album = @"音声\架空の森のささやき";

    private sealed record Shelf(LibraryService Library, ShellViewModel Shell, FakeDlsite Site, DlsiteInfoWatcher Info, Picking Dialogs, Store Collect, CatalogStore Catalog)
    {
        public IReadOnlyList<WorkSummary> Works => Library.ListWorks();
        public WorkSummary Work(string path) => Works.Single(w => w.SourcePath == path);
        public Task<bool> RoundAsync() => Shell.LookUpDlsiteAsync(Info, CancellationToken.None);
    }

    private static void WriteTrack(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [0xFF, 0xFB, 0x90, 0x00]);
    }

    private static void WriteZip(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in new[] { "01.mp3", "02.mp3" })
            using (var entry = zip.CreateEntry(name).Open())
                entry.Write([0xFF, 0xFB, 0x90, 0x00]);
    }

    private Shelf Open(Func<DateTimeOffset>? now = null)
    {
        var root = _temp.Combine("E", "棚");
        WriteTrack(Path.Combine(root, ById, "01.mp3"));
        WriteTrack(Path.Combine(root, ById, "02.mp3"));
        WriteZip(Path.Combine(root, ByTitle));
        WriteZip(Path.Combine(root, Similar));
        WriteZip(Path.Combine(root, Adult));
        for (var i = 1; i <= 3; i++)
            WriteTrack(Path.Combine(root, Album, $"#{i} 風.mp3")); // 番号の規則に合わないので、1 曲ずつの作品になる
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var data = _temp.Combine("data");
        var database = new CatalogDatabase(Path.Combine(data, "library.db"));
        database.Migrate();
        var catalog = new CatalogStore(database);
        var library = new LibraryService(catalog, volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(Path.Combine(data, "journal", "operations.jsonl")));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var collect = new Store(Path.Combine(data, CollectImport.FileName));
        collect.SetSetting(CollectImport.OwnerKey, "1");
        var dialogs = new Picking();
        var shell = TestShell.Flat(new ShellViewModel(library, new ShellFileOpener(_ => null), dialogs, settings: new ViewSettingsStore(Path.Combine(data, "view.json")), dataDirectory: data));
        shell.Reload();
        var site = new FakeDlsite();
        var info = new DlsiteInfoWatcher(data, new ShopNewsWatcher(data, site, now, gap: TimeSpan.Zero), now);
        shell.StartDlsiteLookup(TimeSpan.FromHours(1), info);
        return new(library, shell, site, info, dialogs, collect, catalog);
    }

    private static void Check(WorkSummary work, Item item, bool hasCover = false)
    {
        Assert.Equal((item.Title, item.Maker, "2026-10-11"), (work.Title, work.FirstFact(NameFields.Author), work.FirstFact(NameFields.Date)));
        Assert.Equal(item.Adult ? AgeRating.R18 : AgeRating.General, work.EffectiveAgeRating);
        Assert.Superset(new HashSet<string> { "声優:架空 花子", "ジャンル:癒し", "シリーズ:架空のシリーズ" }, work.Tags.ToHashSet());
        if (hasCover)
            Assert.Equal((ThumbnailMode.Image, item.Id + ".jpg"), (work.ThumbnailMode, Path.GetFileName(work.ThumbnailPath)));
    }

    [Fact]
    public async Task Round_FillsWhatIsCertain_AndAsksAboutTheRest()
    {
        var shelf = Open();
        Assert.Equal(3, shelf.Works.Count(w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal)));
        Assert.True(await shelf.RoundAsync());

        Check(shelf.Work(ById), Items[0], hasCover: true);
        Check(shelf.Work(ByTitle), Items[1]);
        Assert.Equal("架空の森のささやく声", shelf.Work(Similar).Title);
        Assert.Equal((1, 1), (shelf.Shell.UndecidedDlsite, shelf.Shell.GroupableAlbums));
        // 1 曲ずつの作品には、まとめるまで入れない
        Assert.All(shelf.Works.Where(w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal)), w => Assert.Empty(w.Tags));
        // 成人向けの売り場は、設定がオフなら見ない
        Assert.DoesNotContain(shelf.Site.Asked, u => u.Contains("/maniax/fsr/", StringComparison.Ordinal));
        Assert.Equal("大人のための架空の夜話", shelf.Work(Adult).Title);
        Assert.Null(shelf.Work(Adult).SiteAgeRating);
        // 番号で分かるものは、題名で探さない
        Assert.DoesNotContain(shelf.Site.Asked, u => u.Contains("手元の名前", StringComparison.Ordinal));

        // サークルは作者別に 1 度だけ足す（消したら、もう足さない）
        var circles = shelf.Collect.GetCreators();
        Assert.Equal(["別の架空サークル", "架空サークル"], circles.Select(c => c.Name).OrderByDescending(n => n.Length));
        shelf.Collect.DeleteCreator(circles[0].Id);

        // 走査し直しても、名前の題名に戻らない。もう聞かない
        var asked = shelf.Site.Asked.Count;
        shelf.Library.ScanRoot(shelf.Library.GetRoots().Single());
        shelf.Shell.Reload();
        Check(shelf.Work(ById), Items[0], hasCover: true);
        Check(shelf.Work(ByTitle), Items[1]);
        Assert.True(await shelf.RoundAsync());
        Assert.Equal(asked, shelf.Site.Asked.Count);
        Assert.Single(shelf.Collect.GetCreators());
    }

    /// <summary>イラストの人を読む前に覚えた情報は、番号で一度だけ読み直して、タグを足す（2027-01-02 ユーザー希望）。持ち主が選んだことは変えない。</summary>
    [Fact]
    public async Task RecordsWithoutTheIllustrator_AreReadOnceMore()
    {
        var shelf = Open();
        await shelf.RoundAsync();
        Assert.Contains("イラスト:架空絵師", shelf.Work(ById).Tags);
        var info = shelf.Info.Get("RJ01000001")!;
        shelf.Info.Put(info with { State = DlsiteInfoState.Chosen, Work = info.Work! with { Illustrators = null } });
        shelf.Site.Asked.Clear();
        await shelf.RoundAsync();
        Assert.Contains("RJ01000001", Assert.Single(shelf.Site.Asked), StringComparison.Ordinal);
        Assert.Equal((DlsiteInfoState.Chosen, "架空絵師"), (shelf.Info.Get("RJ01000001")!.State, shelf.Info.Get("RJ01000001")!.Work!.Illustrators!.Single()));
        shelf.Site.Asked.Clear();
        await shelf.RoundAsync();
        Assert.Empty(shelf.Site.Asked);
    }

    [Fact]
    public void SearchFromTheSitePage_WritesSpacesAsPlus() =>
        Assert.EndsWith("/keyword/a+b/", SitePage.SearchUrl(Sources.Dlsite, "a b"), StringComparison.Ordinal);

    [Fact]
    public async Task TitlesWithSpacesAndMarks_AreSearched_AndDoNotStopTheRest()
    {
        const string spaced = @"音声\[架空サークル] 朝の架空！　鳥の声と 目覚まし.zip";
        var shelf = Open();
        WriteZip(_temp.Combine("E", "棚", spaced));
        shelf.Library.ScanRoot(shelf.Library.GetRoots().Single());
        shelf.Shell.Reload();

        Assert.True(await shelf.RoundAsync()); // 断られると、そこで止まって false になる
        Assert.False(shelf.Info.IsResting);
        Check(shelf.Work(spaced), Items[5]);
        Check(shelf.Work(ByTitle), Items[1]);
        Assert.Contains(shelf.Site.Asked, u => u.Contains("/keyword/朝の架空+鳥の声と+目覚まし/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AdultFloor_IsSearchedOnlyWhenTheOwnerTurnedItOn()
    {
        var shelf = Open();
        await shelf.RoundAsync();
        shelf.Shell.ShowR18 = true;
        shelf.Shell.ShopNewsAdult = true;
        await shelf.RoundAsync();
        Assert.Contains(shelf.Site.Asked, u => u.Contains("/maniax/fsr/", StringComparison.Ordinal));
        Check(shelf.Work(Adult), Items[4]);
        // 手で決めた区分は変えない
        shelf.Library.SetWorkAgeRating(shelf.Work(Adult), AgeRating.General);
        Assert.Equal(AgeRating.General, shelf.Work(Adult).EffectiveAgeRating);
    }

    [Fact]
    public async Task Candidates_AreChosenByTheOwner_AndCanBeTakenBack()
    {
        var shelf = Open();
        await shelf.RoundAsync();
        var step = 0;
        shelf.Dialogs.Choice = options => step++ == 0 ? options[0] : options.First(o => o.Contains("RJ01000003", StringComparison.Ordinal));
        await shelf.Shell.ChooseDlsiteWorksAsync();
        Check(shelf.Work(Similar), Items[2]);
        Assert.Equal(0, shelf.Shell.UndecidedDlsite);

        // 右クリックから、番号で直す
        var row = shelf.Shell.Works.First(w => w.Work.SourcePath == Similar);
        shelf.Dialogs.Choice = options => options.Single(o => o.StartsWith("作品番号", StringComparison.Ordinal));
        shelf.Dialogs.Typed = "https://www.dlsite.com/home/work/=/product_id/RJ01000004.html";
        await shelf.Shell.LookUpDlsiteWorkAsync(row);
        Check(shelf.Work(Similar), Items[3]);

        // どれでもない: 名前からの題名に戻す
        row = shelf.Shell.Works.First(w => w.Work.SourcePath == Similar);
        shelf.Dialogs.Choice = options => options[^1];
        await shelf.Shell.LookUpDlsiteWorkAsync(row);
        var work = shelf.Work(Similar);
        Assert.Equal(("架空の森のささやく声", null, null), (work.Title, work.FirstFact(NameFields.Author), work.SiteAgeRating));
        Assert.Equal(0, shelf.Shell.UndecidedDlsite);
    }

    [Fact]
    public async Task Albums_AreGroupedWhenPicked_AndUndoSplitsThemAgain()
    {
        var shelf = Open();
        await shelf.RoundAsync();
        shelf.Dialogs.Albums = _ => null;
        await shelf.Shell.GroupAlbumsAsync();
        Assert.Equal(3, shelf.Works.Count(w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal))); // 閉じただけ

        AlbumChoice? shown = null;
        shelf.Dialogs.Albums = albums => { shown = Assert.Single(albums); return new(false); };
        await shelf.Shell.GroupAlbumsAsync();
        Assert.Equal((Items[2].Title, true), (shown!.Title, shown.IsPicked));
        var work = Assert.Single(shelf.Works, w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal));
        Assert.Equal((Album, WorkUnit.Folder, MediaKind.Audio), (work.SourcePath, work.Unit, work.Kind));
        Check(work, Items[2], hasCover: true);
        Assert.Equal(0, shelf.Shell.GroupableAlbums);
        Assert.Contains(shelf.Shell.Works, w => w.Work.SourcePath == Album);

        // 走査し直しても 1 作品のまま
        shelf.Library.ScanRoot(shelf.Library.GetRoots().Single());
        Assert.Single(shelf.Works, w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal));

        await shelf.Shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal("「架空の森のささやき」を 1 曲ずつの作品に戻しました", shelf.Shell.StatusText);
        Assert.Equal(3, shelf.Works.Count(w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal)));
        Assert.Equal(1, shelf.Shell.GroupableAlbums);

        // もう出さない
        shelf.Dialogs.Albums = albums => { albums[0].IsPicked = false; return new(true); };
        await shelf.Shell.GroupAlbumsAsync();
        Assert.Equal(0, shelf.Shell.GroupableAlbums);
        Assert.Equal(3, shelf.Works.Count(w => w.SourcePath.StartsWith(Album, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task HandMadeValues_AndRemovedTags_AreLeftAlone()
    {
        var shelf = Open();
        shelf.Catalog.SetTitleManually(shelf.Work(ByTitle).Id, "手で付けた題名");
        shelf.Shell.Reload();
        await shelf.RoundAsync();
        var work = shelf.Work(ByTitle);
        Assert.Equal(("手で付けた題名", "架空サークル"), (work.Title, work.FirstFact(NameFields.Author)));
        shelf.Library.SetWorkTags(work, [.. work.Tags.Where(t => t != "ジャンル:癒し")]);
        shelf.Shell.Reload();
        await shelf.RoundAsync();
        Assert.DoesNotContain("ジャンル:癒し", shelf.Work(ByTitle).Tags);
    }

    [Fact]
    public async Task Rename_KeepsTheInformation()
    {
        var shelf = Open();
        await shelf.RoundAsync();
        var work = shelf.Work(ByTitle);
        var roots = shelf.Library.GetRoots();
        Assert.Null(shelf.Library.Rename(work, shelf.Library.PlanRename(work, roots, "好きな名前にした作品")));
        var asked = shelf.Site.Asked.Count;
        Check(shelf.Work(@"音声\好きな名前にした作品.zip"), Items[1]);
        shelf.Library.ScanRoot(roots.Single());
        Check(shelf.Work(@"音声\好きな名前にした作品.zip"), Items[1]);
        shelf.Shell.Reload();
        await shelf.RoundAsync();
        Assert.Equal(asked, shelf.Site.Asked.Count);
    }

    /// <summary>
    /// 題名に DLsite の返さない言葉があって 0 件のときは、題名の一部で探し、伏せ字の題名も同じとみなす（2027-01-02。DLsite にある作品を「見つからない」と覚えていた）。
    /// 前に見つからなかった作品も、一度だけ探し直す。
    /// </summary>
    [Fact]
    public async Task TitlesWithAWordTheShopHides_AreFoundByTheRest()
    {
        const string hidden = @"音声\【音声版】灯台守と約束の鐘 ふたりで数える星の数～冬の章～.zip";
        var shelf = Open();
        shelf.Site.Hides = "約束";
        WriteZip(_temp.Combine("E", "棚", hidden));
        shelf.Library.ScanRoot(shelf.Library.GetRoots().Single());
        shelf.Shell.Reload();
        var key = DlsiteLookup.KeyOf(Path.GetFileNameWithoutExtension(hidden))!;
        shelf.Info.Put(new(key, "前に見つからなかった", DateTimeOffset.Now, DlsiteInfoState.NotFound));

        Assert.True(await shelf.RoundAsync());
        Assert.Equal((DlsiteInfoState.Sure, "RJ01000007"), (shelf.Info.Get(key)!.State, shelf.Info.Get(key)!.Work!.Id));
        Assert.Contains("声優:架空 花子", shelf.Work(hidden).Tags);

        // 本当にない作品は、探し直しても 1 回だけ
        shelf.Info.Put(new(key, "見つからない", DateTimeOffset.Now, DlsiteInfoState.NotFound) { Rules = DlsiteLookup.SearchRules });
        shelf.Site.Asked.Clear();
        await shelf.RoundAsync();
        Assert.Empty(shelf.Site.Asked);
    }

    [Fact]
    public async Task ATitleThatIsRefused_IsSkippedTheNextDay()
    {
        var now = new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.FromHours(9));
        var shelf = Open(() => now);
        shelf.Site.Refuses = "架空の海の子守歌";
        Assert.False(await shelf.RoundAsync());
        Assert.True(shelf.Info.IsResting);
        Assert.Equal((DlsiteInfoState.NotFound, now), (shelf.Info.Get(DlsiteLookup.KeyOf("架空の海の子守歌")!)!.State, shelf.Info.Get(DlsiteLookup.KeyOf("架空の海の子守歌")!)!.CheckedAt));

        // 休んでいる間は聞かず、ほかの作品を「見つからない」にもしない
        var asked = shelf.Site.Asked.Count;
        Assert.False(await shelf.RoundAsync());
        Assert.Equal(asked, shelf.Site.Asked.Count);
        Assert.Null(shelf.Info.Get(DlsiteLookup.KeyOf("架空の森のささやく声")!));

        // 次の日は、その次の作品から最後まで進む
        now += TimeSpan.FromDays(1);
        Assert.True(await shelf.RoundAsync());
        Assert.Single(shelf.Site.Asked, u => u.Contains("/keyword/架空の海の子守歌", StringComparison.Ordinal));
        Assert.Equal((1, 1), (shelf.Shell.UndecidedDlsite, shelf.Shell.GroupableAlbums));
    }

    [Fact]
    public async Task Busy_StopsTheRound_AndNothingIsRemembered()
    {
        var shelf = Open();
        shelf.Site.IsBusy = true;
        Assert.False(await shelf.RoundAsync());
        Assert.Single(shelf.Site.Asked);
        Assert.Equal((0, 0), (shelf.Shell.UndecidedDlsite, shelf.Shell.GroupableAlbums));
        Assert.Null(shelf.Info.Get("RJ01000001"));
    }

    [Fact]
    public void SavedNumber_IsUsedForItsFolderOnly()
    {
        WorkSummary Track(string path) => new(path, "r", path, WorkUnit.File, MediaKind.Audio, Path.GetFileNameWithoutExtension(path), AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UtcNow);
        var works = new[] { Track(@"音声\架空の音の本\mp3\01.mp3"), Track(@"音声\架空の音の本\mp3\02.mp3"), Track(@"音声\番号のない架空の本\01.mp3") };
        var subjects = DlsiteInfoWatcher.SubjectsOf(works, [(@"E:\棚\音声\架空の音の本\mp3\01.mp3", "RJ01000009"), (@"E:\棚\音声\ほかの架空の本\01.mp3", "RJ01000008")], w => @"E:\棚\" + w.SourcePath);
        Assert.Equal([("架空の音の本", "RJ01000009", 2), ("番号のない架空の本", null, 1)], subjects.Select(s => (s.Name, s.Id, s.Works.Count)));
        Assert.All(subjects, s => Assert.Equal(DlsiteSubjectKind.Folder, s.Kind)); // 「01」では調べない
    }

    [Fact]
    public void HomeCards_OnlyWhileThereIsSomethingToDecide()
    {
        var now = DateTime.UtcNow;
        var cards = HomeViewModel.Describe(HomeNumbers.Unknown, null, now, undecidedDlsite: 3, albums: 12);
        Assert.Equal([(ShellViewModel.DlsiteCandidatesLabel, "作品の候補 3 件"), (ShellViewModel.AlbumsLabel, "音声作品 12 件")], cards.Skip(4).Select(c => (c.Page, c.Title)));
        Assert.Equal(4, HomeViewModel.Describe(HomeNumbers.Unknown, null, now).Count);
    }
}
