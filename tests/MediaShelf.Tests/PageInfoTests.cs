using System.IO;
using System.Text.Json;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Core.Catalog;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 保存したページの作者とタグ（2026-12-30 ユーザー希望「rule34videoから動画をDLするときにタグや作者も一緒に入れて、移行先の候補に表示する」）:
/// 作品に付け、新着の整理の「入れる先」に、作者のフォルダーとタグと同じ名前のフォルダーを出す。名前はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class PageInfoTests : IDisposable
{
    private const string Video = @"1_video\@tmp\Sample Artist\架空の動画 [rule34video-123].mp4";
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _root, _data;

    public PageInfoTests()
    {
        (_root, _data) = (_temp.Combine("E", "Library"), _temp.Combine("data"));
        Directory.CreateDirectory(_root);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(Path.Combine(_data, "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin(), new OperationJournal(Path.Combine(_data, "journal", "operations.jsonl")));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Full(string relative) => Path.Combine(_root, relative);

    private string Write(string relative)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(relative))!);
        File.WriteAllBytes(Full(relative), [1, 2, 3]);
        return Full(relative);
    }

    private Store Collect(PageInfo info)
    {
        var store = new Store(Path.Combine(_data, CollectImport.FileName));
        CollectImport.MarkOwned(store);
        store.RecordPageInfo(Sources.Rule34Video, "123", info);
        store.RecordSaved(Sources.Rule34Video, "123", null, "架空の動画", Full(Video));
        return store;
    }

    private ShellViewModel Shell(Dialogs? dialogs = null)
    {
        var rootId = _library.AddRoot(_root).Root?.Id ?? _library.GetRoots().Single().Root.Id;
        var video = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Video);
        _library.SaveMediaDefinition(video.Id, video.Name, video.Icon, video.OpenAs, video.Extensions, [new MediaFolder(rootId, "1_video")], null);
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs ?? new Dialogs(),
            settings: new ViewSettingsStore(Path.Combine(_data, "settings.json")), dataDirectory: _data));
        shell.Reload();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);
        return shell;
    }

    private static async Task TakeInAsync(ShellViewModel shell, string path)
    {
        await shell.TakeInSavedAsync([path]);
        await shell.WhenSavedTakenIn();
    }

    private WorkSummary Work() => _library.ListWorks().Single(w => w.SourcePath.EndsWith(".mp4", StringComparison.Ordinal));

    private static List<string> Authors(WorkSummary work) => [.. work.Facts.Where(f => f.Field == "author").Select(f => f.Value)];

    [Fact]
    public void TheAuthorsAndTagsOfThePage_AreAttached_AndStayAcrossScansAndMoves() => UiThread.Run(async () =>
    {
        var path = Write(Video);
        Collect(new(["Sample Artist", "Second Artist"], ["long hair", "sample character"]));
        var shell = Shell();

        await TakeInAsync(shell, path);

        Assert.Equal(["Sample Artist", "Second Artist"], Authors(Work()));
        Assert.Equal(["sample character", "長い髪"], Work().Tags.Order(StringComparer.Ordinal)); // 表にあるタグは、AI のタグと同じ日本語
        Assert.Equal("Sample Artist", shell.Works.Single().Author);

        // 走査し直しても・移しても残る。手で外したタグは、付け直さない
        _library.SetWorkTags(Work(), ["sample character"]);
        var root = _library.GetRoots().Single();
        _library.ScanRoot(root);
        await TakeInAsync(shell, path);
        Assert.Equal(["Sample Artist", "Second Artist"], Authors(Work()));
        Assert.Equal(["sample character"], Work().Tags);
        Directory.CreateDirectory(Full(@"1_video\架空の作品"));
        Assert.Null(_library.MoveWorkTo(Work(), root.Root.Id, @"1_video\架空の作品", _library.GetRoots()).Error);
        Assert.StartsWith(@"1_video\架空の作品\", Work().SourcePath);
        Assert.Contains("Second Artist", Authors(Work()));
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Contains("Second Artist", Authors(Work()));
        Assert.Equal(["sample character"], Work().Tags);
    });

    /// <summary>投稿した日は、名前に日付のない作品にだけ出す。手で直した日付は変えない。</summary>
    [Fact]
    public void ThePostingDay_IsShown_UnlessTheNameOrAPersonSaysOtherwise() => UiThread.Run(async () =>
    {
        const string dated = @"1_video\@tmp\Sample Artist\20240105-架空の動画.mp4";
        var (path, other) = (Write(Video), Write(dated));
        var store = Collect(new(["Sample Artist"], []) { Posted = new(2026, 12, 30) });
        store.RecordPageInfo(Sources.Rule34Video, "124", new([], []) { Posted = new(2026, 12, 30) });
        store.RecordSaved(Sources.Rule34Video, "124", null, "架空の動画", other);
        var shell = Shell();

        await TakeInAsync(shell, path);
        await TakeInAsync(shell, other);

        WorkSummary Of(string relative) => _library.ListWorks().Single(w => w.SourcePath == relative);
        Assert.Equal("2026-12-30", Of(Video).FirstFact("date"));
        Assert.Equal(new DateOnly(2026, 12, 30), WorkDates.Of(Of(Video)));
        Assert.Equal("2024-01-05", Of(dated).FirstFact("date"));

        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Equal("2026-12-30", Of(Video).FirstFact("date"));
        _store.SetFactsManually(Of(Video).Id, "date", ["2025-01-01"]);
        await TakeInAsync(shell, path);
        Assert.Equal("2025-01-01", Of(Video).FirstFact("date"));
    });

    /// <summary>前に hitomi.la から保存した作品は、番号で記録を読んで付ける。消えた作品はもう聞かない。断られたら、続きは次に開いたとき。</summary>
    [Fact]
    public void WorksSavedEarlierFromHitomi_GetTheTagsAndTheDay() => UiThread.Run(async () =>
    {
        string Saved(int id) => $@"1_video\架空の本 {id}.mp4";
        var store = Collect(new(["Sample Artist"], []));
        foreach (var id in new[] { 101, 102, 103, 104 })
        {
            store.RecordSaved(Sources.Hitomi, $"{id}", null, $"架空の本 {id}", Full(Saved(id)));
            if (id != 104) // 104 は、もうファイルがない
                Write(Saved(id));
        }
        store.RecordPageInfo(Sources.Hitomi, "103", new([], []));
        var site = new MediaShelf.Collecting.Tests.FakeHitomiSite();
        site.Add(101, "架空の本 101", "japanese", ["sample artist"], "touhou project");
        var shell = Shell();
        _library.ScanRoot(_library.GetRoots().Single());
        await shell.ReloadAsync();
        WorkSummary Of(int id) => _library.ListWorks().Single(w => w.SourcePath == Saved(id));

        site.Refusal = System.Net.HttpStatusCode.ServiceUnavailable;
        shell.StartSavedInfo(new(site.Handler, gap: TimeSpan.Zero), TimeSpan.Zero);
        Assert.Equal(0, await shell.SavedInfoRead);
        Assert.Single(site.Asked); // 断られたら、そこでやめる
        Assert.Empty(Of(101).Tags);

        // 裏で付けても、選んでいる作品は動かない
        shell.SelectedItem = shell.Works.Single(w => w.Work.Id == Of(102).Id);
        site.Refusal = null;
        site.Asked.Clear();
        shell.StartSavedInfo(new(site.Handler, gap: TimeSpan.Zero), TimeSpan.Zero);
        Assert.Equal(1, await shell.SavedInfoRead);
        Assert.Equal(["ジャンル:メガネ", "原作:東方Project"], Of(101).Tags.Order(StringComparer.Ordinal));
        Assert.Equal("2026-12-30", Of(101).FirstFact("date"));
        Assert.Equal(["/101.js", "/102.js"], site.Asked.Select(a => a.Url[a.Url.LastIndexOf('/')..]).Order(StringComparer.Ordinal));
        Assert.Contains(shell.Works, w => w.Work.Tags.Contains("原作:東方Project")); // 出ている一覧にも入る
        Assert.Equal([Of(102).Id], shell.SelectedWorks.Select(w => w.Work.Id));
        Assert.Equal(Of(102).Id, shell.SelectedWork?.Work.Id);

        site.Asked.Clear();
        shell.StartSavedInfo(new(site.Handler, gap: TimeSpan.Zero), TimeSpan.Zero);
        Assert.Equal(0, await shell.SavedInfoRead);
        Assert.DoesNotContain(site.Asked, a => a.Url.Contains("/101.js", StringComparison.Ordinal) || a.Url.Contains("/103.js", StringComparison.Ordinal));
    });

    private void Book(string relative, int pages)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(relative))!);
        using var zip = System.IO.Compression.ZipFile.Open(Full(relative), System.IO.Compression.ZipArchiveMode.Create);
        for (var n = 1; n <= pages; n++)
            using (var page = zip.CreateEntry($"{n:000}.png").Open())
                page.Write([0xFF, 0xFB, 0x90, (byte)n]);
    }

    private ShellViewModel BookShell()
    {
        var rootId = _library.AddRoot(_root).Root!.Id;
        _library.AddMediaDefinition("架空の本棚", "book", MediaKind.Manga, ["zip"], [new(rootId, "2_book")], null);
        var shell = Shell();
        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        return shell;
    }

    /// <summary>2027-01-01 ユーザー報告「hitomi.laでDLしたものでタイトルが数字の列になってることがある」。</summary>
    [Fact]
    public void BooksSavedUnderTheirNumber_GetTheirTitle() => UiThread.Run(async () =>
    {
        var store = Collect(new(["Sample Artist"], []));
        void Saved(string id, string relative, string title = "| Hitomi.la")
        {
            store.RecordSaved(Sources.Hitomi, id, null, title, Full(relative));
            store.AddDownloadLog(Sources.Hitomi, id, title, null, Full(relative));
        }
        foreach (var (id, folder) in new[] { ("3000001", @"2_book\@tmp\架空の作家"), ("3000002", @"2_book\作者^架空の作家"), ("3000003", @"2_book\@tmp\架空の作家"), ("12", @"2_book\架空の連載") })
        {
            Book($@"{folder}\{id}.zip", 2);
            Saved(id, $@"2_book\@tmp\架空の作家\{id}.zip"); // 3000002 は、保存したあとで移した。12 は、番号が同じだけの別の本
        }
        Book(@"2_book\@tmp\架空の作家\架空の題名 一.zip", 5); // 同じ題名の本が、もうある
        Saved("3000004", @"2_book\@tmp\架空の作家\3000004.zip"); // もう手元にない
        Saved("3000005", @"2_book\@tmp\架空の作家\架空の本.zip", "架空の本");
        Book(@"2_book\@tmp\架空の作家\架空の本.zip", 1);
        var site = new MediaShelf.Collecting.Tests.FakeHitomiSite();
        site.Add(3000001, "架空の題名 一", "japanese", ["sample artist"]);
        site.Add(3000002, "架空の題名/二", "japanese", ["sample artist"], "touhou project");
        site.Add(3000003, "3000003", "japanese", ["sample artist"]); // 題名が本当に番号の本
        site.Add(3000004, "架空の題名 四", "japanese", ["sample artist"]);
        site.Add(3000005, "架空の本", "japanese", ["sample artist"]);
        site.Add(12, "架空の題名 十二", "japanese", ["sample artist"]);
        site.PageCounts[3000002] = 2;
        var shell = BookShell();

        shell.StartSavedInfo(new(site.Handler, gap: TimeSpan.Zero), TimeSpan.Zero);
        await shell.SavedInfoRead;

        Assert.Equal(
            [@"2_book\@tmp\架空の作家\3000003.zip", @"2_book\@tmp\架空の作家\架空の本.zip", @"2_book\@tmp\架空の作家\架空の題名 一 (2).zip", @"2_book\@tmp\架空の作家\架空の題名 一.zip",
             @"2_book\作者^架空の作家\架空の題名_二.zip", @"2_book\架空の連載\12.zip"],
            _library.ListWorks().Select(w => w.SourcePath).Order(StringComparer.Ordinal));
        Assert.All(_library.ListWorks(), w => Assert.True(File.Exists(Full(w.SourcePath))));
        var second = _library.ListWorks().Single(w => w.SourcePath.EndsWith("二.zip", StringComparison.Ordinal));
        Assert.Contains("原作:東方Project", second.Tags); // 直したあとの名前でも、タグが付く
        Assert.Contains(shell.Works, w => w.Work.Id == second.Id && w.Title == "架空の題名_二");
        Assert.Equal("架空の題名 四", store.GetDownloadLog().Single(l => l.ExternalId == "3000004").Title); // 手元にないものは、記録だけ
        Assert.Equal("架空の本", store.GetDownloadLog().Single(l => l.ExternalId == "3000005").Title);

        // 2 回目は、もう聞かない
        site.Asked.Clear();
        shell.StartSavedInfo(new(site.Handler, gap: TimeSpan.Zero), TimeSpan.Zero);
        await shell.SavedInfoRead;
        Assert.DoesNotContain(site.Asked, a => a.Url.Contains("/300000", StringComparison.Ordinal));
    });

    /// <summary>保存したあとで移した本にも、名前で見つけて付ける。同じ名前の別の本（ページ数が違う・2 冊ある）には付けない。</summary>
    [Fact]
    public void BooksMovedAfterSaving_GetTheTags_WhenTheyAreSurelyTheSame() => UiThread.Run(async () =>
    {
        var store = Collect(new(["Sample Artist"], []));
        var site = new MediaShelf.Collecting.Tests.FakeHitomiSite();
        foreach (var (id, title) in new[] { (3000001, "架空の本 一"), (3000002, "架空の本 二"), (3000003, "架空の本 三") })
        {
            store.RecordSaved(Sources.Hitomi, $"{id}", null, title, Full($@"2_book\@tmp\架空の作家\{title}.zip"));
            site.Add(id, title, "japanese", ["sample artist"], "touhou project");
            site.PageCounts[id] = 3;
        }
        Book(@"2_book\整理済み\架空の本 一.zip", 3);
        Book(@"2_book\整理済み\架空の本 二.zip", 8); // ページ数が違う
        Book(@"2_book\整理済み\架空の本 三.zip", 3);
        Book(@"2_book\別の棚\架空の本 三.zip", 3);
        store.RememberLocalName("artist/sample artist", "架空の作家");
        var shell = BookShell();

        shell.StartSavedInfo(new(site.Handler, gap: TimeSpan.Zero), TimeSpan.Zero);
        Assert.Equal(1, await shell.SavedInfoRead);

        var tagged = Assert.Single(_library.ListWorks(), w => w.Tags.Count > 0);
        Assert.Equal(@"2_book\整理済み\架空の本 一.zip", tagged.SourcePath);
        Assert.Equal(["ジャンル:メガネ", "原作:東方Project"], tagged.Tags.Order(StringComparer.Ordinal));
        Assert.Equal(["架空の作家"], Authors(tagged));
        Assert.Equal("2026-12-30", tagged.FirstFact("date"));
    });

    /// <summary>手で直した作者は、ページの作者で変えない。</summary>
    [Fact]
    public void AnAuthorFixedByHand_IsKept() => UiThread.Run(async () =>
    {
        var path = Write(Video);
        var shell = Shell();
        _library.ScanRoot(_library.GetRoots().Single());
        _store.SetFactsManually(Work().Id, "author", ["手で決めた作者"]);
        Collect(new(["Sample Artist"], ["sample character"]));

        await TakeInAsync(shell, path);

        Assert.Equal(["手で決めた作者"], Authors(Work()));
        Assert.Equal(["sample character"], Work().Tags);
    });

    [Fact]
    public void TheInbox_OffersTheFoldersOfTheAuthorsAndTheTags() => UiThread.Run(async () =>
    {
        foreach (var folder in new[] { @"1_video\作者^Second Artist", @"1_video\原作^Sample_Character", @"1_video\長い髪", @"1_video\シリーズ\another", @"1_video\@tmp\another" })
            Directory.CreateDirectory(Full(folder));
        var path = Write(Video);
        Collect(new(["Sample Artist", "Second Artist"], ["sample character (sample show)", "another", "long hair", "no folder"]));
        var dialogs = new Dialogs();
        var shell = Shell(dialogs);
        await TakeInAsync(shell, path);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.SelectedItem = shell.Works.Single();
        await CollectWindow.WaitAsync(() => shell.AuthorDestinations.Count == 3, "入れる先の候補");

        // 作者のフォルダー（あるもの）→ タグと同じ名前のフォルダー（2 つまで。新着の整理のフォルダーの中は出さない）
        Assert.Equal(@"1_video\作者^Second Artist", shell.AuthorDestinations[0].RelativePath);
        var tags = shell.AuthorDestinations.Skip(1).ToList();
        Assert.All(tags, t => Assert.Equal((DestinationKind.Tag, "タグ"), (t.Kind, t.Reason)));
        Assert.All(tags, t => Assert.Contains(t.RelativePath, new[] { @"1_video\原作^Sample_Character", @"1_video\長い髪", @"1_video\シリーズ\another" }));
        Assert.Equal(shell.AuthorDestinations, shell.DestinationMenu.Take(3));
        Assert.StartsWith("タグ: ", tags[0].MenuHeader);
        Assert.Contains($"タグ「{tags[0].Tag}」と同じ名前のフォルダー", tags[0].Note);

        // 新しいフォルダーの名前の候補: 作者 → サイトのタグ
        await shell.MoveToCommand.ExecuteAsync(shell.NewFolderDestination);
        Assert.Equal(["作者^Sample Artist", "作者^Second Artist", "sample character (sample show)", "another", "長い髪", "no folder"], dialogs.Asked!.Ideas);

        await shell.MoveToCommand.ExecuteAsync(tags[0]);
        Assert.True(File.Exists(Path.Combine(Full(tags[0].RelativePath), Path.GetFileName(Video))));
    });

    /// <summary>2026-12-31 ユーザー希望「整理で入れる先に作者別を出さないでほしい。出すなら、その動画の作者のみ」。</summary>
    [Fact]
    public void TheInbox_NeverOffersTheFoldersOfOtherAuthors() => UiThread.Run(async () =>
    {
        foreach (var folder in new[] { @"1_video\作者^Sample Artist", @"1_video\作者^Someone Else", @"1_video\作者^another", @"1_video\シリーズ" })
            Directory.CreateDirectory(Full(folder));
        var path = Write(Video);
        Collect(new(["Sample Artist"], ["another"])); // タグが、ほかの作者の名前と同じ
        var shell = Shell();
        await TakeInAsync(shell, path);
        var root = shell.Works.Single().Work.RootId;
        shell.SeedRecentDestination(root, @"1_video\作者^Someone Else"); // 前に、ほかの作品をここへ移した
        shell.SeedRecentDestination(root, @"1_video\シリーズ");
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.SelectedItem = shell.Works.Single();
        await shell.FolderNamesRead;
        await CollectWindow.WaitAsync(() => shell.AuthorDestinations.Count > 0, "入れる先の候補");

        Assert.Equal([@"1_video\作者^Sample Artist"], shell.AuthorDestinations.Select(d => d.RelativePath));
        Assert.Equal([@"1_video\シリーズ"], shell.RecentDestinations.Select(d => d.RelativePath));
        Assert.Equal([@"1_video\作者^Sample Artist", @"1_video\シリーズ"], shell.DestinationMenu.Take(2).Select(d => d.RelativePath));
        var top = shell.Destinations.Single(d => d.RelativePath == "1_video");
        await top.EnsureLoadedAsync();
        Assert.Contains(top.Children, c => c.RelativePath == @"1_video\シリーズ");
        Assert.DoesNotContain(top.Children, c => c.RelativePath.Contains("作者^", StringComparison.Ordinal));

        // ほかの画面の「入れる先」では、これまでどおり並べる
        shell.ShowNavPage("フォルダー");
        top = shell.Destinations.Single(d => d.RelativePath == "1_video");
        await top.EnsureLoadedAsync();
        Assert.Contains(top.Children, c => c.RelativePath == @"1_video\作者^Someone Else");
    });

    [Theory]
    [InlineData("作者^架空の作家", "架空の作家")]
    [InlineData("Sample_Character", "samplecharacter")]
    [InlineData("ｓａｍｐｌｅ-show", "sampleshow")]
    [InlineData("架空の子 (架空の作品)", "架空の子(架空の作品)", "架空の子", "架空の作品")]
    [InlineData("3d")]
    [InlineData("猫")]
    [InlineData("猫耳", "猫耳")]
    public void FolderNamesAndTags_AreComparedLoosely(string name, params string[] keys) => Assert.Equal(keys, ShellViewModel.FolderKeys(name));

    private const string Page = """
        <!doctype html><title>架空の動画</title>
        <div class="info">
          <a href="/models/sample-artist/"><img src="x.png"> Sample  Artist </a><a href="https://www.rule34video.com/models/second-artist/">Second Artist</a>
          <a href="/members/5/">架空の投稿者</a>
          <a href="/categories/sample-show/">Sample Show</a>
          <a href="/tags/12/">sample character</a><a href="/tags/13/">long hair</a><a href="/tags/14/">1080p</a><a href="/tags/">すべてのタグ</a>
          <a href="/tags/suggest/">+ | Suggest</a><a href="https://example.com/tags/15/">ほかのサイト</a>
        </div>
        <div class="aside_wrap"><a href="/models/popular/">人気の作者</a><a href="/tags/99/">人気のタグ</a></div>
        """;

    /// <summary>本物のブラウザ（見えない窓）で、架空の作品のページから読む。</summary>
    [Fact]
    public void ThePageScript_ReadsOnlyTheWorksOwnLinks() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
        }, _ => Page);
        try
        {
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("Rule34Video");
            await CollectWindow.WaitAsync(() => collect.Browsers.Any(b => b.Page == Sources.Rule34Video && b.Browser.CoreWebView2 is { } core
                && core.Source.Contains("rule34video", StringComparison.Ordinal)), "Rule34Video の画面");
            for (var i = 0; i < 200 && await collect.RunAsync(Sources.Rule34Video, "document.readyState + document.querySelectorAll('.aside_wrap a').length") != "\"complete2\""; i++)
                await Task.Delay(50);

            var info = PageInfo.Parse(await collect.RunAsync(Sources.Rule34Video, PageInfo.Script(Sources.Rule34Video)));

            Assert.NotNull(info);
            Assert.Equal(["Sample Artist", "Second Artist"], info.Authors);
            Assert.Equal(["Sample Show", "sample character", "long hair"], info.Tags);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    private sealed class Dialogs : IDialogService
    {
        public NewFolderRequest? Asked { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public NewFolderAnswer? AskNewFolder(NewFolderRequest request)
        {
            Asked = request;
            return null;
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }
}
