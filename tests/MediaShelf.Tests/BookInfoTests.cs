using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Collecting.Tests;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>同人誌・CG 集の情報を DLsite と hitomi.la で調べて入れる（docs/design/features/doujin-info.md）。作品・サークル・作家はすべて架空。外へは聞かない。</summary>
public sealed class BookInfoTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    // ---- 架空の DLsite ----

    private sealed record Item(string Id, string Title, string Maker, string? Author = null, bool Adult = true, bool Audio = false);

    private static readonly Item[] Items =
    [
        new("RJ01000011", "架空の海の物語の本", "架空サークル", "架空 波子"),
        new("RJ01000012", "架空の海の物語の本", "架空の音のサークル", Audio: true),
        new("RJ01000013", "架空の山の物語の本", "別の架空サークル"),
        new("RJ01000014", "架空の空の物語の本 (下)", "架空サークル"),
        new("RJ01000015", "架空の朝の物語の本", "架空サークル", Adult: false),
    ];

    private sealed class FakeDlsite : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];
        /// <summary>この言葉の入った検索だけを断る。</summary>
        public string? Refuses { get; set; }
        public Action<string>? OnAsked { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = Uri.UnescapeDataString(request.RequestUri!.AbsoluteUri);
            lock (Asked) Asked.Add(url);
            OnAsked?.Invoke(url);
            if (Refuses is { } word && url.Contains(word, StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            string body;
            if (url.Contains("product.json", StringComparison.Ordinal))
                body = Items.FirstOrDefault(i => url.EndsWith(i.Id, StringComparison.Ordinal)) is { } one ? $$$"""
                    [{"workno":"{{{one.Id}}}","work_name":"{{{one.Title}}}","site_id":"maniax","maker_id":"RG00001","maker_name":"{{{one.Maker}}}","work_type":"{{{(one.Audio ? "SOU" : "MNG")}}}",
                      "age_category":{{{(one.Adult ? 3 : 1)}}},"regist_date":"2026-10-11 00:00:00","genres":[{"id":56,"name":"架空の癒し"}],
                      "creaters":{{{(one.Author is { } author ? $$"""{"created_by":[{"name":"{{author}}"}]}""" : "{}")}}},"image_main":{"url":"//img.dlsite.jp/work/{{{one.Id}}}_img_main.jpg"}}]
                    """ : "[]";
            else
                body = string.Concat(Items.Where(i => i.Audio != url.Contains("/comic/", StringComparison.Ordinal) && (!i.Adult || url.Contains("/maniax/", StringComparison.Ordinal))).Select(i => $"""
                    <li data-component="search-result-item" data-list_item_product_id="{i.Id}">
                    <a class="search-result-title-link" href="https://www.dlsite.com/maniax/work/=/product_id/{i.Id}.html" title="{i.Title}">x</a>
                    <dd class="maker_name"><a href="https://www.dlsite.com/maniax/circle/profile/=/maker_id/RG00001.html">{i.Maker}</a></dd></li>
                    """));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private sealed class Picking : IDialogService
    {
        public Func<IReadOnlyList<string>, string?> Choice { get; set; } = _ => null;
        public string? Typed { get; set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText) => Choice(options);

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) =>
            Typed is { } text && validate(text) is null ? text : null;
    }

    private const string Sea = @"同人誌\(C109) [架空サークル] 架空の海の物語の本.zip", Mountain = @"同人誌\(C109) [違う架空サークル] 架空の山の物語の本.zip", Sky = @"同人誌\(C109) [架空サークル] 架空の空の物語の本 (上).zip",
        Stars = @"同人誌\(C109) [架空の星の人] 星空の観測日誌の本.zip", Morning = @"成人\[架空サークル] 架空の朝の物語の本.zip", Audio = @"音声\架空の海の物語の本.zip", Office = @"仕事\だめ仕事の書類.zip",
        Hidden = @"隠し\[架空サークル] だめ隠した架空の本.zip", Locked = @"同人誌\[架空サークル] だめ鍵付きの架空の本.zip", Plain = @"漫画\だめ商業の架空の漫画 第3巻.zip";

    /// <summary>名前から作者もサークルも分からない本。</summary>
    private const string Plainly = @"同人誌\架空の海の物語の本.zip", Adultly = @"成人\架空の朝の物語の本.zip", Declined = @"同人誌\架空の山の物語の本.zip";

    private sealed record Shelf(LibraryService Library, ShellViewModel Shell, FakeDlsite Site, FakeHitomiSite Hitomi, DlsiteInfoWatcher Info, BookInfoWatcher Books, Picking Dialogs, Store Collect, CatalogStore Catalog)
    {
        public WorkSummary Work(string path) => Library.ListWorks().Single(w => w.SourcePath == path);
        public Task<bool> RoundAsync() => Shell.LookUpAllAsync(CancellationToken.None);
        public WorkRow Row(string path) => Shell.Works.First(w => w.Work.SourcePath == path);

        /// <summary>設定のスイッチを入れる（R-18 の売り場も見る）。</summary>
        public async Task TurnOnAsync(bool adult = true, bool hitomi = true)
        {
            (Shell.ShowR18, Shell.ShopNewsAdult) = (adult, adult);
            Shell.LookUpBooksOnHitomi = hitomi;
            Shell.LookUpBookInfo = true;
            await Shell.BookListing;
        }

        public void Rescan()
        {
            Library.ScanRoot(Library.GetRoots().Single());
            Shell.Reload();
        }
    }

    private Shelf Open(Func<DateTimeOffset>? now = null)
    {
        var root = _temp.Combine("E", "棚");
        foreach (var path in new[] { Sea, Mountain, Sky, Stars, Morning, Audio, Office, Hidden, Locked, Plain })
        {
            var full = Path.Combine(root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var zip = ZipFile.Open(full, ZipArchiveMode.Create);
            foreach (var n in new[] { 1, 2, 3 })
                using (var entry = zip.CreateEntry(path == Audio ? $"{n:00}.mp3" : $"{n:000}.png").Open())
                    entry.Write([0xFF, 0xFB, 0x90, (byte)n]);
        }
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var data = _temp.Combine("data");
        var database = new CatalogDatabase(Path.Combine(data, "library.db"));
        database.Migrate();
        var catalog = new CatalogStore(database);
        var library = new LibraryService(catalog, volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(Path.Combine(data, "journal", "operations.jsonl")));
        library.AddRoot(root);
        var rootId = library.GetRoots().Single().Root.Id;
        library.AddMediaDefinition("架空の同人誌", "book", MediaKind.Manga, ["zip"], [new(rootId, "同人誌"), new(rootId, "成人")], null);
        library.AddMediaDefinition("架空の仕事", "book", MediaKind.Manga, ["zip"], [new(rootId, "仕事")], null);
        var hidden = library.AddMediaDefinition("架空の隠し棚", "book", MediaKind.Manga, ["zip"], [new(rootId, "隠し")], null);
        library.UpdateMediaDefinition(hidden.Id, hidden.Name, hidden.Icon, hidden: true);
        library.SetFolderSetting(new(rootId, "成人", null, AgeRating.R18));
        library.ScanRoot(library.GetRoots().Single());
        var id = library.CreateCollection("架空の鍵付き");
        library.AddToCollection(id, [library.ListWorks().Single(w => w.SourcePath == Locked).Id]);
        library.LockCollection(id, "1234");
        var collect = new Store(Path.Combine(data, CollectImport.FileName));
        collect.SetSetting(CollectImport.OwnerKey, "1");
        var dialogs = new Picking();
        var shell = TestShell.Flat(new ShellViewModel(library, new ShellFileOpener(_ => null), dialogs, settings: new ViewSettingsStore(Path.Combine(data, "view.json")), dataDirectory: data));
        shell.Reload();
        var (site, hitomi) = (new FakeDlsite(), new FakeHitomiSite());
        hitomi.Add(101, "星空の観測日誌の本", "japanese", ["hoshi kakuu"], "touhou project");
        hitomi.Add(102, "架空の関係のない本", "japanese", ["betsujin"]);
        var shops = new ShopNewsWatcher(data, site, now, gap: TimeSpan.Zero);
        var info = new DlsiteInfoWatcher(data, shops, now);
        var books = new BookInfoWatcher(data, info, shops, new HitomiReader(hitomi.Handler, now, TimeSpan.Zero), now);
        shell.StartDlsiteLookup(TimeSpan.FromHours(1), info, books);
        shell.LookUpDlsiteInfo = false; // 音声作品は、音声のテストで確かめる
        return new(library, shell, site, hitomi, info, books, dialogs, collect, catalog);
    }

    private static string? Fact(WorkSummary work, string field) => work.FirstFact(field);

    private static void CheckSea(WorkSummary work)
    {
        Assert.Equal(("架空の海の物語の本", "架空 波子", "架空サークル", "2026-10-11", AgeRating.R18), (work.Title, Fact(work, NameFields.Author), Fact(work, NameFields.Circle), Fact(work, NameFields.Date), work.EffectiveAgeRating));
        Assert.Contains("ジャンル:架空の癒し", work.Tags);
    }

    [Fact]
    public async Task Round_FillsWhatIsCertain_AndKeepsItAfterRescans()
    {
        var shelf = Open();
        await shelf.TurnOnAsync();
        Assert.True(await shelf.RoundAsync());

        CheckSea(shelf.Work(Sea));
        // 題名が同じでサークルが違う本と、「(上)」に対する「(下)」は、自動で入れない
        Assert.Equal(DlsiteInfoState.Undecided, shelf.Books.Get(DlsiteBookShelf.KeyOf(Mountain, WorkUnit.File)!)!.State);
        Assert.Null(shelf.Work(Mountain).SiteAgeRating);
        Assert.False(shelf.Books.Get(DlsiteBookShelf.KeyOf(Sky, WorkUnit.File)!)!.IsUsed);
        // 同じ題名の音声作品には、本の情報を入れない
        Assert.Empty(shelf.Work(Audio).Tags);
        Assert.True(await shelf.Shell.LookUpDlsiteAsync(shelf.Info, CancellationToken.None));
        Assert.Equal("架空の音のサークル", Fact(shelf.Work(Audio), NameFields.Author));
        CheckSea(shelf.Work(Sea));
        // DLsite になければ hitomi.la。題名は手元のまま
        var stars = shelf.Work(Stars);
        Assert.Contains("原作:東方Project", stars.Tags);
        Assert.Contains("ジャンル:メガネ", stars.Tags);
        Assert.Equal("hoshi kakuu", Fact(stars, NameFields.Author));
        Assert.Null(Fact(stars, NameFields.Date));

        // 走査し直しても、漫画の題名を読み直しても残る。もう聞かない
        var (asked, askedHitomi) = (shelf.Site.Asked.Count, shelf.Hitomi.Asked.Count);
        shelf.Rescan();
        shelf.Library.ApplySeriesNames(shelf.Library.ListWorks());
        shelf.Rescan();
        CheckSea(shelf.Work(Sea));
        Assert.Contains("原作:東方Project", shelf.Work(Stars).Tags);
        Assert.True(await shelf.RoundAsync());
        Assert.Equal((asked, askedHitomi), (shelf.Site.Asked.Count, shelf.Hitomi.Asked.Count));
        Assert.Equal(["架空の音のサークル"], shelf.Collect.GetCreators().Select(c => c.Name)); // 本のサークルは作者別に足さない
        Assert.Contains("冊を調べました", shelf.Shell.BookInfoProgress, StringComparison.Ordinal);
    }

    /// <summary>送ってはいけない題名は、調べる回りを通しても 1 度も送らない。</summary>
    [Fact]
    public async Task ForbiddenTitles_AreNeverSent()
    {
        var shelf = Open();
        Assert.False(shelf.Shell.LookUpBookInfo); // はじめはオフ
        await shelf.Shell.DlsiteRound;
        Assert.Empty(shelf.Site.Asked);

        // R-18 を見ない設定: 全年齢の売り場だけ。R18 のフォルダーの本は送らず、hitomi.la にも聞かない
        await shelf.TurnOnAsync(adult: false);
        Assert.Equal(["架空の同人誌"], shelf.Shell.BookMedia.Where(m => m.IsPicked).Select(m => m.Text.Split('（')[0]));
        Assert.Equal(["架空の仕事", "架空の同人誌"], shelf.Shell.BookMedia.Select(m => m.Text.Split('（')[0]).Where(n => n.StartsWith("架空", StringComparison.Ordinal)).Order(StringComparer.Ordinal));
        Assert.True(await shelf.RoundAsync());
        Assert.NotEmpty(shelf.Site.Asked);
        Assert.DoesNotContain(shelf.Site.Asked, u => u.Contains("/maniax/fsr/", StringComparison.Ordinal) || u.Contains("架空の朝", StringComparison.Ordinal));
        Assert.Empty(shelf.Hitomi.Asked);

        // R-18 も見る設定。選んでいないメディア・隠したメディア・鍵付きは、変わらず送らない
        await shelf.TurnOnAsync();
        Assert.True(await shelf.RoundAsync());
        Assert.Contains(shelf.Site.Asked, u => u.Contains("/maniax/fsr/", StringComparison.Ordinal) && u.Contains("架空の朝", StringComparison.Ordinal));
        Assert.DoesNotContain(shelf.Site.Asked, u => u.Contains("だめ", StringComparison.Ordinal));
        // hitomi.la へは、どこにも題名を送らない
        Assert.NotEmpty(shelf.Hitomi.Asked);
        Assert.All(shelf.Hitomi.Asked, a => Assert.True(Uri.UnescapeDataString(a.Url).All(char.IsAscii), a.Url));
    }

    /// <summary>調べている途中で設定を変えたら、そのあとの本は送らない。</summary>
    [Fact]
    public async Task UnpickedDuringTheRound_StopsSending()
    {
        var shelf = Open();
        await shelf.TurnOnAsync(hitomi: false);
        shelf.Site.OnAsked = _ =>
        {
            shelf.Site.OnAsked = null;
            shelf.Shell.BookMedia.Single(m => m.IsPicked).IsPicked = false;
        };
        await shelf.RoundAsync();
        Assert.Single(shelf.Site.Asked, u => u.Contains("/fsr/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAdultFolder_NeverBecomesGeneral()
    {
        var shelf = Open();
        await shelf.TurnOnAsync();
        await shelf.RoundAsync();
        var work = shelf.Work(Morning);
        Assert.Equal("2026-10-11", Fact(work, NameFields.Date)); // 見つけてはいる
        Assert.Equal((null, AgeRating.R18), (work.SiteAgeRating, work.EffectiveAgeRating));
        shelf.Rescan();
        Assert.Equal(AgeRating.R18, shelf.Work(Morning).EffectiveAgeRating);
    }

    [Fact]
    public async Task HandMadeValues_RemovedTags_AndRenames_AreKept()
    {
        var shelf = Open();
        await shelf.TurnOnAsync();
        shelf.Catalog.SetTitleManually(shelf.Work(Stars).Id, "手で付けた題名");
        shelf.Shell.Reload();
        await shelf.RoundAsync();
        Assert.Equal("手で付けた題名", shelf.Work(Stars).Title);
        var work = shelf.Work(Sea);
        shelf.Library.SetWorkTags(work, [.. work.Tags.Where(t => t != "ジャンル:架空の癒し")]);
        shelf.Shell.Reload();
        await shelf.RoundAsync();
        Assert.DoesNotContain("ジャンル:架空の癒し", shelf.Work(Sea).Tags);

        var roots = shelf.Library.GetRoots();
        Assert.Null(shelf.Library.Rename(work, shelf.Library.PlanRename(work, roots, "好きな名前にした本")));
        const string renamed = @"同人誌\好きな名前にした本.zip";
        Assert.Equal(("架空の海の物語の本", "架空 波子"), (shelf.Work(renamed).Title, Fact(shelf.Work(renamed), NameFields.Author)));
        var asked = shelf.Site.Asked.Count;
        shelf.Rescan();
        await shelf.RoundAsync();
        Assert.Equal(("架空の海の物語の本", asked), (shelf.Work(renamed).Title, shelf.Site.Asked.Count));
    }

    [Fact]
    public async Task Candidates_AreChosenByTheOwner_WithNumbersAndLinksToo()
    {
        var shelf = Open();
        await shelf.TurnOnAsync(hitomi: false);
        await shelf.RoundAsync();
        Assert.True(shelf.Shell.UndecidedBooks >= 1);
        var card = HomeViewModel.Describe(HomeNumbers.Unknown, null, DateTime.UtcNow, undecidedDlsite: 1, undecidedBooks: 2)[4];
        Assert.Equal(ShellViewModel.DlsiteCandidatesLabel, card.Page);

        // ホームのカードから: 候補を 1 つ選ぶ
        var step = 0;
        shelf.Dialogs.Choice = options => step++ == 0 ? options.First(o => o.StartsWith("架空の山", StringComparison.Ordinal)) : step == 2 ? options.First(o => o.Contains("RJ01000013", StringComparison.Ordinal)) : null;
        await shelf.Shell.ChooseDlsiteWorksAsync();
        Assert.Equal(("架空の山の物語の本", "別の架空サークル"), (shelf.Work(Mountain).Title, Fact(shelf.Work(Mountain), NameFields.Author)));

        // 右クリックから: hitomi.la のページの URL で決める
        shelf.Dialogs.Choice = options => options.Single(o => o.StartsWith("作品番号", StringComparison.Ordinal));
        shelf.Dialogs.Typed = "https://hitomi.la/doujinshi/kakuu-101.html";
        await shelf.Shell.LookUpDlsiteWorkAsync(shelf.Row(Stars));
        Assert.Contains("原作:東方Project", shelf.Work(Stars).Tags);

        // どれでもない: 名前から読んだ値に戻し、もう聞かない
        shelf.Dialogs.Choice = options => options[^1];
        await shelf.Shell.LookUpDlsiteWorkAsync(shelf.Row(Mountain));
        Assert.Equal((null, null), (shelf.Work(Mountain).SiteAgeRating, Fact(shelf.Work(Mountain), NameFields.Date)));
        var asked = shelf.Site.Asked.Count;
        await shelf.RoundAsync();
        Assert.Equal(asked, shelf.Site.Asked.Count);
    }

    /// <summary>右クリックで押した 1 冊は、スイッチがオフでも調べる。鍵付きの本は、押しても題名を送らない。</summary>
    [Fact]
    public async Task ThePressedBook_IsLookedUp_ExceptLockedOnes()
    {
        var shelf = Open();
        (shelf.Shell.ShowR18, shelf.Shell.ShopNewsAdult) = (true, true);
        await shelf.Shell.LookUpDlsiteWorkAsync(shelf.Row(Sea)); // 1 つに決まれば、選ぶ窓を閉じるだけで入っている
        CheckSea(shelf.Work(Sea));
        Assert.Single(shelf.Site.Asked, u => u.Contains("/fsr/", StringComparison.Ordinal));

        var locked = new WorkRow(shelf.Work(Locked), "棚", RootState.Online);
        var shown = new List<string>();
        shelf.Dialogs.Choice = options => { shown.AddRange(options); return null; };
        await shelf.Shell.LookUpDlsiteWorkAsync(locked);
        Assert.Equal(2, shown.Count); // 番号を入れる・どれでもない
        Assert.DoesNotContain(shelf.Site.Asked, u => u.Contains("だめ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARegisteredAuthor_GivesTheNameToTheBook()
    {
        var shelf = Open();
        shelf.Collect.SaveCreator(null, new CreatorDraft("星野かくう", null, false, [], [new AccountRef(Sources.Hitomi, "artist/hoshi%20kakuu", "")]));
        shelf.Shell.UseRegisteredAuthors(shelf.Collect.GetCreators());
        File.Move(_temp.Combine("E", "棚", Stars), _temp.Combine("E", "棚", "同人誌", "星空の観測日誌の本.zip")); // 名前に作者のない本
        shelf.Rescan();
        await shelf.TurnOnAsync();
        await shelf.RoundAsync();
        var work = shelf.Work(@"同人誌\星空の観測日誌の本.zip");
        Assert.Equal(("星空の観測日誌の本", "星野かくう"), (work.Title, Fact(work, NameFields.Author)));
    }

    /// <summary>「店で探す」は、いつものブラウザーでページを開くだけ。店には何も聞かない。</summary>
    [Fact]
    public async Task ShopSearch_OpensThePage_WithoutAskingTheShop()
    {
        var shelf = Open();
        var opened = new List<string>();
        shelf.Shell.OpenShopPage = opened.Add;
        string Search(string path, string shop)
        {
            shelf.Shell.SelectedItem = shelf.Row(path);
            Assert.True(shelf.Shell.CanSearchShops);
            opened.Clear();
            shelf.Shell.SearchShopCommand.Execute(shop);
            return Uri.UnescapeDataString(Assert.Single(opened));
        }

        // 名前から読んだ題名で探す。区分の分からない本は、「R-18 の店・品も見る」がオンのときだけ成人向け
        Assert.Equal("https://www.dlsite.com/home/fsr/=/language/jp/keyword/架空の海の物語の本/", Search(Sea, Shops.Dlsite));
        shelf.Shell.ShopNewsAdult = true;
        Assert.Equal("https://booth.pm/ja/search/架空の海の物語の本?adult=include", Search(Sea, Shops.Booth));
        shelf.Shell.ShopNewsAdult = false;
        shelf.Shell.ShowR18 = true;
        Assert.Equal("https://ecs.toranoana.jp/tora_r/ec/app/catalog/list/?searchWord=架空の朝の物語の本", Search(Morning, Shops.Toranoana)); // R18 のフォルダーの本
        Assert.Empty(shelf.Site.Asked);

        // 作品が決まっていれば、DLsite はそのページ
        await shelf.TurnOnAsync(hitomi: false);
        await shelf.RoundAsync();
        Assert.Equal("https://www.dlsite.com/maniax/work/=/product_id/RJ01000011.html", Search(Sea, Shops.Dlsite));

        // 音声作品にはない
        shelf.Shell.SelectedItem = shelf.Row(Audio);
        Assert.Equal((false, false, true), (shelf.Shell.HasShopSearch, shelf.Shell.CanSearchShops, shelf.Shell.CanLookUpSiteInfo));
    }

    /// <summary>右クリックには、「題名と作者を調べる…」と「情報を調べる…」の、使える方だけを出す。</summary>
    [Fact]
    public void Menu_ShowsTheLookupThatWorksForTheBook()
    {
        var shelf = Open();
        shelf.Shell.ShowR18 = true;
        (bool Series, bool Info, bool Shops) Menu(string path)
        {
            shelf.Shell.SelectedItem = shelf.Row(path);
            return (shelf.Shell.CanLookUpSeriesName, shelf.Shell.CanLookUpSiteInfo, shelf.Shell.HasShopSearch);
        }
        Assert.Equal((false, true, true), Menu(Sea));
        Assert.Equal((false, true, true), Menu(Morning)); // 同人誌の印はないが、自分で足したメディアの本
        Assert.Equal((true, false, false), Menu(Plain)); // 基本のメディアだけにある漫画
        Assert.Equal((false, true, false), Menu(Audio));
    }

    /// <summary>題名の検索で断られたら、その本を覚え、次の日は次の本から進む。</summary>
    [Fact]
    public async Task ATitleThatIsRefused_IsSkippedTheNextDay()
    {
        var now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var shelf = Open(() => now);
        await shelf.TurnOnAsync(hitomi: false);
        shelf.Site.Refuses = "架空の海の物語";
        Assert.False(await shelf.RoundAsync());
        var key = DlsiteBookShelf.KeyOf(Sea, WorkUnit.File)!;
        Assert.Equal((DlsiteInfoState.NotFound, now), (shelf.Books.Get(key)!.State, shelf.Books.Get(key)!.CheckedAt));
        var asked = shelf.Site.Asked.Count;
        Assert.False(await shelf.RoundAsync()); // 休んでいる間は聞かない
        Assert.Equal(asked, shelf.Site.Asked.Count);

        now += TimeSpan.FromDays(1);
        Assert.True(await shelf.RoundAsync());
        Assert.Single(shelf.Site.Asked, u => u.Contains("架空の海の物語", StringComparison.Ordinal));
        Assert.Equal("2026-10-11", Fact(shelf.Work(Morning), NameFields.Date));
    }

    /// <summary>前の決め方で残った本は、検索し直さずに、候補の中から決め直す。題名を送ってはいけない本と、持ち主が決めた本は、そのまま。</summary>
    [Fact]
    public async Task WaitingBooks_AreDecidedAgain_WithoutSearching()
    {
        var shelf = Open();
        // 前の版の記録：DLsite の候補は 1 つ。サイトの付けた英字の作者がいたので、決まらなかった
        BookInfo Old(string path, string title, string id, DlsiteInfoState state = DlsiteInfoState.Undecided) =>
            new(DlsiteBookShelf.KeyOf(path, WorkUnit.File)!, title, DateTimeOffset.Now, state, Candidates: [new(id, title, "架空サークル", ["架空 波子"])], Adult: true) { AskedTitle = true };
        foreach (var (from, to) in new[] { (Sea, Plainly), (Morning, Adultly), (Mountain, Declined) })
            File.Copy(Path.Combine(_temp.Combine("E", "棚"), from), Path.Combine(_temp.Combine("E", "棚"), to));
        shelf.Rescan();
        shelf.Catalog.SetPageAuthors(new[] { Plainly, Adultly, Declined }.ToDictionary(p => shelf.Work(p).Id, _ => (IReadOnlyList<string>)["kakuu namiko"]));
        shelf.Shell.Reload();
        var store = new BookInfoStore(_temp.Combine("data", BookInfoWatcher.FileName));
        store.Put(Old(Plainly, "架空の海の物語の本", "RJ01000011"));
        store.Put(Old(Adultly, "架空の朝の物語の本", "RJ01000015"));
        store.Put(Old(Declined, "架空の山の物語の本", "RJ01000013", DlsiteInfoState.Declined));
        var books = new BookInfoWatcher(_temp.Combine("data"), shelf.Info, new ShopNewsWatcher(_temp.Combine("data"), shelf.Site, gap: TimeSpan.Zero), new HitomiReader(shelf.Hitomi.Handler, null, TimeSpan.Zero));
        List<DlsiteBookSubject> Subjects(bool adult) => [.. DlsiteBookShelf.SubjectsOf(shelf.Library.ListWorks().Where(w => w.SourcePath is Plainly or Adultly or Declined), shelf.Library.GetMediaDefinitions(),
            shelf.Library.GetMediaDefinitions().Select(m => m.Id).ToHashSet(), _ => false, adult)];

        Assert.DoesNotContain(books.Due(Subjects(adult: false), onHitomi: false), s => s.Work.SourcePath == Adultly); // R18 の本は、番号も送らない
        var due = books.Due(Subjects(adult: true), onHitomi: false);
        Assert.Equal([Plainly, Adultly], due.Select(s => s.Work.SourcePath).Order(StringComparer.Ordinal));
        foreach (var subject in due)
            Assert.Equal(DlsiteInfoState.Sure, (await books.LookUpAsync(subject, onHitomi: false, CancellationToken.None))!.State);
        Assert.Equal(2, shelf.Site.Asked.Count);
        Assert.All(shelf.Site.Asked, u => Assert.Contains("product.json", u, StringComparison.Ordinal)); // 作品のページだけ。検索はしない
        Assert.Equal(("架空 波子", "架空サークル"), (books.Get(DlsiteBookShelf.KeyOf(Plainly, WorkUnit.File)!)!.Work!.Authors![0], books.Get(DlsiteBookShelf.KeyOf(Plainly, WorkUnit.File)!)!.Work!.MakerName));
        Assert.Empty(books.Due(Subjects(adult: true), onHitomi: false));
    }

    /// <summary>候補の作品が店からなくなっていたら、選んでもらうのを待つまま残し、何度も聞かない。</summary>
    [Fact]
    public async Task AWaitingBook_WhoseWorkIsGone_IsAskedOnce()
    {
        var shelf = Open();
        File.Copy(Path.Combine(_temp.Combine("E", "棚"), Sea), Path.Combine(_temp.Combine("E", "棚"), Plainly));
        shelf.Rescan();
        var key = DlsiteBookShelf.KeyOf(Plainly, WorkUnit.File)!;
        new BookInfoStore(_temp.Combine("data", BookInfoWatcher.FileName)).Put(new(key, "架空の海の物語の本", DateTimeOffset.Now, DlsiteInfoState.Undecided, Candidates: [new("RJ01000099", "架空の海の物語の本", "架空サークル")], Adult: true) { AskedTitle = true });
        var books = new BookInfoWatcher(_temp.Combine("data"), shelf.Info, new ShopNewsWatcher(_temp.Combine("data"), shelf.Site, gap: TimeSpan.Zero), new HitomiReader(shelf.Hitomi.Handler, null, TimeSpan.Zero));
        List<DlsiteBookSubject> subjects = [.. DlsiteBookShelf.SubjectsOf(shelf.Library.ListWorks().Where(w => w.SourcePath == Plainly), shelf.Library.GetMediaDefinitions(), shelf.Library.GetMediaDefinitions().Select(m => m.Id).ToHashSet(), _ => false, true)];
        var found = (await books.LookUpAsync(Assert.Single(books.Due(subjects, onHitomi: false)), onHitomi: false, CancellationToken.None))!;
        Assert.Equal((DlsiteInfoState.Undecided, 1), (found.State, found.Choices.Count));
        Assert.Empty(books.Due(subjects, onHitomi: false));
    }

    /// <summary>作者もサークルも分からない本から調べる。</summary>
    [Fact]
    public void BooksWithoutAnyName_ComeFirst()
    {
        var shelf = Open();
        File.Copy(Path.Combine(_temp.Combine("E", "棚"), Sea), Path.Combine(_temp.Combine("E", "棚"), Plainly));
        shelf.Rescan();
        var works = shelf.Library.ListWorks().Where(w => w.SourcePath is Plainly or Sea or Mountain or Stars).Select(w => w with { CreatedAt = w.SourcePath == Plainly ? new(2020, 1, 1) : w.SourcePath == Mountain ? new(2027, 1, 1) : new(2026, 1, 1) });
        var due = shelf.Books.Due(DlsiteBookShelf.SubjectsOf(works, shelf.Library.GetMediaDefinitions(), shelf.Library.GetMediaDefinitions().Select(m => m.Id).ToHashSet(), _ => false, true), onHitomi: false);
        Assert.Equal([Plainly, Mountain], due.Select(s => s.Work.SourcePath).Take(2)); // 分からない本は古くても先。その次は、新しい順
        Assert.Equal(4, due.Count);
    }

    /// <summary>hitomi.la が混んでいるときは、DLsite の結果だけを残し、あとで hitomi.la から続ける。</summary>
    [Fact]
    public async Task HitomiResting_ContinuesLater_WithoutAskingDlsiteAgain()
    {
        var now = new DateTimeOffset(2027, 1, 1, 9, 0, 0, TimeSpan.FromHours(9));
        var shelf = Open(() => now);
        await shelf.TurnOnAsync();
        shelf.Hitomi.Refusal = HttpStatusCode.ServiceUnavailable;
        Assert.False(await shelf.RoundAsync());
        Assert.Single(shelf.Hitomi.Asked);
        CheckSea(shelf.Work(Sea)); // DLsite の分は進む
        Assert.DoesNotContain("原作:東方Project", shelf.Work(Stars).Tags);

        (shelf.Hitomi.Refusal, now) = (null, now + TimeSpan.FromHours(2));
        var asked = shelf.Site.Asked.Count;
        Assert.True(await shelf.RoundAsync());
        Assert.Equal(asked, shelf.Site.Asked.Count);
        Assert.Contains("原作:東方Project", shelf.Work(Stars).Tags);
    }
}
