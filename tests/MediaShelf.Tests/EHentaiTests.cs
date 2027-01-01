using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// 2027-01-01 ユーザー希望「e-hentai に対応してほしい」。e-hentai の作品は、hitomi.la の同じ番号の作品として扱い、保存も hitomi.la から行う。
/// 作品・作者はどれも架空で、画面は架空のページ（FakeSites/ehentai.html）に差し替え、ネットにはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class EHentaiTests : IDisposable
{
    private const string Arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";

    private readonly TempDirectory _temp = new();
    private readonly string? _arguments = Environment.GetEnvironmentVariable(Arguments);

    public EHentaiTests() => Environment.SetEnvironmentVariable(Arguments, "--host-resolver-rules=\"MAP * ~NOTFOUND\"");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Arguments, _arguments);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static string Folder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "FakeSites");

    /// <summary>hitomi.la の記録。100102 は hitomi.la にない作品。</summary>
    private static string? Record(string url) => Path.GetFileNameWithoutExtension(url) is var id && id == "100102" ? null
        : $$"""var galleryinfo = {"files":[{"hash":"{{new string('a', 64)}}","width":400,"height":560},{"hash":"{{new string('b', 64)}}","width":400,"height":560}],"title":"Sample Book {{id}}","japanese_title":"架空の本 {{id}}","artists":[{"artist":"sample artist","url":"/artist/sample%20artist-all.html"}]}""";

    private CollectWindow Open(Action<Store>? prepare = null)
    {
        var html = File.ReadAllText(Path.Combine(Folder(), "ehentai.html"));
        var collect = CollectWindow.Open(_temp, shown: true, store =>
        {
            store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
            store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
            prepare?.Invoke(store);
        }, source => source == Sources.EHentai ? html : "<!doctype html><title>架空</title>", width: 1600);
        collect.View.Show(ShellViewModel.SitesLabel);
        collect.Downloads.HitomiGetter = (url, _) => Task.FromResult(Record(url));
        collect.View.SelectTab("e-hentai");
        return collect;
    }

    /// <summary>題名が出る前のページから保存を始めると、題名がサイトの名前だけになる。番号の名前で保存しないよう、記録の題名を使う。</summary>
    [Fact]
    public void ATitleNotYetOnThePage_IsTakenFromTheRecord() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            async Task<string> TitleOf(string id, string title)
            {
                var job = new DownloadJob(Sources.Hitomi, id, $"https://hitomi.la/reader/{id}.html#1", title);
                await collect.Downloads.RecordHitomiInfoAsync(job);
                return FileNames.Titled(job.Title, job.Id, "zip");
            }
            Assert.Equal("架空の本 100101.zip", await TitleOf("100101", "| Hitomi.la"));
            Assert.Equal("架空の本 100101.zip", await TitleOf("100101", "ID 100101"));
            Assert.Equal("ページの題名.zip", await TitleOf("100101", "ページの題名 | Hitomi.la"));
            Assert.Equal("100102.zip", await TitleOf("100102", "| Hitomi.la")); // 記録も読めないときだけ、番号
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    private static SitePage PageOf(CollectWindow collect) => collect.Created.Values.OfType<SitePage>().Single(p => p.Source == Sources.EHentai);

    [Fact]
    public void Site_ListsTheWorks_AsTheSameWorksOnHitomi() => UiThread.Run(async () =>
    {
        var collect = Open(store => store.RecordSaved(Sources.Hitomi, "100103", null, "架空の本 100103", _temp.Combine("100103.zip")));
        try
        {
            var page = PageOf(collect);
            await CollectWindow.WaitAsync(() => page.ShowsItems && page.ItemsView!.Items.Count() == 25, "一覧の 25 件");
            Assert.Equal(EHentai.Home, page.Address);
            Assert.Equal(["", "japanese", EHentai.Savable], page.Filters.Select(f => f.Value));
            Assert.True(page.ItemsView!.HasNext);
            var items = page.ItemsView!.Items.ToList();
            await CollectWindow.WaitAsync(() => items[0].Gallery is not null, "hitomi.la の記録");
            Assert.Equal(("100101", "架空の本 100101", "sample artist", 2, "2019/3/1"), (items[0].Id, items[0].Name, items[0].Author, items[0].Pages, items[0].PostedText));
            Assert.Equal("https://e-hentai.org/g/100101/0123abcdef/", items[0].Url); // 作品のページは e-hentai で開く
            Assert.Equal("https://thumbs.invalid/100125.webp", items[24].Thumb); // まだ見えていない絵
            await CollectWindow.WaitAsync(() => items[1].GalleryFailures == 2, "hitomi.la にない作品");
            Assert.Equal("Sample Book 100102", items[1].Name);
            Assert.True(items[2].IsSaved); // hitomi.la で保存したもの

            // 押すと、hitomi.la の作品として保存待ちに入る
            await page.SaveAsync([new SiteFound("100120", "https://e-hentai.org/g/100120/0123abcdef/", "Sample Book 100120")]);
            var job = Assert.Single(collect.Downloads.Jobs);
            Assert.Equal((Sources.Hitomi, "100120", "https://hitomi.la/galleries/100120.html", "架空の本 100120"), (job.Source, job.Id, job.Url, job.Title));
            Assert.True(items[19].IsBusy);

            // 続きのページ
            page.ItemsView!.MoreButton.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
            await CollectWindow.WaitAsync(() => page.ItemsView!.Items.Count() == 50, "次の 25 件");
            Assert.Contains("next=", page.Address);

            // サイトのページのままでも、1 作品に 1 つずつボタンが付く
            page.IsPlain = true;
            Assert.Equal("\"25,100201\"", await collect.RunAsync(Sources.EHentai, "(() => { const m = [...document.querySelectorAll('[data-md-id]')]; return m.length + ',' + m[0].dataset.mdId; })()"));
            Assert.Equal(Sources.EHentai, collect.Store.GetSetting(SettingKeys.PlainSites)); // hitomi.la の並べ方は変えない
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [Fact]
    public void WorkPage_SavesTheWork_AndItsAuthorOnHitomi() => UiThread.Run(async () =>
    {
        var collect = Open(store => store.RecordSaved(Sources.Hitomi, "7", null, "架空の本 7", _temp.Combine("7.zip")));
        try
        {
            var page = PageOf(collect);
            await CollectWindow.WaitAsync(() => page.ShowsItems && !page.ItemsView!.IsEmpty, "一覧");
            page.Open("https://e-hentai.org/g/100105/0123abcdef/");
            await CollectWindow.WaitAsync(() => page.Page is { Kind: SitePageKind.Item, Bulk: "sample artist" }, "作品のページ"); // サークルより作家
            await CollectWindow.PressAsync(collect.Bar.ItemButton, "この作品を保存");
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 1 && collect.Store.AuthorsOf(Sources.Hitomi, "100105", null, pageRead: true).Count > 0, "保存の予約と作者の記録");
            Assert.Equal(("100105", "架空の本 100105"), (collect.Downloads.Jobs[0].Id, collect.Downloads.Jobs[0].Title));
            Assert.Equal(["artist/sample%20artist"], collect.Store.AuthorsOf(Sources.Hitomi, "100105", null, pageRead: true).Select(a => a.AccountId));

            // 「全部保存」は、hitomi.la の同じ作家の、日本語のページから集める
            var (from, header) = ("", "");
            page.CollectWorks = url =>
            {
                from = url;
                return Task.FromResult(new DownloadService.Collected([.. new[] { "7", "8" }.Select(id => new DownloadService.CollectedItem(id, $"https://hitomi.la/galleries/{id}.html", "架空の本 " + id, null))]));
            };
            page.AskOwned = (_, panel) => { header = ((System.Windows.Controls.TextBlock)panel.FindName("Header")).Text; return null; };
            page.PressBulk();
            await CollectWindow.WaitAsync(() => header.Length > 0, "確かめる窓");
            Assert.Equal("https://hitomi.la/artist/sample%20artist-japanese.html", from);
            Assert.StartsWith("「sample artist」の作品（日本語）が 2 件見つかりました", header);

            // 作者のページでも同じ。ほかのサイトの URL からは集めない
            Assert.Equal("https://hitomi.la/group/sample%20circle-japanese.html", page.BulkUrl("https://e-hentai.org/tag/group:sample+circle"));
            Assert.Null(page.BulkUrl("https://hitomi.la/artist/sample%20artist-all.html"));
            Assert.Null(page.BulkUrl("https://e-hentai.org/tag/female:sample"));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
