using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows.Threading;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// 2027-01-01 ユーザー希望「nhentaiも対応してほしい」。作品・作者・ページはどれも架空で、ネットにはつながない。
/// 保存は API の答えと絵を取る所だけを、画面は架空のページ（FakeSites/nhentai.html）に差し替える。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class NhentaiTests : IDisposable
{
    private const string Arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS", Id = "100001";
    private const string Config = """{ "image_servers": ["https://i1.nhentai.net", "https://i2.nhentai.net"], "thumb_servers": ["https://t1.nhentai.net"] }""";

    private readonly TempDirectory _temp = new();
    private readonly string? _arguments = Environment.GetEnvironmentVariable(Arguments);
    private readonly List<string> _asked = [];
    private Store _store = null!;

    public NhentaiTests() => Environment.SetEnvironmentVariable(Arguments, "--host-resolver-rules=\"MAP * ~NOTFOUND\"");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Arguments, _arguments);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string Manga => _temp.Combine("media", "manga");

    private string[] Saved() => !Directory.Exists(Manga) ? [] : [.. Directory.EnumerateFiles(Manga, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Manga, f)).Order(StringComparer.Ordinal)];

    private static string Gallery(int pages) => JsonSerializer.Serialize(new
    {
        id = 100001,
        title = new { english = "[Sample Circle (Sample Artist)] Sample Book [Japanese]", japanese = "[架空サークル (架空の作者)] 架空の漫画" },
        pages = Enumerable.Range(1, pages).Select(i => new { path = $"galleries/2000001/{i}.webp" }),
        tags = new[] { new { type = "group", name = "sample circle", url = "/group/sample-circle/" }, new { type = "artist", name = "sample artist", url = "/artist/sample-artist/" } },
    });

    private DownloadService Service(Func<string, string> api, Func<string, byte[]>? image = null)
    {
        var folder = _temp.Combine("collect");
        Directory.CreateDirectory(folder);
        _store = new Store(Path.Combine(folder, "collect.db")) { MediaFolder = (_, _) => Manga };
        var service = new DownloadService(_store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            NhentaiPageGap = TimeSpan.Zero, NhentaiListGap = TimeSpan.Zero,
            NhentaiApi = (path, _) => { _asked.Add(path); return Task.FromResult(path == Nhentai.ConfigApi ? Config : api(path)); },
            NhentaiImageGetter = async (url, path, ct) => { _asked.Add(url); await File.WriteAllBytesAsync(path, image?.Invoke(url) ?? [1, 2, 3], ct); },
        };
        service.Attach((CoreWebView2Environment)RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        return service;
    }

    private static async Task<DownloadJob> SaveAsync(DownloadService downloads)
    {
        Assert.Equal(EnqueueResult.Added, downloads.Enqueue(Sources.Nhentai, Id, Nhentai.GalleryUrl(Id), "一覧の題名"));
        for (var i = 0; i < 500 && downloads.Find(Sources.Nhentai, Id) is { IsActive: true } job && !(job.State == DownloadState.Waiting && (job.RetryAt is not null || downloads.IsPaused(Sources.Nhentai))); i++)
            await Task.Delay(20);
        return downloads.Find(Sources.Nhentai, Id)!;
    }

    [Fact]
    public void OneWork_BecomesOneZip_InTheFolderOfItsAuthor() => UiThread.Run(async () =>
    {
        var downloads = Service(_ => Gallery(12), url => [byte.Parse(Path.GetFileNameWithoutExtension(url))]);
        var job = await SaveAsync(downloads);
        Assert.Equal((DownloadState.Completed, "12ページ", "架空の漫画"), (job.State, job.Detail, job.Title));
        Assert.Equal([@"@tmp\sample artist\架空の漫画.zip"], Saved());
        using (var zip = ZipFile.OpenRead(job.Path!))
        {
            Assert.Equal(Enumerable.Range(1, 12).Select(i => $"{i:000}.webp"), zip.Entries.Select(e => e.FullName)); // 10 が 2 より前に来ない
            Assert.Equal(12, zip.Entries[^1].Open().ReadByte());
        }
        Assert.Equal([Nhentai.GalleryApi(Id), Nhentai.ConfigApi, "https://i2.nhentai.net/galleries/2000001/1.webp"], _asked.Take(3)); // 番号で、使うサーバーを散らす
        Assert.Equal(job.Path, _store.GetSavedPath(Sources.Nhentai, Id));
        Assert.Equal(["artist/sample-artist", "group/sample-circle"], _store.AccountsOfFiles([job.Path!]).Select(a => a.AccountId).Order());
        Assert.False(Directory.Exists(_temp.Combine("collect", "tmp", "nhentai-" + Id)));
    });

    [Fact]
    public void AfterAFailure_OnlyTheRestIsFetched() => UiThread.Run(async () =>
    {
        var broken = true;
        var downloads = Service(_ => Gallery(4), url => broken && url.EndsWith("/3.webp", StringComparison.Ordinal) ? throw new HttpRequestException("切れた", null, HttpStatusCode.Unauthorized) : [1]);
        var old = Directory.CreateDirectory(_temp.Combine("collect", "tmp", "nhentai-99")).FullName;
        Directory.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-8));
        var job = await SaveAsync(downloads);
        Assert.Equal(DownloadState.Failed, job.State);
        Assert.False(Directory.Exists(old)); // 使わないまま残っていた、ほかの作品の絵は片付ける
        Assert.Equal(2, _asked.Count(u => u.EndsWith("/3.webp", StringComparison.Ordinal))); // 別のサーバーでも試した
        Assert.Empty(Saved());

        broken = false;
        _asked.Clear();
        downloads.Retry(job);
        for (var i = 0; i < 500 && downloads.Find(Sources.Nhentai, Id) is { State: not DownloadState.Completed }; i++) await Task.Delay(20);
        Assert.Equal(["3.webp", "4.webp"], _asked.Where(u => u.StartsWith("https:", StringComparison.Ordinal)).Select(u => Path.GetFileName(u)));
        Assert.Equal([@"@tmp\sample artist\架空の漫画.zip"], Saved());
    });

    /// <summary>確認の画面を求められたら、続けて頼まずに、サイトの画面で済ませてもらう。混み合っているときは、サイトごと休む。</summary>
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public void WhenTheSiteRefuses_ItStopsAsking(HttpStatusCode status) => UiThread.Run(async () =>
    {
        var downloads = Service(_ => throw new HttpRequestException("架空の断り", null, status));
        var job = await SaveAsync(downloads);
        Assert.Equal(status == HttpStatusCode.Forbidden ? (DownloadState.Failed, false) : (DownloadState.Waiting, true), (job.State, downloads.IsPaused(Sources.Nhentai)));
        Assert.Null(job.RetryAt);
        Assert.Single(_asked);
        Assert.Empty(Saved());
    });

    [Fact]
    public void SaveAll_ReadsTheListInTheChosenLanguage() => UiThread.Run(async () =>
    {
        string Page(int n) => JsonSerializer.Serialize(new
        {
            result = Enumerable.Range(n * 10, 3).Select(i => new { id = i, japanese_title = "架空の漫画 " + i, thumbnail = $"galleries/{i}/thumb.webp", num_pages = i, tag_ids = new[] { i % 10 == 1 ? 12227 : 6346 } }),
            num_pages = 2,
        });
        var downloads = Service(path => path.StartsWith("/api/v2/tags/", StringComparison.Ordinal) ? """{ "id": 77 }""" : Page(path.EndsWith("page=2", StringComparison.Ordinal) ? 2 : 1));
        var found = await downloads.CollectItemsAsync("https://nhentai.net/artist/sample-artist/", "", "", (_, _) => { }, CancellationToken.None, language: "japanese");
        Assert.Equal(["10", "12", "20", "22"], found.Items.Select(i => i.Id));
        Assert.Equal(new DownloadService.CollectedItem("10", "https://nhentai.net/g/10/", "架空の漫画 10", "https://t1.nhentai.net/galleries/10/thumb.webp", Pages: 10), found.Items[0]);
        Assert.StartsWith("ほかの言語の 2 件は入れていません", found.Note);
        Assert.Equal(["/api/v2/tags/artist/sample-artist", Nhentai.ConfigApi, Nhentai.WorksApi(77, 1), Nhentai.WorksApi(77, 2)], _asked);
        Assert.Equal(6, (await downloads.CollectItemsAsync("https://nhentai.net/artist/sample-artist/", "", "", (_, _) => { }, CancellationToken.None, language: "all")).Items.Count);
    });

    // ───────────── サイトの画面 ─────────────

    private static string Folder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "FakeSites");

    [Fact]
    public void Site_ListsTheWorks_AndTheWorkPageCanBeSaved() => UiThread.Run(async () =>
    {
        const string picture = "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSIzMjAiIGhlaWdodD0iMTgwIi8+";
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
        }, source => source != Sources.Nhentai ? "<!doctype html><title>架空</title>" : File.ReadAllText(Path.Combine(Folder(), "nhentai.html")).Replace("'/thumbs/${id}.svg'", $"'{picture}'"), width: 1600);
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("nhentai");
            var page = collect.Created.Values.OfType<SitePage>().Single(p => p.Source == Sources.Nhentai);
            await CollectWindow.WaitAsync(() => page.ShowsItems && page.ItemsView!.Tiles.Count == 25, "一覧の 25 件");
            Assert.Equal(Nhentai.Home, page.Address);
            Assert.Equal(["popular-today", "japanese"], page.Filters.Select(f => f.Value));
            var first = page.ItemsView!.Tiles[0].Item;
            Assert.Equal(("100100", "架空の漫画 100100", "架空の作者"), (first.Id, first.Name, first.Author));
            Assert.Equal("2ページ目へ", collect.Bar.NextPageButton.Content);

            // 言語を選ぶと、その言語の一覧を開き、「全部保存」もその言語になる
            Assert.Equal("japanese", page.BulkLanguage);
            page.PickFilter(SiteFilters.Language, "english");
            await CollectWindow.WaitAsync(() => page.Address == "https://nhentai.net/language/english/?sort=popular-today" && page.ShowsItems, "英語の一覧");
            for (var i = 0; i < 100 && await collect.RunAsync(Sources.Nhentai, "location.pathname + !!document.querySelector('a.cover')") != "\"/language/english/true\""; i++)
                await Task.Delay(50);
            Assert.Equal("english", page.BulkLanguage);
            Assert.Null(collect.Store.GetSetting(SettingKeys.HitomiLanguage));

            // ページを読み直さずに作品へ移っても、作品のページと分かる。中のページの絵には、ボタンを付けない
            await collect.RunAsync(Sources.Nhentai, "document.querySelector('a.cover[href=\"/g/100105/\"]').click()");
            await CollectWindow.WaitAsync(() => collect.Bar.ItemButton.Visibility == System.Windows.Visibility.Visible, "作品のページ");
            Assert.Equal("https://nhentai.net/g/100105/", page.Address);
            var marked = "";
            for (var i = 0; i < 100 && marked != "\"900001,900002\""; i++, await Task.Delay(50))
                marked = await collect.RunAsync(Sources.Nhentai, "[...document.querySelectorAll('[data-md-id]')].map((a) => a.dataset.mdId).join()");
            Assert.Equal("\"900001,900002\"", marked); // 関連の作品だけ
            await CollectWindow.PressAsync(collect.Bar.ItemButton, "この作品を保存");
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 1, "保存の予約");
            Assert.Equal((Sources.Nhentai, "100105", "架空の漫画 100105"), (collect.Downloads.Jobs[0].Source, collect.Downloads.Jobs[0].Id, collect.Downloads.Jobs[0].Title));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
