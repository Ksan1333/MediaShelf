using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 画面が止まる時間を短くする（2026-12-15 ユーザー「1~8はなおしてほしい」の 5）: 一覧の行を読み込みと一緒に裏で作っておく・日付の並べ方・
/// 描画の準備を先に始める。行を作っておくのは、ふだんは作品が 2 万件以上のときだけなので、ここでは 0 件からにして確かめる。ファイル名はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class PreparedRowsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public PreparedRowsTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        _library.SetWorkAgeRating(_library.ListWorks().First(w => w.Kind == MediaKind.Video), AgeRating.R18);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private ShellViewModel Shell(bool prepare) =>
        TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: _temp.Combine("data")) { PreparedRowsFrom = prepare ? 0 : int.MaxValue });

    /// <summary>作ってある行の数（一覧に出していないものも）。</summary>
    private static int Rows(ShellViewModel shell) =>
        ((Dictionary<string, WorkRow>)typeof(ShellViewModel).GetField("_rowCache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(shell)!).Count;

    private static void OpenHub(ShellViewModel shell) => shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");

    [Fact]
    public void PreparedRows_MakeTheSameListAsRowsMadeWhenShown() => UiThread.Run(async () =>
    {
        var lists = new List<List<(string Id, string Subtitle, string Date, bool Blurred, double Radius)>>();
        foreach (var prepare in new[] { false, true })
        {
            var shell = Shell(prepare);
            shell.ShowHome();
            (shell.BlurEnabled, shell.BlurFrom, shell.SortBy) = (true, AgeRating.R18, SortBy.Date);
            await shell.ReloadAsync();
            Assert.Equal(prepare, Rows(shell) == _library.ListWorks().Count); // ホームを見ているうちに、全部の行ができている
            OpenHub(shell);
            lists.Add([.. shell.Works.Select(r => (r.Work.Id, r.Subtitle, r.SortDateText, r.IsBlurred, r.BlurRadius))]);
        }
        Assert.NotEmpty(lists[0]);
        Assert.Contains(lists[0], r => r.Blurred);
        Assert.Contains(lists[0], r => !r.Blurred);
        Assert.Equal(lists[0], lists[1]);
    });

    /// <summary>起動のキャッシュから出すときも、行ができている。</summary>
    [Fact]
    public void PreparedRows_ComeWithTheStartupCache() => UiThread.Run(async () =>
    {
        var first = Shell(prepare: true);
        await first.ReloadAsync();
        var cache = _temp.Combine("data", WorksCache.FileName);
        for (var i = 0; i < 200 && !File.Exists(cache); i++)
            await Task.Delay(50);

        var second = Shell(prepare: true);
        second.ShowHome();
        Assert.True(await second.ShowCachedLibraryAsync());
        Assert.Equal(_library.ListWorks().Count, Rows(second));
        await second.ReloadAsync(); // DB と同じなら差し替えない。違えば、作っておいた行に替わる
        Assert.Equal(_library.ListWorks().Count, Rows(second));
    });

    /// <summary>読み直しても、読み込み済みのサムネイルは新しい行に引き継ぐ（カードがちらつかない。v1.4.2 と同じ）。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Reload_HandsOverLoadedThumbnails(bool prepare) => UiThread.Run(async () =>
    {
        var shell = Shell(prepare);
        await shell.ReloadAsync();
        OpenHub(shell);
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4);
        var before = shell.Works[0];
        before.SetThumbnail(image);

        await shell.ReloadAsync();
        var after = shell.Works.Single(r => r.Work.Id == before.Work.Id);
        Assert.NotSame(before, after);
        Assert.Same(image, after.LoadedThumbnail);
        Assert.Null(shell.Works.First(r => r.Work.Id != before.Work.Id).LoadedThumbnail);
    });

    /// <summary>行を作っている間にぼかしの設定を変えたら、受け取るときに当て直す（作ったときの設定のまま、ぼかさずに出さない）。</summary>
    [Fact]
    public void BlurChangedWhilePreparing_IsAppliedWhenTheRowsArrive() => UiThread.Run(async () =>
    {
        var shell = Shell(prepare: true);
        await shell.ReloadAsync();
        (shell.BlurEnabled, shell.BlurFrom) = (false, AgeRating.R18);
        var rows = shell.PrepareRows(_library.GetRoots(), _library.ListWorks())!;
        var adult = rows.Rows.Values.Single(r => r.Work.EffectiveAgeRating == AgeRating.R18);
        Assert.False(adult.IsBlurred);

        shell.BlurEnabled = true;
        shell.ReplaceRows(rows);
        Assert.True(adult.IsBlurred);
        Assert.Single(rows.Rows.Values, r => r.IsBlurred);
    });

    /// <summary>日付の並べ方は、1 件ずつ比べるのと同じ結果（フォルダーが先・日付の順・同じ日付の中は元の並びのまま）。</summary>
    [Fact]
    public void ByDate_IsTheSameAsComparingEveryRow()
    {
        var random = new Random(20261215);
        var rows = Enumerable.Range(0, 2_000).Select(i =>
        {
            var name = $"20{random.Next(20, 27)}-0{random.Next(1, 10)}-1{random.Next(0, 10)}_架空 {i}";
            var folder = random.Next(3) == 0;
            return new WorkRow(new WorkSummary("w" + i, "r1", folder ? name : name + ".mp4", folder ? WorkUnit.Folder : WorkUnit.File, MediaKind.Video, name,
                AgeRating.Unrated, false, null, Availability.Online, 1, DateTime.UnixEpoch), "架空", RootState.Online);
        }).ToList();
        Assert.All(rows, r => Assert.NotEmpty(r.SortDateText));
        Assert.Equal(
            rows.OrderBy(r => WorkOrdering.FolderRank(r.Work)).ThenBy(r => r.SortDateText, StringComparer.Ordinal).Select(r => r.Work.Id),
            ShellViewModel.ByDate(rows).Select(r => r.Work.Id));
    }

    /// <summary>描画の準備のスレッドは、窓を出したら終わる（残すと、ほかのアプリからの知らせを受け取る窓が残る）。</summary>
    [Fact]
    public void RenderWarmup_EndsItsThread()
    {
        RenderWarmup.Start();
        var thread = RenderWarmup.StopCurrent();
        Assert.NotNull(thread);
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));

        RenderWarmup.Start();
        Thread.Sleep(300); // 準備が終わって、待っているところで終わらせる
        Assert.True(RenderWarmup.StopCurrent()!.Join(TimeSpan.FromSeconds(30)));
        Assert.Null(RenderWarmup.StopCurrent()); // 2 度目は何もしない
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
