using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2027-01-01 ユーザー希望「hitomi.laでもrule34videoでも既にDLしてるやつはDL前に聞くようにしてほしい。その時に容量とか動画長さの比較もしたい」
/// 「一括DLでも既にDL済みがありますと聞いてほしい」。作品・題名は架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class OwnedSaveTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static SiteFound Found(string id, string title, string? time = null) => new(id, "https://rule34video.com/video/" + id + "/", title, Time: time);

    // ───────────── 比べ方 ─────────────

    [Theory]
    [InlineData("3:21", 201)]
    [InlineData("1:02:03", 3723)]
    [InlineData("", null)]
    [InlineData("abc", null)]
    [InlineData("3:-1", null)]
    public void Time_IsRead(string text, int? seconds) => Assert.Equal(seconds, (int?)OwnedCompare.ReadTime(text)?.TotalSeconds);

    [Fact]
    public void Differences_AreShown_OnlyWhenBothAreKnown()
    {
        static OwnedCopy Mine(int? seconds = null, int? pages = null) => new("x", false, 100, seconds is { } s ? TimeSpan.FromSeconds(s) : null, pages);
        static SiteCopy Site(int? seconds = null, int? pages = null) => new(seconds is { } s ? TimeSpan.FromSeconds(s) : null, pages);
        Assert.Null(OwnedCompare.DifferenceOf(Mine(200), Site(202))); // 書き出し方の違いで、少しずれる
        Assert.Equal("長さが違います", OwnedCompare.DifferenceOf(Mine(200), Site(210)));
        Assert.Null(OwnedCompare.DifferenceOf(Mine(3600), Site(3630)));
        Assert.Equal("ページ数が違います", OwnedCompare.DifferenceOf(Mine(pages: 24), Site(pages: 25)));
        Assert.Null(OwnedCompare.DifferenceOf(Mine(), Site(210, 25)));

        const long mb = 1024 * 1024;
        Assert.Equal(("手元より 50.0 MB 大きい", "手元より 50.0 MB 小さい", "手元とほぼ同じ", ""),
            (OwnedCompare.SizeNote(100 * mb, 150 * mb), OwnedCompare.SizeNote(150 * mb, 100 * mb), OwnedCompare.SizeNote(1000 * mb, 1001 * mb), OwnedCompare.SizeNote(null, mb)));
    }

    // ───────────── 手元で探す ─────────────

    /// <summary>同じ番号を保存したものと、題名と同じ名前の作品を見つける。移したものは名前で追い、消したものも「前に保存した」と分かる。</summary>
    [Fact]
    public void Owned_IsFoundByNumberOrByTitle() => UiThread.Run(async () =>
    {
        var shelf = Directory.CreateDirectory(_temp.Combine("E", "棚")).FullName;
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        string Put(string name, int size)
        {
            var path = Path.Combine(shelf, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[size]);
            return path;
        }
        var kept = Put("架空の動画 保存したまま.mp4", 10);
        Put(@"作者^架空の作者\架空の動画 移したあと.mp4", 20);
        Put("架空の動画：題名だけ同じ？ (2).mp4", 30);
        Put("架空の動画 題名だけ同じ.mp4", 40);
        Put("架空の漫画.zip", 50);
        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new ShellFileOpener(_ => null), new WpfDialogService());
        library.AddRoot(shelf);
        library.ScanRoot(library.GetRoots().Single());
        shell.Reload();
        var store = new Store(_temp.Combine("collect.db"));
        store.RecordSaved(Sources.Rule34Video, "1", null, "架空の動画 保存したまま", kept);
        store.RecordSaved(Sources.Rule34Video, "2", null, "架空の動画 移したあと", Path.Combine(shelf, "@tmp", "架空の動画 移したあと.mp4"));
        store.RecordSaved(Sources.Rule34Video, "3", null, "架空の動画 消したもの", Path.Combine(shelf, "架空の動画 消したもの.mp4"));

        var owned = await shell.FindOwnedAsync(store, Sources.Rule34Video,
            [("1", "サイトで題名が変わった"), ("2", "架空の動画 移したあと"), ("3", "架空の動画 消したもの"), ("4", "架空の動画: 題名だけ同じ?"), ("5", "架空の動画 まだないもの"), ("6", "架空の漫画"), ("7", "架空")]);

        Assert.Equal(["1", "2", "3", "4"], owned.Keys.Order());
        Assert.Equal((kept, true, 10L), (owned["1"].Path, owned["1"].SameNumber, owned["1"].Size));
        Assert.Equal((Path.Combine(shelf, @"作者^架空の作者\架空の動画 移したあと.mp4"), true, 20L), (owned["2"].Path, owned["2"].SameNumber, owned["2"].Size));
        Assert.Equal((null, true), (owned["3"].Path, owned["3"].SameNumber));
        Assert.Equal((false, 40L, 1), (owned["4"].SameNumber, owned["4"].Size, owned["4"].More)); // いちばん大きいもの。ほかに 1 つ
        Assert.Equal(["6"], (await shell.FindOwnedAsync(store, Sources.Hitomi, [("6", "架空の漫画"), ("4", "架空の動画 題名だけ同じ")])).Keys); // 漫画は動画と比べない
    });

    // ───────────── 聞く窓 ─────────────

    [Fact]
    public void Panel_StartsWithOnlyTheDifferentOnesChosen_AndCounts() => UiThread.Run(async () =>
    {
        OwnedRow Row(string id, int? mine, string? site) => new(Found(id, "架空の動画 " + id, site), new("x.mp4", true, 100, mine is { } s ? TimeSpan.FromSeconds(s) : null), new(OwnedCompare.ReadTime(site)), picks: true);
        OwnedRow[] rows = [Row("1", 60, "1:00"), Row("2", 60, "5:00"), Row("3", null, "1:00")];
        var panel = new OwnedPanel("架空", rows, fresh: 7, picks: true, (row, _) => Task.FromResult<SiteCopy?>(row.Item.Id == "1" ? new(Size: 200, Quality: 1080) : null));
        var save = (Button)panel.FindName("SaveButton");
        Assert.Equal(["2"], panel.Chosen.Select(r => r.Item.Id));
        Assert.Equal("新しい 7 件と、選んだ 1 件を保存する", save.Content);
        rows[1].IsChosen = false;
        Assert.Equal(("新しい 7 件だけ保存する", true), (save.Content, save.IsEnabled));

        // 容量は、押したときだけ調べる。分からなければ、そう出す
        Assert.Equal("―", rows[0].SiteSize);
        ((Button)panel.FindName("MeasureButton")).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await panel.Measuring;
        Assert.Equal(("200 B", "1080p・手元より 100 B 大きい", "分かりません"), (rows[0].SiteSize, rows[0].SiteNote, rows[1].SiteSize));
        Assert.False(rows[0].IsChosen); // 見ている間に、印を勝手に変えない

        var none = new OwnedPanel("架空", [Row("1", 60, "1:00")], fresh: 0, picks: true, null);
        Assert.Equal(("選んだ 0 件を保存する", false), (((Button)none.FindName("SaveButton")).Content, ((Button)none.FindName("SaveButton")).IsEnabled));
    });

    // ───────────── サイトの画面から ─────────────

    /// <summary>全部保存: 持っているものの一覧を出して選んでもらい、まだないものと合わせて保存待ちに入れる。やめれば何も入れない。</summary>
    [Fact]
    public void SaveAll_ListsWhatIsAlreadyHere() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
            foreach (var id in new[] { "1", "2" })
                store.RecordSaved(Sources.Rule34Video, id, null, "架空の動画 " + id, _temp.Combine(id + ".mp4")); // もう手元にない
        }, _ => "<!doctype html><title>架空</title>");
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイト");
            var page = collect.Created.Values.OfType<SitePage>().Single(p => p.Source == Sources.Rule34Video);
            page.CollectWorks = _ => Task.FromResult(new DownloadService.Collected([.. Enumerable.Range(1, 5).Select(i =>
                new DownloadService.CollectedItem(i.ToString(), $"https://rule34video.com/video/{i}/", "架空の動画 " + i, null, "1:00"))]));
            var (header, choose) = ("", false);
            page.AskOwned = (_, panel) =>
            {
                header = ((TextBlock)panel.FindName("Header")).Text;
                var rows = ((ItemsControl)panel.FindName("Rows")).Items.Cast<OwnedRow>().ToList();
                Assert.Equal(["1", "2"], rows.Select(r => r.Item.Id));
                Assert.Equal(("1:00", "前に保存した・今はない"), (rows[0].SiteLength, rows[0].Reason));
                Assert.Equal("新しい 3 件だけ保存する", ((Button)panel.FindName("SaveButton")).Content);
                rows[1].IsChosen = choose;
                return choose ? panel.Chosen : null;
            };
            const string author = "https://rule34video.com/models/fictional/";
            await page.BulkAsync(author, "架空の作者");
            Assert.Contains("5 件見つかりました", header);
            Assert.Contains("このうち 2 件は、もう持っているか", header);
            Assert.Empty(collect.Downloads.Jobs);

            choose = true;
            await page.BulkAsync(author, "架空の作者");
            Assert.Equal(["2", "3", "4", "5"], collect.Downloads.Jobs.Where(j => j.IsActive).Select(j => j.Id).Order());
            Assert.Equal(["2"], collect.Downloads.Jobs.Where(j => j.Redownload).Select(j => j.Id));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>一覧から頼んだものは、持っていなければすぐ保存待ちに、持っていれば聞いてから入る。やめれば何もしない。続けて押しても窓は 1 つ。</summary>
    [Fact]
    public void Save_AsksFirst_WhenItIsAlreadyHere() => UiThread.Run(async () =>
    {
        var saved = _temp.Combine("保存したもの.mp4");
        File.WriteAllBytes(saved, new byte[2048]);
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable)); // 予約だけにする
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
            store.RecordSaved(Sources.Rule34Video, "1001", null, "架空の動画 1001", saved);
        }, _ => "<!doctype html><title>架空</title>");
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイト");
            var page = collect.Created.Values.OfType<SitePage>().Single(p => p.Source == Sources.Rule34Video);
            Assert.True(page.SavesAgain);
            var asked = new List<IReadOnlyList<OwnedRow>>();
            var answer = false;
            page.AskOwned = (_, panel) =>
            {
                asked.Add([.. ((ItemsControl)panel.FindName("Rows")).Items.Cast<OwnedRow>()]);
                return answer ? panel.Chosen : null;
            };

            await page.SaveAsync([Found("1002", "架空の動画 1002")]);
            Assert.Empty(asked);
            Assert.Equal("1002", Assert.Single(collect.Downloads.Jobs, j => j.IsActive).Id);

            await Task.WhenAll(page.SaveAsync([Found("1001", "架空の動画 1001", "3:21")]), page.SaveAsync([Found("1001", "架空の動画 1001", "3:21")]));
            var row = Assert.Single(Assert.Single(asked));
            Assert.Equal(("2.0 KB", "3:21", "保存済み"), (row.MineSize, row.SiteLength, row.Reason));
            Assert.Single(collect.Downloads.Jobs, j => j.IsActive);

            // もう一度保存すると決めたら、保存待ちに入る。起動し直しても、保存済みとして捨てない
            answer = true;
            await page.SaveAsync([Found("1001", "架空の動画 1001")]);
            var job = collect.Downloads.Jobs.Single(j => j is { IsActive: true, Id: "1001" });
            Assert.True(job.Redownload);
            Assert.True(collect.Store.GetQueued().Single(q => q.ExternalId == "1001").Options.HasFlag(DownloadOptions.Redownload));
            Assert.True(File.Exists(saved));

            // まとめて頼んだら、持っていないものは先に始め、持っているものだけを選んでもらう（違うと分かったものだけ、はじめから選ばれている）
            collect.Downloads.Withdraw(job);
            asked.Clear();
            await page.SaveAsync([Found("1001", "架空の動画 1001"), Found("1003", "架空の動画 1003")]);
            Assert.Equal("1001", Assert.Single(Assert.Single(asked)).Item.Id);
            Assert.Contains(collect.Downloads.Jobs, j => j is { IsActive: true, Id: "1003" });
            Assert.DoesNotContain(collect.Downloads.Jobs, j => j is { IsActive: true, Withdrawn: false, Id: "1001" });
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
