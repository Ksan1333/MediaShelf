using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>品番のある動画の見出しと、作品のページから入れる情報（docs/design/features/av-info.md）。品番・名前はすべて架空。外へは聞かない。</summary>
[Collection(ViewCollection.Name)]
public sealed class VideoInfoTests : IDisposable
{
    private const string Sea = @"動画\KAKU-012 手元の名前.mp4";
    private static readonly VideoPage Found = new("架空の海の記録", ["118kaku00012"], ["見本 花子", "架空 さくら", "見本 一郎", "架空 二郎"], "架空メーカー", "架空の記録", ["旅"], "2026-10-09");

    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly Answers _dialogs = new();
    private readonly string _root, _data;

    public VideoInfoTests()
    {
        (_root, _data) = (_temp.Combine("E", "棚"), _temp.Combine("data"));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(Path.Combine(_data, "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(Path.Combine(_data, "journal", "operations.jsonl")));
        new Store(Path.Combine(_data, CollectImport.FileName)).SetSetting(CollectImport.OwnerKey, "1");
    }

    public void Dispose()
    {
        // 裏の読み込み（登録した作者など）が終わって、DB を離すまで待つ
        for (var i = 0; i < 100; i++)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                using var free = File.Open(Path.Combine(_data, CollectImport.FileName), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
        }
        _temp.Dispose();
    }

    private ShellViewModel Open(params string[] files)
    {
        foreach (var file in files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, file))!);
            File.WriteAllBytes(Path.Combine(_root, file), [1, 2, 3]);
        }
        if (_library.GetRoots().Count == 0)
            _library.AddRoot(_root);
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), _dialogs, settings: new ViewSettingsStore(Path.Combine(_data, "view.json")), dataDirectory: _data));
        shell.StartDlsiteLookup(TimeSpan.FromHours(1));
        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.ShowR18 = true;
        return shell;
    }

    private WorkSummary Work(string path) => _library.ListWorks().Single(w => w.SourcePath == path);

    private static IEnumerable<string> Facts(WorkSummary work, string field) => work.Facts.Where(f => f.Field == field).Select(f => f.Value);

    [Fact]
    public void Grouping_MakesAHeadingForEachHeadWithTwoOrMore() => UiThread.Run(() =>
    {
        var shell = Open(@"動画\KAKU-012 a.mp4", @"動画\4KKAKU-013 b.mp4", @"動画\MIHO-101 c.mp4", @"動画\MIHO-104 KAKU-999 d.mp4", @"動画\SORA-008 e.mp4", @"動画\架空の散歩.mp4");
        shell.ColumnCount = 4;
        shell.GroupBy = GroupBy.Product;
        List<string> Headers() => [.. shell.Rows.OfType<GroupHeaderRow>().Select(h => h.Label)];
        Assert.Equal(["KAKU", "MIHO", "ほかの品番", "品番なし"], Headers());
        Assert.Equal(6, shell.Works.Count);

        _library.SetWorkTags(Work(@"動画\KAKU-012 a.mp4"), ["メーカー:架空メーカー"]);
        shell.Reload();
        Assert.Equal(["KAKU　架空メーカー", "MIHO", "ほかの品番", "品番なし"], Headers());
        return Task.CompletedTask;
    });

    [Fact]
    public void ThePage_IsPutIntoTheVideo_AndStaysAcrossScansAndRenames() => UiThread.Run(async () =>
    {
        var shell = Open(Sea, @"動画\MIHO-101 別の動画.mp4");
        shell.GroupBy = GroupBy.Product;

        Assert.True(await shell.ApplyVideoPageAsync("KAKU-012", Found));

        void Check(string path)
        {
            var work = Work(path);
            Assert.Equal("KAKU-012 架空の海の記録", work.Title); // 品番は題名に残す
            Assert.Equal(["架空 さくら", "見本 一郎", "見本 花子"], Facts(work, "author").Order(StringComparer.Ordinal)); // 作者は 3 人まで
            Assert.Equal("2026-10-09", work.FirstFact("date"));
            Assert.Equal(["シリーズ:架空の記録", "ジャンル:旅", "メーカー:架空メーカー", "出演:架空 さくら", "出演:架空 二郎", "出演:見本 一郎", "出演:見本 花子"], work.Tags.Order(StringComparer.Ordinal));
        }
        Check(Sea);
        Assert.Equal("KAKU-012 架空の海の記録", shell.Works.Single(w => w.Work.SourcePath == Sea).Title);
        Assert.Empty(_dialogs.Asked); // 店の中の番号でも、同じ品番なら聞かない
        Assert.Empty(Work(@"動画\MIHO-101 別の動画.mp4").Tags);

        _library.ScanRoot(_library.GetRoots().Single());
        Check(Sea);
        var plan = _library.PlanRename(Work(Sea), _library.GetRoots(), "別の名前 KAKU-012");
        Assert.Null(_library.Rename(Work(Sea), plan));
        Check(@"動画\別の名前 KAKU-012.mp4");

        // アプリを開き直したあとで増えた同じ品番の動画にも重ねる。分かれた動画は、番号を残す
        var again = Open(@"動画\KAKU-012_cd2.mp4");
        await CollectWindow.WaitAsync(() => Work(@"動画\KAKU-012_cd2.mp4").Title == "KAKU-012 架空の海の記録 (2)", "あとから増えた動画");
        again.StartDlsiteLookup(TimeSpan.FromHours(1));
        await CollectWindow.WaitAsync(() => Work(@"動画\KAKU-012_cd2.mp4").Tags.Contains("メーカー:架空メーカー"), "あとから増えた動画のタグ");
    });

    [Fact]
    public void WhatWasFixedByHandOrReadFromTheName_IsKept() => UiThread.Run(async () =>
    {
        const string dated = @"動画\20250102-KAKU-012 手元の名前.mp4", signed = @"動画\手元の作者; KAKU-012 手元の名前.mp4";
        var shell = Open(dated, signed);
        _store.SetTitleManually(Work(dated).Id, "手で付けた題名");
        shell.Reload();

        await shell.ApplyVideoPageAsync("KAKU-012", Found);

        Assert.Equal(("手で付けた題名", "2025-01-02"), (Work(dated).Title, Work(dated).FirstFact("date")));
        Assert.Equal(["手元の作者"], Facts(Work(signed), "author"));
        Assert.Equal("2026-10-09", Work(signed).FirstFact("date"));
        Assert.Contains("出演:見本 花子", Work(dated).Tags);

        // 手で外したタグは、入れ直しても付けない
        _library.SetWorkTags(Work(dated), ["ジャンル:旅"]);
        shell.Reload();
        await shell.ApplyVideoPageAsync("KAKU-012", Found);
        Assert.Equal(["ジャンル:旅"], Work(dated).Tags);
    });

    [Fact]
    public void AnotherProduct_IsAskedAboutFirst() => UiThread.Run(async () =>
    {
        var shell = Open(Sea);
        Assert.False(await shell.ApplyVideoPageAsync("KAKU-012", Found with { Codes = ["MIHO-101"] }));
        Assert.Equal(["品番が違います"], _dialogs.Asked);
        Assert.Empty(Work(Sea).Tags);
        Assert.False(File.Exists(Path.Combine(_data, "video-info.json")));

        _dialogs.Says = true;
        Assert.True(await shell.ApplyVideoPageAsync("KAKU-012", Found with { Codes = ["MIHO-101"] }));
        Assert.Contains("メーカー:架空メーカー", Work(Sea).Tags);
    });

    /// <summary>品番を送るのは、R18 の表示がオンで、鍵の付いていない動画の「情報を調べる…」を押したときだけ。</summary>
    [Fact]
    public void TheCode_IsSentOnlyWhenPressed_AndNeverForLockedOrHiddenWorks() => UiThread.Run(async () =>
    {
        const string locked = @"動画\MIHO-101 鍵付きの動画.mp4", plain = @"動画\架空の散歩.mp4";
        var shell = Open(Sea, locked, plain);
        var requests = new List<VideoInfoRequest>();
        shell.VideoPageRequested += requests.Add;
        var id = _library.CreateCollection("架空の鍵付き");
        _library.AddToCollection(id, [Work(locked).Id]);
        _library.LockCollection(id, "1234");
        WorkRow Row(string path) => new(Work(path), "棚", RootState.Online);

        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == plain);
        Assert.False(shell.CanLookUpSiteInfo); // 品番のない動画には出さない
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == Sea);
        Assert.True(shell.CanLookUpSiteInfo && shell.CanPressSiteInfo);
        Assert.Empty(requests); // 選んだだけでは送らない

        shell.ShowR18 = false;
        Assert.False(shell.CanPressSiteInfo);
        await shell.LookUpDlsiteWorkAsync(Row(Sea));
        shell.ShowR18 = true;
        await shell.LookUpDlsiteWorkAsync(Row(locked));
        Assert.Empty(requests);
        Assert.StartsWith("鍵付き", shell.StatusText);

        await shell.LookUpDlsiteWorkAsync(Row(Sea));
        Assert.Equal(("KAKU-012", VideoPages.SearchUrl("KAKU-012")), (requests.Single().Code, requests.Single().Url));
        Assert.Empty(Work(Sea).Tags);
    });

    private const string TablePage = """
        <!doctype html><title>x</title><meta property="og:title" content="架空の海の記録 - FANZA動画">
        <h1>架空の海の記録</h1>
        <table><tr><td>出演者：</td><td><span><a href="/a">見本 花子</a> <a href="/b">架空 さくら</a></span></td></tr>
        <tr><td>メーカー：</td><td><a href="/c">架空メーカー</a></td></tr><tr><td>シリーズ：</td><td>----</td></tr>
        <tr><td>品番：</td><td>118kaku00012</td></tr></table>
        <dl><dt>ジャンル</dt><dd><a>旅</a></dd><dd><a>海</a></dd><dt>発売日</dt><dd>2026/10/09</dd></dl>
        <p style="display:none"><span>シリーズ</span><a>見えないシリーズ</a></p>
        """;

    private const string LinePage = """
        <!doctype html><title>架空の山の記録</title><div><div><span>女優</span><a>見本 花子</a><a>架空 さくら</a></div>
        <p>メーカー: 架空メーカー</p><li><b>シリーズ：</b><span>架空の記録</span></li><div><div>配信開始日</div><div>2026年10月9日</div></div></div>
        """;

    private const string ListPage = """
        <!doctype html><title>検索の結果</title><h1>検索の結果</h1><div><h3>メーカー</h3><ul><li><a>架空メーカー</a></li><li><a>別の架空メーカー</a></li></ul><h3>ジャンル</h3><ul><li><a>旅</a></li></ul></div>
        """;

    /// <summary>本物のブラウザ（見えない窓）で、架空のページを開いて読む。押すまでは、何も入れない。</summary>
    [Fact]
    public void TheBarOnTheSitePage_ReadsTheOpenPage_AndWaitsForThePress() => UiThread.Run(async () =>
    {
        var html = ListPage;
        var collect = CollectWindow.Open(_temp, shown: true, store => store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable)), _ => html);
        try
        {
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("DLsite");
            var applied = new List<VideoPage>();
            collect.View.OpenVideoInfo(collect.Shell, new("KAKU-012", "KAKU-012 手元の名前", VideoPages.SearchUrl("KAKU-012"), page => { applied.Add(page); return Task.FromResult(applied.Count > 1); }));
            var site = collect.Created.Values.OfType<SitePage>().Single(p => p.Source == Sources.Dlsite);
            Assert.False(site.InfoBar!.Apply.IsEnabled);
            await CollectWindow.WaitAsync(() => site.Address.StartsWith("https://www.dmm.co.jp/", StringComparison.Ordinal) && !site.IsLoading, "検索のページ");
            await Task.Delay(2500);
            Assert.False(site.InfoBar!.Apply.IsEnabled); // 検索の結果のページからは入れない

            html = TablePage;
            site.Navigate("https://www.dmm.co.jp/sample/1/");
            await CollectWindow.WaitAsync(() => site.InfoBar!.Apply.IsEnabled, "作品のページの情報");
            Assert.Empty(applied);
            site.InfoBar!.Apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            var page = Assert.Single(applied);
            Assert.Equal(("架空の海の記録", "架空メーカー", null, "2026-10-09"), (page.Title, page.Maker, page.Series, page.Date));
            Assert.Equal(["見本 花子", "架空 さくら"], page.Performers);
            Assert.Equal(["旅", "海"], page.Genres);
            Assert.True(page.IsFor("KAKU-012"));
            Assert.NotNull(site.InfoBar); // 入れるのをやめたら、段は残る

            html = LinePage;
            site.Navigate("https://www.example.invalid/2/");
            await CollectWindow.WaitAsync(() => site.Address.EndsWith("/2/", StringComparison.Ordinal) && !site.IsLoading, "ほかの店のページ");
            await Task.Delay(2500);
            site.InfoBar!.Apply.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            page = applied[1];
            Assert.Equal(("架空メーカー", "架空の記録", "2026-10-09"), (page.Maker, page.Series, page.Date));
            Assert.Equal(["見本 花子", "架空 さくら"], page.Performers);
            Assert.Null(page.IsFor("KAKU-012"));
            await CollectWindow.WaitAsync(() => site.InfoBar is null, "入れたあとに段が消えること");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    private sealed class Answers : IDialogService
    {
        public bool Says { get; set; }

        public List<string> Asked { get; } = [];

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked.Add(heading);
            return Says;
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }
}
