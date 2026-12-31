using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>ダウンロードの画面（2026-12-16 作り直し）の、届いたものの並べ方・分け方・残り時間・開き方。</summary>
public sealed class ArrivalTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>12 月 17 日の午前 1 時半（日の区切りは朝 6 時なので、まだ 12 月 16 日の夜）。</summary>
    private static readonly DateTimeOffset Night = Local(2026, 12, 17, 1, 30);

    private static DateTimeOffset Local(int year, int month, int day, int hour, int minute = 0) => new(new DateTime(year, month, day, hour, minute, 0, DateTimeKind.Local));

    internal static ArrivalItem Past(long id, string source, string title, DateTimeOffset at, string? path = null, int? seconds = null, int? pages = null) =>
        new(new Arrival(new DownloadLogEntry(id, source, "n" + id, title, "https://example.invalid/" + id, path ?? $@"D:\架空\{title}.mp4", at), seconds, pages));

    private static DownloadJob Job(string source, string id, DownloadState state, DateTimeOffset added, TimeSpan? took = null, double progress = 0)
    {
        var job = new DownloadJob(source, id, "https://example.invalid/" + id, "架空 " + id) { AddedAt = added, State = state };
        if (state is DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled or DownloadState.Unavailable)
            job.CompletedAt = added + (took ?? TimeSpan.Zero);
        if (took is not null)
            job.StartedAt = added;
        if (progress > 0)
            job.SetBytes((long)(progress * 100), 10_000);
        return job;
    }

    // ───────────── 段 ─────────────

    /// <summary>どの段も幅いっぱいで、高さは目安に近い。並びの順は変えない。</summary>
    [Theory]
    [InlineData(480)]
    [InlineData(1216)]
    [InlineData(1906)]
    public void Rows_KeepTheOrder_FillTheWidth_AndStayNearTheTarget(double width)
    {
        var random = new Random(7);
        double[] kinds = [1.78, 0.7, 1.0, 1.9, 0.8];
        double[] shapes = [.. Enumerable.Range(0, 90).Select(_ => kinds[random.Next(kinds.Length)])];
        var rows = ArrivalRows.Break(shapes, width, 190);
        Assert.Equal(Enumerable.Range(0, 90), rows.SelectMany(r => Enumerable.Range(r.First, r.Count)));
        foreach (var row in rows)
        {
            var places = ArrivalRows.Place(shapes, row, width);
            Assert.Equal(0, places[0].Left);
            for (var i = 1; i < places.Length; i++)
                Assert.InRange(places[i].Left - places[i - 1].Left - places[i - 1].Width, 11, 13);
            if (row == rows[^1])
                continue;
            Assert.Equal(width, places[^1].Left + places[^1].Width, 1.01);
            Assert.InRange(row.Height, 190 * 0.6, 190 * 1.6);
        }
    }

    [Fact]
    public void Rows_TheLastRow_IsNotBlownUp()
    {
        Assert.Equal(new ArrivalRow(0, 1, 190), Assert.Single(ArrivalRows.Break([0.7], 1216, 190)));
        Assert.Empty(ArrivalRows.Break([], 1216, 190));
        Assert.Empty(ArrivalRows.Break([1], 0, 190));
        // 極端に細長い絵と、形の分からない絵
        Assert.Equal((2.6, 0.5, 1.0, 1.0), (ArrivalRows.Shape(12), ArrivalRows.Shape(0.01), ArrivalRows.Shape(double.NaN), ArrivalRows.Shape(0)));
    }

    // ───────────── 日ごと・絞り込み ─────────────

    [Fact]
    public void Days_StartAtSixInTheMorning_NewestFirst()
    {
        var days = ArrivalDay.Split(
        [
            Past(1, Sources.Hitomi, "去年の本", Local(2025, 12, 31, 20)),
            Past(2, Sources.Pawchive, "月曜の投稿", Local(2026, 12, 14, 22)),
            Past(3, Sources.Rule34Video, "明け方の動画", Local(2026, 12, 16, 5, 30)), // まだ 15 日の夜
            Past(5, Sources.Hitomi, "夜中の本", Local(2026, 12, 17, 0, 50)),
            Past(4, Sources.Rule34Video, "夜の動画", Local(2026, 12, 16, 23)),
            new ArrivalItem(Job(Sources.Hitomi, "900", DownloadState.Waiting, Local(2026, 12, 10, 12))), // 前から待っているものも、届くのは今日
        ], Night, [Sources.Rule34Video, Sources.Hitomi, Sources.Pawchive]);

        Assert.Equal(["今夜", "昨日", "12月14日", "2025年12月31日"], days.Select(d => d.Title));
        Assert.Equal(["12月16日 水曜日", "12月15日 火曜日", "月曜日", "水曜日"], days.Select(d => d.Subtitle));
        Assert.Equal(["今夜", "15", "14", "31"], days.Select(d => d.Short));
        Assert.Equal(["架空 900", "夜の動画", "夜中の本"], days[0].Items.Select(i => i.Title)); // 1 日の中では、古いものから
        Assert.Equal([(Sources.Rule34Video, 1), (Sources.Hitomi, 2)], days[0].Sites); // サイトの並びの順
        Assert.Equal("今日", ArrivalDay.Split([Past(1, Sources.Hitomi, "昼の本", Local(2026, 12, 16, 12))], Local(2026, 12, 16, 13), [])[0].Title);
    }

    [Fact]
    public void Filter_FindsEveryWord_InTitlesSitesAndNumbers()
    {
        ArrivalItem[] items =
        [
            Past(1, Sources.Hitomi, "ﾐﾎﾝの星", Night), Past(2, Sources.Rule34Video, "見本のステージ", Night), Past(3, Sources.Hitomi, "見本帖 2", Night),
        ];
        string[] Titles(string text, string? source = null) => [.. ArrivalDay.Filter(items, text, source).Select(i => i.Title)];
        Assert.Equal(3, Titles("").Length);
        Assert.Equal(["見本のステージ", "見本帖 2"], Titles("見本"));
        Assert.Equal(["見本帖 2"], Titles("  見本　HITOMI ")); // 全角の空白・大文字でも
        Assert.Equal(["ﾐﾎﾝの星"], Titles("ミホン")); // 半角のカナでも
        Assert.Equal(["見本のステージ"], Titles("n2"));
        Assert.Equal(["ﾐﾎﾝの星", "見本帖 2"], Titles("", Sources.Hitomi));
        Assert.Empty(Titles("見本", Sources.Pawchive));
    }

    // ───────────── 残り時間 ─────────────

    [Fact]
    public void Remaining_UsesTheUsualTimeOfEachSite()
    {
        var start = Night.AddMinutes(-20);
        List<DownloadJob> jobs =
        [
            Job(Sources.Hitomi, "1", DownloadState.Completed, start, TimeSpan.FromSeconds(60)),
            Job(Sources.Hitomi, "2", DownloadState.Waiting, start),
        ];
        Assert.Null(RemainingTime.Estimate(jobs, _ => 1)); // 1 件だけでは分からない
        jobs.Add(Job(Sources.Hitomi, "3", DownloadState.Completed, start, TimeSpan.FromSeconds(120)));
        Assert.Equal(120, RemainingTime.Estimate(jobs, _ => 1)!.Value.TotalSeconds);

        // 3 件ずつ進むサイト: 6 件 × 120 秒 ÷ 3
        jobs.AddRange(Enumerable.Range(10, 5).Select(i => Job(Sources.Hitomi, i.ToString(), DownloadState.Waiting, start)));
        Assert.Equal(240, RemainingTime.Estimate(jobs, _ => 3)!.Value.TotalSeconds);

        // 止めているサイトは待たない。まだ様子の分からないサイトが残っていたら、分からない
        var other = Job(Sources.Pawchive, "20", DownloadState.Waiting, start);
        jobs.Add(other);
        Assert.Null(RemainingTime.Estimate(jobs, _ => 3));
        other.SitePaused = true;
        Assert.NotNull(RemainingTime.Estimate(jobs, _ => 3));
        Assert.Null(RemainingTime.Estimate(jobs.Where(j => !j.IsActive), _ => 3)); // 残りがない
    }

    [Theory]
    [InlineData(20, "残り 1分たらず")]
    [InlineData(200, "残り 3分くらい")]
    [InlineData(3600, "残り 1時間くらい")]
    [InlineData(5400, "残り 1時間30分くらい")]
    [InlineData(200_000, "残り 1日より長くかかります")]
    public void Remaining_IsToldRoughly(int seconds, string expected) => Assert.Equal(expected, RemainingTime.Text(TimeSpan.FromSeconds(seconds)));

    // ───────────── 履歴と、この起動のダウンロード ─────────────

    [Fact]
    public void Book_ShowsEachThingOnce_AndKeepsTheSameItem()
    {
        var today = DownloadDay.Of(Night);
        var book = new ArrivalBook();
        book.SetLog([new Arrival(new DownloadLogEntry(1, Sources.Hitomi, "11", "前に届いた本", null, @"D:\架空\a.zip", Night.AddDays(-1)), null, 20)], _ => true);

        var fromLog = Job(Sources.Hitomi, "11", DownloadState.Completed, Night.AddDays(-1), TimeSpan.Zero);
        (fromLog.LogId, fromLog.Path) = (1, @"D:\架空\a.zip"); // 履歴にあるもの
        var skipped = Job(Sources.Pawchive, "12", DownloadState.Completed, Night, TimeSpan.Zero); // 保存するファイルがなかった
        var waiting = Job(Sources.Rule34Video, "13", DownloadState.Waiting, Night);
        var lostToday = Job(Sources.YouTube, "14", DownloadState.Unavailable, Night);
        var lostBefore = Job(Sources.YouTube, "15", DownloadState.Unavailable, Night.AddDays(-9));
        var failedBefore = Job(Sources.Hitomi, "16", DownloadState.Failed, Night.AddDays(-9));
        var dropped = Job(Sources.Hitomi, "17", DownloadState.Downloading, Night);
        dropped.Withdrawn = true;
        DownloadJob[] jobs = [dropped, failedBefore, lostBefore, lostToday, waiting, skipped, fromLog];

        var items = book.Items(jobs, today);
        Assert.Equal(["前に届いた本", "架空 13", "架空 14", "架空 16"], items.Select(i => i.Title).Order(StringComparer.Ordinal));
        Assert.Equal("20p", items.Single(i => i.LogId == 1).LengthText);
        var before = items.Single(i => i.Job == waiting);
        Assert.Same(before, book.Items(jobs, today).Single(i => i.Job == waiting)); // 並べ直しても、絵を読み直さない

        // 「もう一度」で作り直しても、絵はそのまま（一瞬消えない）。1 日の中の場所も動かない
        var failed = items.Single(i => i.Job == failedBefore);
        var picture = Picture(40, 20);
        failed.SetShape(2);
        failed.SetPicture(picture, null);
        var again = new DownloadJob(Sources.Hitomi, "16", "https://example.invalid/16", "架空 16") { AddedAt = failedBefore.AddedAt };
        var renewed = book.Items([again, .. jobs.Where(j => j != failedBefore)], today).Single(i => i.Job == again);
        Assert.Equal((picture, true, 2.0, failed.At), (renewed.Picture, renewed.HasShape, renewed.Ratio, renewed.At));

        book.Remove(1);
        Assert.DoesNotContain(book.Items(jobs.Where(j => j != fromLog), today), i => i.LogId == 1);
    }

    [Theory]
    [InlineData(221, null, "3:41")]
    [InlineData(3725, null, "1:02:05")]
    [InlineData(null, 28, "28p")]
    [InlineData(null, 1200, "1,200p")]
    [InlineData(null, 1, "")] // 1 ページだけなら、札は要らない
    [InlineData(null, null, "")]
    public void Length_IsShort(int? seconds, int? pages, string expected) => Assert.Equal(expected, Past(1, Sources.Hitomi, "見本", Night, seconds: seconds, pages: pages).LengthText);

    // ───────────── 絵の読み込み ─────────────

    internal static BitmapSource Picture(int width, int height)
    {
        var picture = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
        picture.Freeze();
        return picture;
    }

    internal static void Save(string path, int width, int height)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(Picture(width, height)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static async Task Idle(ArrivalPictures pictures)
    {
        for (var i = 0; i < 400 && !pictures.IsIdle; i++)
            await Task.Delay(10);
        Assert.True(pictures.IsIdle);
    }

    [Fact]
    public void Pictures_ComeFromTheSite_OrFromTheSavedFile() => UiThread.Run(async () =>
    {
        var thumbs = new ThumbnailCache(_temp.Combine("thumbs"));
        Save(thumbs.PathFor(Sources.Hitomi, "n1"), 300, 600);
        Save(thumbs.PathFor(Sources.Rule34Video, "20"), 64, 36);
        Assert.Equal(["hitomi-n1.img", "rule34video-20.img"], thumbs.Names().Order(StringComparer.Ordinal));
        var measured = new List<ArrivalItem>();
        var shaped = new List<ArrivalItem>();
        var asked = new List<string>();
        var pictures = new ArrivalPictures(thumbs.PathFor, Dispatcher.CurrentDispatcher)
        {
            OfFile = path => { lock (asked) asked.Add(path); return Picture(90, 30); },
            Measured = measured.Add,
            Shaped = shaped.Add,
        };

        // サイトの絵の控え: 見出しだけで形が分かり、絵は出す大きさで読む
        var book = Past(1, Sources.Hitomi, "控えのある本", Night, path: _temp.Combine("ない.zip"), pages: 12);
        Assert.Equal([(book, 0.5)], pictures.ShapesOf([book]));
        pictures.Want(book);
        // 待っているものには、色のない絵も
        var waiting = new ArrivalItem(Job(Sources.Rule34Video, "20", DownloadState.Waiting, Night));
        pictures.Want(waiting);
        // 控えがなければ、保存したファイルから
        var file = _temp.WriteFile("保存先/絵.jpg");
        var saved = Past(2, Sources.Pixiv, "控えのない絵", Night, path: file);
        pictures.Want(saved);
        var gone = Past(3, Sources.Pixiv, "消した絵", Night, path: _temp.Combine("保存先", "消した.jpg"));
        pictures.Want(gone);
        await Idle(pictures);

        Assert.Equal(260, Assert.IsAssignableFrom<BitmapSource>(book.Picture).PixelHeight);
        Assert.Null(book.Gray);
        Assert.Equal(PixelFormats.Gray8, Assert.IsAssignableFrom<BitmapSource>(waiting.Gray).Format);
        Assert.Equal((90, false), (((BitmapSource)saved.Picture!).PixelWidth, saved.HasNoPicture));
        Assert.Equal((null, true), (gone.Picture, gone.HasNoPicture)); // 題名の札にする
        Assert.Equal([file], asked);
        Assert.Equal(3, shaped.Count); // 形が初めて分かったもの（消した絵のほか）
        Assert.Empty(measured); // ページ数は分かっているし、画像に長さはない

        // 大きくしたら、見えているものは読み直す
        pictures.Height = 400;
        await Idle(pictures);
        Assert.Equal(400, ((BitmapSource)book.Picture!).PixelHeight);
    });

    [Fact]
    public void Pictures_FarAway_AreLetGo() => UiThread.Run(async () =>
    {
        var thumbs = new ThumbnailCache(_temp.Combine("thumbs"));
        Save(thumbs.PathFor(Sources.Hitomi, "n1"), 30, 60);
        var pictures = new ArrivalPictures(thumbs.PathFor, Dispatcher.CurrentDispatcher);
        var items = Enumerable.Range(0, 200).Select(i => Past(1, Sources.Hitomi, "本 " + i, Night, pages: 3)).ToList();
        items.ForEach(pictures.Want);
        await Idle(pictures);
        Assert.All(items, i => Assert.NotNull(i.Picture)); // 見えている間は、いくつでも持つ
        foreach (var item in items.Skip(10))
            pictures.Leave(item);
        Assert.Equal(150, items.Count(i => i.Picture is not null));
        Assert.All(items.Take(10), i => Assert.NotNull(i.Picture));
        Assert.Null(items[10].Picture); // 先に見たものから手放す
        pictures.Want(items[10]);
        await Idle(pictures);
        Assert.NotNull(items[10].Picture); // また見えたら読む
    });

    // ───────────── 開く ─────────────

    private (LibraryService Library, ShellViewModel Shell, string Root) DemoShell()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var root = DemoLibrary.Create(_temp.Combine("E"));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return (library, shell, root);
    }

    /// <summary>いくつものパスを 1 回で探した答えは、1 つずつ探したものと同じ（中にあるだけのフォルダーの作品は入れない）。</summary>
    [Fact]
    public void FindWorksByPath_FindsTheSameWorks_InOneSweep()
    {
        var (library, _, root) = DemoShell();
        var works = library.ListWorks();
        var roots = library.GetRoots();
        var files = works.Where(w => w.Unit == WorkUnit.File).Take(5).ToList();
        var folder = works.First(w => w.Unit == WorkUnit.Folder);
        var inside = Directory.EnumerateFiles(Path.Combine(root, folder.SourcePath), "*", SearchOption.AllDirectories).First();
        List<string> paths = [.. files.Select(w => Path.Combine(root, w.SourcePath)), Path.Combine(root, folder.SourcePath), inside, _temp.Combine("外", "a.mp4")];

        var found = LibraryService.FindWorksByPath(paths, works, roots);
        Assert.Equal(6, found.Count);
        Assert.All(files, w => Assert.Equal(w.Id, found[Path.Combine(root, w.SourcePath)].Id));
        Assert.Equal(folder.Id, found[Path.Combine(root, folder.SourcePath)].Id);
        Assert.DoesNotContain(inside, found.Keys);
        Assert.Equal(files[0].Id, LibraryService.FindWorksByPath([paths[0].ToUpperInvariant()], works, roots).Values.Single().Id); // 大文字・小文字は区別しない
    }

    /// <summary>押したものを開くと、左の一覧はその日に届いたものの並びのまま。ライブラリの外のもの・何枚かある投稿も混ざってよい。</summary>
    [Fact]
    public async Task Open_ListsWhatArrivedThatDay_InTheSameOrder()
    {
        var (library, shell, root) = DemoShell();
        var works = library.ListWorks();
        var book = works.First(w => w.Unit == WorkUnit.File && w.Kind == MediaKind.Manga && ShellViewModel.CanOpenInApp(w));
        var image = works.First(w => w.Unit == WorkUnit.File && FileClassifier.Classify(w.SourcePath) == FileCategory.Image);
        var ext = Path.GetExtension(image.SourcePath);
        var folder = _temp.Combine("外", "作者");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "20261216-架空の投稿_1", "20261216-架空の投稿_2", "20261216-別の投稿" })
            File.Copy(Path.Combine(root, image.SourcePath), Path.Combine(folder, name + ext));
        string[] paths = [Path.Combine(folder, "20261216-別の投稿" + ext), Path.Combine(root, book.SourcePath), _temp.Combine("外", "もうない.zip"), Path.Combine(folder, "20261216-架空の投稿_1" + ext)];

        await shell.OpenArrivalsAsync(paths[1], paths, "今夜届いたもの");
        Assert.NotNull(shell.Viewer);
        Assert.Equal(book.Id, shell.ViewerCurrent?.Work.Id);
        Assert.StartsWith("今夜届いたもの（4）", shell.ViewerItemsText, StringComparison.Ordinal);
        Assert.Equal(["20261216-別の投稿" + ext, Path.GetFileName(book.SourcePath), "20261216-架空の投稿_1" + ext, "20261216-架空の投稿_2" + ext],
            shell.ViewerItems.Select(r => Path.GetFileName(r.Work.SourcePath)));

        // ライブラリの外の画像から開いても、同じ並び
        shell.CloseViewerCommand.Execute(null);
        await shell.OpenArrivalsAsync(paths[0], paths, "今夜届いたもの");
        Assert.Equal("20261216-別の投稿" + ext, Path.GetFileName(shell.ViewerCurrent?.Work.SourcePath));
        Assert.Equal(4, shell.ViewerItems.Count);
    }

    /// <summary>保存した場所にもうなければ、同じ名前の作品がライブラリに 1 つだけあるときはそれを開き、なければ理由を出す。</summary>
    [Fact]
    public async Task Open_WhenMoved_FindsItInTheLibrary_OrSaysWhy()
    {
        var (library, shell, _) = DemoShell();
        var book = library.ListWorks().Where(w => w.Unit == WorkUnit.File && w.Kind == MediaKind.Manga && ShellViewModel.CanOpenInApp(w))
            .GroupBy(w => Path.GetFileName(w.SourcePath)).First(g => g.Count() == 1).Single();
        var moved = _temp.Combine("届いた所", Path.GetFileName(book.SourcePath));
        await shell.OpenArrivalsAsync(moved, [moved], "昨日届いたもの");
        Assert.Equal(book.Id, shell.ViewerCurrent?.Work.Id);
        shell.CloseViewerCommand.Execute(null);

        var gone = _temp.Combine("届いた所", "どこにもない架空の本.zip");
        await shell.OpenArrivalsAsync(gone, [gone], "昨日届いたもの");
        Assert.Null(shell.Viewer);
        Assert.Contains("保存した場所にありません", shell.StatusText, StringComparison.Ordinal);
        Assert.False(Directory.Exists(@"Q:\")); // この PC にないドライブ
        await shell.OpenArrivalsAsync(@"Q:\架空\本.zip", [@"Q:\架空\本.zip"], "昨日届いたもの");
        Assert.Contains("ドライブ Q: がつながっていない", shell.StatusText, StringComparison.Ordinal);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}

/// <summary>ダウンロードの画面の部品（絵の壁・日付の列・画面の全体）。窓には出さない。</summary>
[Collection(ViewCollection.Name)]
public sealed class ArrivalPageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 12, 16, 21, 40, 0, DateTimeKind.Local));

    public ArrivalPageTests() => DownloadDay.Now = () => Now;

    public void Dispose()
    {
        DownloadDay.Now = () => DateTimeOffset.Now;
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); // collect.db を離す（Store は接続を使い回す）
        _temp.Dispose();
    }

    private static List<ArrivalDay> Days(params int[] counts) => ArrivalDay.Split(
        counts.SelectMany((count, day) => Enumerable.Range(0, count).Select(i => ArrivalTests.Past(day * 1000 + i + 1, i % 2 == 0 ? Sources.Rule34Video : Sources.Hitomi, $"見本 {day}-{i}", Now.AddDays(-day).AddHours(-2).AddSeconds(i)))),
        Now, [Sources.Rule34Video, Sources.Hitomi]);

    private static (ArrivalWall Wall, ScrollViewer Scroller) Show(List<ArrivalDay> days, double width = 1200, double height = 700)
    {
        var wall = new ArrivalWall();
        var scroller = new ScrollViewer { CanContentScroll = true, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = wall };
        wall.Show(days, fold: true, toTop: true);
        UiThread.Layout(scroller, width, height);
        return (wall, scroller);
    }

    /// <summary>何千件あっても、見えている分と前後の少しだけを作る。日付で移ると、その日の見出しが上の端に来る。</summary>
    [Fact]
    public void Wall_MakesOnlyWhatIsNear_AndJumpsToADay() => UiThread.Run(() =>
    {
        var (made, dropped) = (new HashSet<ArrivalItem>(), 0);
        var days = Days([.. Enumerable.Repeat(50, 60)]);
        var wall = new ArrivalWall();
        wall.Realized += item => Assert.True(made.Add(item));
        wall.Released += item => { Assert.True(made.Remove(item)); dropped++; };
        var scroller = new ScrollViewer { CanContentScroll = true, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden, Content = wall };
        wall.Show(days, fold: true, toTop: true);
        UiThread.Layout(scroller, 1200, 700);
        Assert.InRange(wall.Tiles.Count, 15, 60);
        Assert.Equal(wall.Tiles.Count, made.Count);
        Assert.True(wall.ExtentHeight > 60 * 1000);
        Assert.Equal(days[0].Date, wall.VisibleDay);

        var changed = 0;
        wall.DayChanged += () => changed++;
        wall.ScrollToDay(days[40].Date);
        UiThread.Layout(scroller, 1200, 700);
        Assert.Equal((days[40].Date, 1), (wall.VisibleDay, changed));
        Assert.True(dropped > 0);
        Assert.InRange(wall.Tiles.Count, 15, 90);
        Assert.Contains(wall.Tiles, t => ReferenceEquals(t.Item, days[40].Items[0]) && Math.Abs(t.TranslatePoint(new Point(), scroller).Y - 43) < 1); // 見出し 32 と間 11 の下
        return Task.CompletedTask;
    });

    /// <summary>件数の多い前の日は数段だけ。今日のものと、探しているときは全部。「あと N件を見る」で開く。</summary>
    [Fact]
    public void Wall_FoldsBusyDays_ExceptToday() => UiThread.Run(() =>
    {
        var days = Days(100, 100, 5);
        var (wall, scroller) = Show(days);
        Assert.Equal((100, 100, 5), (wall.Shown(days[0], fold: true).Count, wall.Shown(days[1], fold: true).Count, wall.Shown(days[2], fold: true).Count));
        wall.ScrollToDay(days[1].Date);
        UiThread.Layout(scroller, 1200, 1400);
        var more = Assert.Single(Children<Button>(wall));
        var shown = wall.Tiles.Count(t => days[1].Items.Contains(t.Item!));
        Assert.Equal($"あと {100 - shown:N0}件を見る", more.Content);
        Assert.InRange(shown, 16, 40); // 4 段

        ArrivalDay? asked = null;
        wall.MoreRequested += day => asked = day;
        more.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Same(days[1], asked);
        var before = wall.ExtentHeight;
        wall.Unfold(days[1].Date);
        UiThread.Layout(scroller, 1200, 1400);
        Assert.True(wall.ExtentHeight > before + 1000);
        Assert.Empty(Children<Button>(wall));

        // 絵の控えがあるものが十分あれば、そちらを先に
        var busy = Days(0, 0, 90)[0]; // 前の日は、もう開いてある
        foreach (var item in busy.Items.Skip(60))
            item.HasSitePicture = true;
        Assert.Equal(busy.Items.Skip(60), wall.Shown(busy, fold: true));
        Assert.Equal(90, wall.Shown(busy, fold: false).Count);
        return Task.CompletedTask;
    });

    /// <summary>並べ直しても、見ている絵は同じ場所に残る（絵の形が分かったとき・新しいものが届いたとき・窓の幅が変わったとき）。</summary>
    [Fact]
    public void Wall_KeepsWhatYouAreLookingAt() => UiThread.Run(() =>
    {
        var days = Days([.. Enumerable.Repeat(30, 12)]);
        var (wall, scroller) = Show(days);
        wall.ScrollToDay(days[6].Date);
        wall.SetVerticalOffset(wall.VerticalOffset + 300);
        UiThread.Layout(scroller, 1200, 700);
        var first = wall.Tiles.Where(t => Top(t) > -200).OrderBy(Top).ThenBy(t => t.TranslatePoint(new Point(), scroller).X).First();
        var (item, top) = (first.Item!, Top(first));

        foreach (var other in days.Take(6).SelectMany(d => d.Items))
            other.SetShape(0.5); // 上の日の段が、ずっと少なくなる
        wall.Relayout();
        UiThread.Layout(scroller, 1200, 700);
        Assert.Equal(top, Top(wall.TileOf(item)!), 1.01);

        var more = Days([45, .. Enumerable.Repeat(30, 11)]); // 今日のものが増えた（前の日のものは同じ）
        more = [more[0], .. days.Skip(1)];
        wall.Show(more, fold: true);
        UiThread.Layout(scroller, 1200, 700);
        Assert.Equal(top, Top(wall.TileOf(item)!), 1.01);

        double Top(ArrivalTile tile) => tile.TranslatePoint(new Point(), scroller).Y;
        return Task.CompletedTask;
    });

    /// <summary>矢印で選び、Enter で開き、Delete で取りやめる。選んだ絵が見えるところまで動く。</summary>
    [Fact]
    public void Wall_CanBeUsedWithKeys() => UiThread.Run(() =>
    {
        var waiting = new DownloadJob(Sources.Hitomi, "77", "https://example.invalid/77", "待っている本") { AddedAt = Now };
        var days = ArrivalDay.Split([.. Days(30, 30).SelectMany(d => d.Items), new ArrivalItem(waiting)], Now, []);
        var (wall, scroller) = Show(days);
        var pressed = new List<ArrivalItem>();
        var dropped = new List<ArrivalItem>();
        wall.ItemPressed += pressed.Add;
        wall.ItemDropped += dropped.Add;

        Assert.False(wall.HandleKey(Key.Enter)); // まだ何も選んでいない
        Assert.True(wall.HandleKey(Key.Right));
        Assert.Same(days[0].Items[0], wall.Current); // 見えている最初の絵から
        wall.HandleKey(Key.Right);
        Assert.Same(days[0].Items[1], wall.Current);
        Assert.True(wall.TileOf(wall.Current!)!.IsCurrent);
        wall.HandleKey(Key.Down);
        Assert.True(days[0].Items.ToList().IndexOf(wall.Current!) > 2);
        wall.HandleKey(Key.Up);
        Assert.Same(days[0].Items[1], wall.Current);
        wall.HandleKey(Key.Enter);
        Assert.Equal([days[0].Items[1]], pressed);
        wall.HandleKey(Key.Delete);
        Assert.Empty(dropped); // 届いたものは、Delete では消えない

        wall.HandleKey(Key.End);
        Assert.Same(days[^1].Items[^1], wall.Current);
        UiThread.Layout(scroller, 1200, 700);
        var last = wall.TileOf(wall.Current!)!;
        Assert.InRange(last.TranslatePoint(new Point(0, last.ActualHeight), scroller).Y, 0, 700);

        wall.HandleKey(Key.Home);
        while (!ReferenceEquals(wall.Current?.Job, waiting))
            wall.HandleKey(Key.Right);
        wall.HandleKey(Key.Delete);
        Assert.Same(waiting, Assert.Single(dropped).Job);
        Assert.False(wall.HandleKey(Key.A));
        return Task.CompletedTask;
    });

    /// <summary>絵は押すと開く。待っている・保存しているものは、右上の ✕ で取りやめられる。</summary>
    [Fact]
    public void Tile_TellsWhatHappensWhenPressed() => UiThread.Run(() =>
    {
        var job = new DownloadJob(Sources.Hitomi, "1", "https://example.invalid/1", "架空の本") { State = DownloadState.Downloading };
        job.SetBytes(64, 100);
        var tile = new ArrivalTile();
        tile.Show(new ArrivalItem(job));
        UiThread.Layout(tile, 150, 224);
        var (pressed, dropped) = (0, 0);
        tile.Pressed += _ => pressed++;
        tile.Dropped += _ => dropped++;

        tile.SetHover(true, new Point(130, 20)); // ✕ の上
        Assert.Equal("取りやめる", tile.ToolTip);
        tile.Press(new Point(130, 20));
        tile.SetHover(true, new Point(40, 100));
        Assert.StartsWith("架空の本\nhitomi.la", (string)tile.ToolTip, StringComparison.Ordinal);
        Assert.Null(tile.Cursor); // 届くまでは、押しても何も起きない
        tile.Press(new Point(40, 100));
        Assert.Equal((1, 1), (pressed, dropped));

        (job.Error, job.State) = ("架空の理由", DownloadState.Failed);
        tile.SetHover(true, new Point(130, 20));
        Assert.Equal(Cursors.Hand, tile.Cursor);
        Assert.Contains("架空の理由\n押すと、もう一度保存します", (string)tile.ToolTip, StringComparison.Ordinal);
        tile.Press(new Point(130, 20)); // もう ✕ はない
        Assert.Equal((2, 1), (pressed, dropped));
        tile.Show(null);
        Assert.Null(tile.ToolTip);
        return Task.CompletedTask;
    });

    /// <summary>絵のないものは、題名を真ん中に 1 回だけ出す。取れなかったものは、真ん中に印を出し、題名は下に出す（重ならない）。</summary>
    [Fact]
    public void Tile_WithoutAPicture_ShowsTheTitleOnce() => UiThread.Run(() =>
    {
        var job = new DownloadJob(Sources.YouTube, "1", "https://example.invalid/1", "架空の動画") { State = DownloadState.Completed };
        var item = new ArrivalItem(job);
        item.SetPicture(null, null);
        var tile = new ArrivalTile();
        tile.Show(item);
        UiThread.Layout(tile, 320, 180 + ArrivalTile.CaptionHeight);
        Assert.InRange(Assert.Single(Titles(tile)), 60, 120);

        job.State = DownloadState.Failed;
        Assert.InRange(Assert.Single(Titles(tile)), 180, 180 + ArrivalTile.CaptionHeight);

        // 細い札では、長い題名を折り返して何行でも出す（下にはもう出ないので、ここで読めるように）
        job.State = DownloadState.Completed;
        job.Title = string.Concat(Enumerable.Repeat("とても長い架空の題名", 6));
        UiThread.Layout(tile, 125, 176 + ArrivalTile.CaptionHeight);
        Assert.InRange(Texts(tile, default).Where(t => t.Baseline > 35).Select(t => Math.Round(t.Baseline)).Distinct().Count(), 4, 5);
        Assert.All(Texts(tile, default), t => Assert.InRange(t.Baseline, 0, 176 - 28));
        return Task.CompletedTask;

        // 漢字とかなで分けて描かれるので、同じ高さの文字をつないで読む
        List<double> Titles(ArrivalTile of) =>
            [.. Texts(of, default).GroupBy(t => Math.Round(t.Baseline)).Where(l => string.Concat(l.Select(t => t.Text)).Contains("架空の動画", StringComparison.Ordinal)).Select(l => l.Key)];
    });

    /// <summary>描いてある文字と、その高さ（上から）。</summary>
    private static IEnumerable<(string Text, double Baseline)> Texts(Visual visual, Vector from)
    {
        var at = from + VisualTreeHelper.GetOffset(visual);
        foreach (var found in Of(VisualTreeHelper.GetDrawing(visual)))
            yield return (found.Text, found.Baseline + at.Y);
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        {
            foreach (var found in Texts((Visual)VisualTreeHelper.GetChild(visual, i), at))
                yield return found;
        }

        static IEnumerable<(string Text, double Baseline)> Of(Drawing? drawing) => drawing switch
        {
            DrawingGroup group => group.Children.SelectMany(Of),
            GlyphRunDrawing { GlyphRun: { Characters: { } characters } run } => [(string.Concat(characters), run.BaselineOrigin.Y)],
            _ => [],
        };
    }

    /// <summary>日付の列: 押した日へ移る。棒は件数が多いほど長く、多すぎても列からはみ出さない。</summary>
    [Fact]
    public void Rail_PicksADay() => UiThread.Run(() =>
    {
        var days = Days([.. Enumerable.Repeat(3, 40)]); // 12 月 16 日から 11 月 7 日まで
        var rail = new DayRail();
        rail.Show(RailMark.Of(days), scaled: false);
        rail.Current = RailMark.KeyOf(days[0].Date);
        UiThread.Layout(rail, 90, 600);
        ArrivalDay? picked = null;
        rail.Picked += mark => picked = (ArrivalDay)mark.Target;
        rail.Pick(new Point(50, 10));
        Assert.Same(days[0], picked);
        rail.Pick(new Point(50, 4 + 27 * 3 + 5));
        Assert.Same(days[3], picked);
        picked = null;
        rail.Pick(new Point(50, 4 + 27 * 16 + 10)); // 「11月」の見出し
        Assert.Null(picked);

        rail.Current = RailMark.KeyOf(days[35].Date); // 下の日を見ているときは、列も一緒に動いて、その日が見える
        rail.Pick(new Point(50, 300));
        Assert.InRange(days.IndexOf(picked!), 20, 39);
        Assert.True(DayRail.BarWidth(1) < DayRail.BarWidth(20) && DayRail.BarWidth(20) < DayRail.BarWidth(60));
        Assert.Equal(DayRail.BarWidth(1000), DayRail.BarWidth(5000));
        return Task.CompletedTask;
    });

    /// <summary>日付の列を隠している間に日が届いても、出したときに、いちばん新しい日が上に隠れない（ダウンロードを初めて開いたとき）。</summary>
    [Fact]
    public void Rail_FilledWhileHidden_StartsAtTheNewestDay() => UiThread.Run(() =>
    {
        var days = Days([.. Enumerable.Repeat(3, 40)]);
        var rail = new DayRail();
        UiThread.Layout(rail, 90, 600);
        rail.Visibility = Visibility.Collapsed; // まだ何も読んでいない
        rail.Show(RailMark.Of(days), scaled: false);
        rail.Current = RailMark.KeyOf(days[0].Date);
        rail.Visibility = Visibility.Visible;
        UiThread.Layout(rail, 90, 600);
        ArrivalDay? picked = null;
        rail.Picked += mark => picked = (ArrivalDay)mark.Target;
        rail.Pick(new Point(50, 10));
        Assert.Same(days[0], picked);
        return Task.CompletedTask;
    });

    private static IEnumerable<T> Children<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                yield return found;
            foreach (var inner in Children<T>(child))
                yield return inner;
        }
    }

    // ───────────── 画面の全体 ─────────────

    private sealed record PageParts(DownloadsPage Page, Grid Window, CollectWindow Collect)
    {
        public T Find<T>(string name) => (T)Page.FindName(name);

        public bool Shows(string name) => Find<UIElement>(name).Visibility == Visibility.Visible;

        public string Text(string name) => Find<TextBlock>(name).Text;

        public ArrivalWall Wall => Find<ArrivalWall>("Wall");

        /// <summary>今の条件の札（なければ空）。</summary>
        public List<string> Chips => [.. Find<WrapPanel>("Chips").Children.OfType<Button>().Select(b => ((StackPanel)b.Content).Children.OfType<TextBlock>().First().Text)];

        public List<string> Filters => [.. Page.FilterMenu().Items.OfType<MenuItem>().Select(m => (string)m.Header)];

        public void Press(string filter) => Page.FilterMenu().Items.OfType<MenuItem>().Single(m => Equals(m.Header, filter)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private async Task<PageParts> OpenPage(Action<Store>? prepare = null, double width = 1300)
    {
        var collect = CollectWindow.Open(_temp, shown: false, prepare: prepare);
        collect.View.Show(ShellViewModel.DownloadsLabel);
        var page = Assert.IsType<DownloadsPage>(collect.View.Downloads);
        ((ContentControl)page.Parent).Content = null;
        var window = new Grid { Children = { page } };
        page.Watch();
        await page.LoadAsync();
        UiThread.Layout(window, width, 800);
        return new PageParts(page, window, collect);
    }

    /// <summary>前に届いたものの記録を、決めた時刻で入れる（集めるの画面を開く前に呼ぶ）。</summary>
    private void AddPast(DateTimeOffset at, string source, string id, string title, string path) =>
        new Store(_temp.Combine("data", CollectImport.FileName), new Clock { At = at }).AddDownloadLog(source, id, title, "https://example.invalid/" + id, path);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset At { get; init; }

        public override DateTimeOffset GetUtcNow() => At.ToUniversalTime();
    }

    /// <summary>何も届いていなければ、案内を出す。検索で何も見つからないときは、絞り込みをやめるボタン。</summary>
    [Fact]
    public void Page_TellsWhenThereIsNothing() => UiThread.Run(async () =>
    {
        var parts = await OpenPage();
        try
        {
            Assert.True(parts.Shows("EmptyState"));
            Assert.False(parts.Shows("Strip"));
            Assert.Equal("届いたものは、まだありません", parts.Text("EmptyTitle"));
            Assert.False(parts.Shows("EmptyButton")); // サイトは左に出ている

            AddJob(parts, "1", "架空の本", DownloadState.Waiting);
            await parts.Page.RefreshAsync();
            Assert.False(parts.Shows("EmptyState"));
            parts.Page.Search.Text = "どこにもない言葉";
            await parts.Page.SearchAsync();
            Assert.Equal(("合うものはありません", "絞り込みをやめる"), (parts.Text("EmptyTitle"), (string)parts.Find<Button>("EmptyButton").Content));
            parts.Find<Button>("EmptyButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            await parts.Page.SearchAsync();
            Assert.Equal("", parts.Page.Search.Text);
            Assert.True(parts.Shows("WallArea"));
        }
        finally
        {
            await parts.Collect.CloseAsync();
        }
    });

    private static DownloadJob AddJob(PageParts parts, string id, string title, DownloadState state, string source = Sources.Hitomi)
    {
        var job = new DownloadJob(source, id, "https://example.invalid/" + id, title) { AddedAt = Now.AddMinutes(-5).AddSeconds(int.Parse(id)), State = state };
        if (!job.IsActive)
            (job.CompletedAt, job.Path) = (Now, state == DownloadState.Completed ? $@"D:\架空\{title}.zip" : null);
        if (state is DownloadState.Failed or DownloadState.Unavailable)
            job.Error = "架空の理由";
        parts.Collect.Downloads.Jobs.Insert(0, job);
        return job;
    }

    /// <summary>進み具合の帯: 進んでいる間だけ出し、見ている間に終わったら「全部届きました」。取れなかったものは数と［もう一度］。</summary>
    [Fact]
    public void Page_StripFollowsTheProgress() => UiThread.Run(async () =>
    {
        var parts = await OpenPage(_ => AddPast(Now.AddDays(-1), Sources.Hitomi, "5", "昨日の本", @"D:\架空\昨日の本.zip"));
        try
        {
            Assert.False(parts.Shows("Strip")); // 前に届いたものだけ: 帯は出さない
            AddJob(parts, "10", "届いた本", DownloadState.Completed);
            var saving = AddJob(parts, "11", "保存中の本", DownloadState.Downloading);
            var waiting = AddJob(parts, "12", "待っている本", DownloadState.Waiting);
            await parts.Page.RefreshAsync();
            Assert.Equal(("3件のうち 1件が届きました", "保存中 1件・待っているもの 1件"), (parts.Text("StripTitle"), parts.Text("StripDetail")));
            Assert.Equal((true, true, false, false), (parts.Shows("Strip"), parts.Shows("PauseButton"), parts.Shows("RetryButton"), parts.Shows("ProblemButton")));
            Assert.False(parts.Shows("PauseMenuButton")); // 1 つのサイトだけなら、サイトごとの一時停止は要らない
            UiThread.Layout(parts.Window, 1300, 800);
            Assert.Equal(["届いた本・今夜", "待っている本・今夜", "保存中の本・今夜", "昨日の本・昨日"],
                parts.Wall.Tiles.Select(t => $"{t.Item!.Title}・{parts.Wall.DayOf(t.Item).Day!.Title}").OrderBy(t => "届待保昨".IndexOf(t[0])));

            // 一時停止
            parts.Find<Button>("PauseButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(parts.Collect.Downloads.IsPaused(Sources.Hitomi));
            Assert.Equal(("再開", "一時停止しています"), (parts.Text("PauseText"), parts.Text("StripDetail")));
            parts.Find<Button>("PauseButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.False(parts.Collect.Downloads.IsPaused(Sources.Hitomi));
            Assert.Equal("一時停止", parts.Text("PauseText"));

            // 1 件は取れず、1 件は届いた
            (saving.Error, saving.CompletedAt, saving.State) = ("架空の理由", Now, DownloadState.Failed);
            (waiting.Path, waiting.CompletedAt, waiting.State) = (@"D:\架空\待っている本.zip", Now, DownloadState.Completed);
            await parts.Page.RefreshAsync();
            Assert.Equal(("3件のうち 2件が届きました", "1件だけ取れませんでした"), (parts.Text("StripTitle"), parts.Text("ProblemText")));
            Assert.Equal((true, true, false), (parts.Shows("RetryButton"), parts.Shows("ProblemButton"), parts.Shows("PauseButton")));

            // それも届いたら
            (saving.Path, saving.Error, saving.State) = (@"D:\架空\保存中の本.zip", null, DownloadState.Completed);
            await parts.Page.RefreshAsync();
            Assert.Equal("3件が全部届きました", parts.Text("StripTitle"));
            Assert.Equal((true, false, false), (parts.Shows("Strip"), parts.Shows("RetryButton"), parts.Shows("PauseButton")));
        }
        finally
        {
            await parts.Collect.CloseAsync();
        }
    });

    /// <summary>取れなかったものの一覧と、サイトの絞り込み。前の日に取れなかったものだけが残っているときは、そう書く。</summary>
    [Fact]
    public void Page_ListsWhatCouldNotBeSaved_AndFiltersBySite() => UiThread.Run(async () =>
    {
        var parts = await OpenPage(store =>
        {
            AddPast(Now.AddDays(-1), Sources.Hitomi, "5", "昨日の本", @"D:\架空\昨日の本.zip");
            AddPast(Now.AddDays(-1), Sources.Rule34Video, "6", "昨日の動画", @"D:\架空\昨日の動画.mp4");
            store.RecordUnavailable(Sources.YouTube, "def", "消えた動画", "https://example.invalid/def", null, "動画が削除されています");
        });
        try
        {
            var failed = AddJob(parts, "20", "取れなかった本", DownloadState.Failed);
            failed.CompletedAt = Now.AddDays(-2);
            var gone = parts.Collect.Downloads.Jobs.Single(j => j.State == DownloadState.Unavailable);
            gone.CompletedAt = Now.AddDays(-9);
            await parts.Page.RefreshAsync();
            Assert.Equal(("取れなかったものが 1件あります", "理由を見る"), (parts.Text("StripTitle"), parts.Text("ProblemText"))); // サイトから取れないものは、その日のうちだけ数える

            Assert.False(parts.Shows("Chips"));
            parts.Find<Button>("ProblemButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal((true, true, false), (parts.Shows("Chips"), parts.Shows("ProblemArea"), parts.Shows("WallArea")));
            Assert.Equal(["取れなかったもの 2"], parts.Chips);
            Assert.Equal(["すべて", "Rule34Video", "hitomi.la", "取れなかったもの 2", "届いたものの記録を消す…"], parts.Filters);
            Assert.Equal([failed, gone], parts.Find<ItemsControl>("ProblemList").Items.Cast<DownloadJob>());
            Assert.EndsWith("架空の理由", failed.ProblemText, StringComparison.Ordinal);
            Assert.EndsWith("サイトから取れません：動画が削除されています", gone.ProblemText, StringComparison.Ordinal);

            // 最大化しても、行が横に伸びすぎない（2026-12-15 ユーザー指摘「横にびよーんと伸びる」）
            UiThread.Layout(parts.Window, 2290, 1200);
            var area = parts.Find<FrameworkElement>("ProblemArea");
            Assert.Equal(1120, area.ActualWidth);
            Assert.Equal((2290 - 16 - 1120) / 2, area.TranslatePoint(new Point(), parts.Window).X, 0.6);

            // 1 件ずつ消せる
            parts.Collect.Downloads.Forget(gone);
            Assert.Empty(parts.Collect.Store.GetUnavailable());
            parts.Collect.Downloads.Forget(failed);
            await parts.Page.RefreshAsync();
            Assert.Equal("取れなかったものはありません", parts.Text("EmptyTitle"));

            parts.Press("hitomi.la");
            await parts.Page.SearchAsync();
            UiThread.Layout(parts.Window, 1300, 800);
            Assert.Equal(["昨日の本"], parts.Wall.Tiles.Select(t => t.Item!.Title));
            Assert.Equal(true, parts.Find<Button>("FilterButton").Tag); // 絞り込んでいる印
            parts.Press("すべて");
            await parts.Page.SearchAsync();
            UiThread.Layout(parts.Window, 1300, 800);
            Assert.Equal(["昨日の動画", "昨日の本"], parts.Wall.Tiles.Select(t => t.Item!.Title).Order(StringComparer.Ordinal));
        }
        finally
        {
            await parts.Collect.CloseAsync();
        }
    });

    /// <summary>
    /// 整理でよく消す作者なので止めたもの（2026-12-30）: 取れなかった数には入れず、同じ一覧に理由を出す。1 件だけ保存するか、その作者を止めないようにするかを選べる。
    /// </summary>
    [Fact]
    public void Page_ShowsWhatWasStopped_AndCanLetTheAuthorThrough() => UiThread.Run(async () =>
    {
        var parts = await OpenPage(store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetAuthorRule(Sources.Pawchive, "patreon.1", stop: true, "架空の作者");
        });
        try
        {
            var downloads = parts.Collect.Downloads;
            foreach (var i in Enumerable.Range(1, 3))
                Assert.Equal(EnqueueResult.Stopped, downloads.Enqueue(Sources.Pawchive, $"patreon.1.{i}", "https://example.invalid/", $"架空の投稿 {i}"));
            await parts.Page.RefreshAsync();
            Assert.Equal(("整理でよく消す作者の作品 3件を止めました", "理由を見る", false), (parts.Text("StripTitle"), parts.Text("ProblemText"), parts.Shows("RetryButton")));
            Assert.True(parts.Shows("EmptyState")); // 壁には並べない

            parts.Find<Button>("ProblemButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(["止めたもの 3"], parts.Chips);
            Assert.Equal(("止めたもの", false), (parts.Text("ProblemsHeading"), parts.Shows("RetryProblemsButton")));
            UiThread.Layout(parts.Window, 1300, 800);
            var list = parts.Find<ItemsControl>("ProblemList");
            var row = (FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(0);
            var buttons = Descendants<Button>(row).Where(b => b.IsVisible || b.Visibility == Visibility.Visible).ToList();
            Assert.Equal(["それでも保存", "この作者は止めない"], buttons.Select(b => b.Content as string).Where(c => c is { Length: > 1 }));

            buttons.Single(b => b.Content is "それでも保存").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(1, downloads.Jobs.Count(j => j.State == DownloadState.Waiting));
            await parts.Page.RefreshAsync();
            UiThread.Layout(parts.Window, 1300, 800);
            Assert.Equal(["止めたもの 2"], parts.Chips);
            var next = Descendants<Button>((FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(0)).Single(b => b.Content is "この作者は止めない");
            next.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(3, downloads.Jobs.Count(j => j.State == DownloadState.Waiting));
            Assert.Equal("「架空の作者」の作品は、これから止めずに保存します。止めていた 2件の保存を予約しました。", parts.Collect.Shell.StatusText);

            // 取れなかったものといっしょのときは、両方の数を分けて書く
            AddJob(parts, "20", "取れなかった本", DownloadState.Failed);
            parts.Collect.Store.SetAuthorRule(Sources.Pawchive, "patreon.2", stop: true);
            downloads.Enqueue(Sources.Pawchive, "patreon.2.1", "https://example.invalid/", "架空の投稿 9");
            await parts.Page.RefreshAsync();
            parts.Page.ShowProblems(true);
            Assert.Equal(["保存しなかったもの 2"], parts.Chips);
            Assert.Equal("取れなかったもの 1件と止めたもの 1件の理由を見る", parts.Find<Button>("ProblemButton").ToolTip);
        }
        finally
        {
            await parts.Collect.CloseAsync();
        }
    });

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject =>
        Enumerable.Range(0, System.Windows.Media.VisualTreeHelper.GetChildrenCount(root)).Select(i => System.Windows.Media.VisualTreeHelper.GetChild(root, i))
            .SelectMany(c => (c is T hit ? new[] { hit } : []).Concat(Descendants<T>(c)));

    /// <summary>広い窓では絵を大きくせずに枚数を増やし、狭い窓では日付の列をやめてボタンを印だけにする。</summary>
    [Fact]
    public void Page_FitsTheWindow() => UiThread.Run(async () =>
    {
        var parts = await OpenPage(store =>
        {
            for (var i = 0; i < 80; i++)
                AddPast(Now.AddDays(-i / 40), Sources.Rule34Video, "v" + i, $"見本の動画 {i}", $@"D:\架空\{i}.mp4");
        });
        try
        {
            AddJob(parts, "30", "待っている本", DownloadState.Waiting);
            AddJob(parts, "31", "取れなかった本", DownloadState.Failed);
            await parts.Page.RefreshAsync();
            foreach (var width in new[] { 900, 1300, 2290 })
            {
                UiThread.Layout(parts.Window, width, 900);
                Assert.True(parts.Shows("Rail"));
                Assert.Equal(ScrollBarVisibility.Hidden, parts.Find<ScrollViewer>("Scroller").VerticalScrollBarVisibility);
                Assert.All(parts.Wall.Tiles, t => Assert.InRange(t.ActualHeight - ArrivalTile.CaptionHeight, 120, 270));
                Assert.True(parts.Find<FrameworkElement>("PauseText").IsVisible || parts.Shows("PauseText"));
            }
            UiThread.Layout(parts.Window, 500, 700);
            Assert.Equal((false, false, false), (parts.Shows("Rail"), parts.Shows("PauseText"), parts.Shows("RetryText")));
            Assert.Equal(ScrollBarVisibility.Auto, parts.Find<ScrollViewer>("Scroller").VerticalScrollBarVisibility);
            Assert.Equal("1件", parts.Text("ProblemText"));
            Assert.True(parts.Find<FrameworkElement>("StripTitle").ActualWidth > 120, "帯の題名が隠れている");
        }
        finally
        {
            await parts.Collect.CloseAsync();
        }
    });

    /// <summary>押すと、その日に届いたものの並びで開く。右クリックの項目は、今の様子に合わせる。</summary>
    [Fact]
    public void Page_OpensWithTheDaysList() => UiThread.Run(async () =>
    {
        var opened = new List<(string Path, int Count, string Label)>();
        var parts = await OpenPage(store =>
        {
            AddPast(Now.AddDays(-1), Sources.Hitomi, "5", "昨日の本", @"D:\架空\昨日の本.zip");
            AddPast(Now.AddDays(-1).AddMinutes(1), Sources.Rule34Video, "6", "昨日の動画", @"D:\架空\昨日の動画.mp4");
            AddPast(Now.AddDays(-5), Sources.Rule34Video, "7", "前の動画", @"D:\架空\前の動画.mp4");
        });
        try
        {
            var page = new DownloadsPage(parts.Collect.Shell, parts.Collect.Store, parts.Collect.Downloads, new ThumbnailCache(_temp.Combine("thumbs")), _ => { })
            {
                OpenArrivals = (path, paths, label) => opened.Add((path, paths.Count, label)),
            };
            var window = new Grid { Children = { page } };
            page.Watch();
            await page.LoadAsync();
            UiThread.Layout(window, 1300, 800);
            var wall = (ArrivalWall)page.FindName("Wall");
            foreach (var title in new[] { "昨日の動画", "前の動画" })
                wall.Tiles.Single(t => t.Item!.Title == title).Press(new Point(5, 60));
            Assert.Equal([(@"D:\架空\昨日の動画.mp4", 2, "昨日届いたもの"), (@"D:\架空\前の動画.mp4", 1, "12月11日に届いたもの")], opened);

            List<string> Menu(ArrivalItem item)
            {
                var menu = new ContextMenu();
                page.FillItemMenu(menu, item);
                return [.. menu.Items.OfType<MenuItem>().Select(m => (string)m.Header)];
            }
            Assert.Equal(["開く", "ファイルの場所を開く", "作品のページを開く", "この記録を消す（ファイルは残ります）"], Menu(wall.Tiles.First().Item!));
            Assert.Equal(["取りやめる", "作品のページを開く"], Menu(new ArrivalItem(AddJob(parts, "40", "待っている本", DownloadState.Waiting))));
            Assert.Equal(["もう一度保存する", "作品のページを開く", "この一覧から消す"], Menu(new ArrivalItem(AddJob(parts, "41", "取れなかった本", DownloadState.Failed))));

            // 記録だけを 1 件消す
            parts.Collect.Downloads.ForgetArrival(wall.Tiles.Single(t => t.Item!.Title == "前の動画").Item!.LogId!.Value);
            Assert.Equal(["昨日の本", "昨日の動画"], parts.Collect.Store.GetArrivals().Select(a => a.Log.Title));
        }
        finally
        {
            await parts.Collect.CloseAsync();
        }
    });

    /// <summary>ダウンロードの欄は、サイトの右に出し入れする。出したことと幅は覚え、AI のサイトでは出さない。頼まれたら（ホームのカード）出す。</summary>
    [Fact]
    public void Panel_OpensBesideTheSite() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false, prepare: store => store.SetSetting(SettingKeys.ArrivalPanelWidth, "500"));
        try
        {
            var (view, bar) = (collect.View, collect.Bar);
            view.Show(ShellViewModel.SitesLabel);
            Assert.Equal((false, null, null), (view.IsArrivalPanelOpen, view.Downloads, view.ArrivalSearch)); // はじめは閉じている
            Assert.Equal(false, bar.ArrivedButton.Tag);

            var site = Assert.Single(collect.ShownPages);
            bar.ArrivedButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal((true, true), (view.IsArrivalPanelOpen, bar.ArrivedButton.Tag is true));
            Assert.Equal([site], collect.ShownPages); // サイトは左に出たまま
            Assert.Same(view.Downloads!.Search, view.ArrivalSearch);
            Assert.Equal(500, ((Grid)((FrameworkElement)view.Downloads.Parent).Parent).ColumnDefinitions[2].Width.Value);
            Assert.Equal("1", collect.Store.GetSetting(SettingKeys.ArrivalPanel));

            view.SelectTab("hitomi.la"); // サイトを替えても出したまま
            Assert.True(view.IsArrivalPanelOpen);

            ((Button)view.Downloads.FindName("CloseButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal((false, null, "0"), (view.IsArrivalPanelOpen, view.ArrivalSearch, collect.Store.GetSetting(SettingKeys.ArrivalPanel)));

            collect.Shell.OpenDownloads();
            Assert.Equal((ShellViewModel.SitesLabel, true, false), (collect.Shell.SelectedNav.Label, view.IsArrivalPanelOpen, collect.Shell.WantsDownloads));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
