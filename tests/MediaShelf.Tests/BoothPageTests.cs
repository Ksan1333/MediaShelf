using System.IO;
using System.Runtime.CompilerServices;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.Tests;

/// <summary>
/// BOOTH の画面（買った商品の一覧）を、本物の画面と WebView2 で通して確かめる。ページは架空（FakeSites/booth.html）で、外のサイトにはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class BoothPageTests : IDisposable
{
    private const string Arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";
    private readonly TempDirectory _temp = new();
    private readonly string? _arguments = Environment.GetEnvironmentVariable(Arguments);

    public BoothPageTests() => Environment.SetEnvironmentVariable(Arguments, "--host-resolver-rules=\"MAP * ~NOTFOUND\""); // 念のため、名前を引けなくして外へ出さない

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Arguments, _arguments);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static string Html([CallerFilePath] string here = "") => File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "FakeSites", "booth.html"));

    /// <summary>保存は、予約だけにする（全部のサイトを一時停止にしておく）。</summary>
    private CollectWindow Open() => CollectWindow.Open(_temp, shown: true, store =>
    {
        store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
        store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saves"));
        Directory.CreateDirectory(_temp.Combine("saves"));
    }, serve: source => source == Sources.Booth ? Html() : null);

    private static async Task<SitePage> ShowAsync(CollectWindow collect)
    {
        collect.View.Show(ShellViewModel.SitesLabel);
        collect.View.SelectTab("BOOTH");
        var page = (SitePage)collect.Created["BOOTH"];
        await CollectWindow.WaitAsync(() => page.Page?.Shown == 2, "買った商品の 1 ページ目");
        return page;
    }

    /// <summary>集めるときの見えないブラウザーにも、架空のページを返す。</summary>
    private static Action<CoreWebView2> Serve(List<string> asked, bool signedOut = false, bool busy = false) => core =>
    {
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, a) =>
        {
            var page = a.ResourceContext == CoreWebView2WebResourceContext.Document;
            if (page) asked.Add(a.Request.Uri);
            var moved = signedOut && Booth.IsLibrary(a.Request.Uri);
            a.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(page && !moved ? Html() : "")),
                moved ? 302 : page && busy ? 429 : page ? 200 : 404, moved ? "Found" : page && busy ? "Too Many Requests" : page ? "OK" : "Not Found",
                "Content-Type: text/html; charset=utf-8" + (moved ? "\r\nLocation: https://accounts.booth.pm/users/sign_in" : ""));
        };
    };

    [Fact]
    public void TheLibrary_ShowsAButtonOnEachItem_AndTheOtherPagesDoNot() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            var page = await ShowAsync(collect);
            Assert.Equal(Booth.Library, page.Address);
            Assert.Equal(PageBarState.Library, page.Page!.Bulk);
            // 商品ごとに 1 つ。上に並ぶ「おすすめ」（買っていない商品）には付けない
            Assert.Equal("\"1000001,1000002\"", await collect.RunAsync(Sources.Booth, "[...document.querySelectorAll('[data-md-id]')].map((e) => e.dataset.mdId).join()"));
            await CollectWindow.WaitAsync(() => collect.Store.FindBooth("1000002") is not null, "商品の記録");
            var item = collect.Store.FindBooth("1000002")!;
            Assert.Equal(("【VRChat想定】架空の3Dモデル", "架空の工房", "sample-works", false), (item.Title, item.Shop, item.ShopId, item.Opens));
            Assert.Equal([new BoothFile("502", "model_v1.zip"), new BoothFile("503", "texture.zip")], item.Files); // 「ブラウザで開く」は数えない

            // ショップの商品のページには、保存ボタンを出さない
            page.Open("https://sample-artist.booth.pm/");
            await CollectWindow.WaitAsync(() => page.Page is { Shown: 0, Bulk: "" }, "ショップのページ");
            Assert.Equal("0", await collect.RunAsync(Sources.Booth, "document.querySelectorAll('[data-md-id]').length"));
            page.Open("https://booth.pm/ja/items/200001");
            await CollectWindow.WaitAsync(() => page.Address.EndsWith("/items/200001", StringComparison.Ordinal) && page.Page is { Kind: SitePageKind.None }, "商品のページ");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [Fact]
    public void SaveAll_ReadsEveryPage_AndQueuesWhatWasChosen() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            var page = await ShowAsync(collect);
            List<string> asked = [];
            collect.Downloads.BoothGap = TimeSpan.FromMilliseconds(50);
            collect.Downloads.PrepareBoothPage = Serve(asked);
            collect.Store.RecordSaved(Sources.Booth, "1000004", null, "架空の画集", _temp.Combine("saves", "前に保存した画集"));
            (IReadOnlyList<BoothItem> Items, int Saved)? shown = null;
            page.PickBooth = (_, items, saved) =>
            {
                shown = (items, saved);
                return [.. items.Where(i => i.Opens)];
            };

            await CollectWindow.WaitAsync(() => page.Page?.Bulk == PageBarState.Library, "全部保存のボタン");
            page.PressBulk();
            await CollectWindow.WaitAsync(() => shown is not null, "選ぶ窓");
            Assert.Equal([Booth.Library, Booth.Library + "?page=2", Booth.Gifts], asked);
            Assert.Equal(["1000001", "1000002", "1000003"], shown!.Value.Items.Select(i => i.Id)); // 保存済みのギフトは出さない
            Assert.Equal(1, shown.Value.Saved);
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 2, "保存待ち");
            Assert.Equal(["1000001", "1000003"], collect.Downloads.Jobs.Select(j => j.Id).Order());
            Assert.All(collect.Downloads.Jobs, j => Assert.Equal(DownloadState.Waiting, j.State));
            Assert.Empty(collect.Downloads.Collecting);
            Assert.Contains("2 件の保存を予約しました", collect.Shell.StatusText, StringComparison.Ordinal);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [Fact]
    public void CollectingWhileSignedOut_SaysSo() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            await ShowAsync(collect);
            List<string> asked = [];
            collect.Downloads.PrepareBoothPage = Serve(asked, signedOut: true);
            var error = await Assert.ThrowsAsync<DownloadService.BoothSignedOutException>(() => collect.Downloads.CollectBoothAsync((_, _) => { }, CancellationToken.None));
            Assert.Contains("ログインしていません", error.Message, StringComparison.Ordinal);
            Assert.Single(asked, Booth.IsLibrary);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [Fact]
    public void WhenTheSiteIsBusy_TheListIsLeftAloneForAnHour() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            await ShowAsync(collect);
            collect.Downloads.SetPaused(Sources.Booth, false);
            List<string> asked = [];
            collect.Downloads.PrepareBoothPage = Serve(asked, busy: true);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => collect.Downloads.CollectBoothAsync((_, _) => { }, CancellationToken.None));
            Assert.Contains("混み合っている", error.Message, StringComparison.Ordinal);
            Assert.True(collect.Downloads.IsPaused(Sources.Booth));
            Assert.InRange(collect.Downloads.ResumesAt(Sources.Booth)!.Value - DateTimeOffset.Now, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));
            Assert.Single(asked);

            // 休んでいる間にもう一度押しても、読みに行かない
            await Assert.ThrowsAsync<InvalidOperationException>(() => collect.Downloads.CollectBoothAsync((_, _) => { }, CancellationToken.None));
            Assert.Single(asked);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [Fact]
    public void ThePickWindow_LeavesOutWhatCannotBeOpened() => UiThread.Run(() =>
    {
        BoothItem[] items =
        [
            new("1", "【VRChat想定】架空の3Dモデル", "架空の工房", "sample-works", null, [new("11", "model.zip"), new("12", "texture.zip")]),
            new("2", "架空の漫画", "架空の絵描き", "sample-artist", null, [new("21", "本.zip")]),
        ];
        bool? closed = null;
        var content = BoothPickDialog.Build(items, 3, ok => closed = ok, out var chosen);
        content.Measure(new System.Windows.Size(800, 600));
        content.Arrange(new System.Windows.Rect(0, 0, 800, 600));
        Assert.Equal(["2"], chosen().Select(i => i.Id));
        var all = Find<System.Windows.Controls.CheckBox>(content).Single(b => b.Content as string == "すべて選ぶ");
        all.IsChecked = true;
        all.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(["2", "1"], chosen().Select(i => i.Id)); // 開けるものが先
        var save = Find<System.Windows.Controls.Button>(content).Single(b => b.IsDefault);
        Assert.Equal("2 件を保存する", save.Content);
        save.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.True(closed);
        return Task.CompletedTask;

        static IEnumerable<T> Find<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject =>
            System.Windows.LogicalTreeHelper.GetChildren(parent).OfType<System.Windows.DependencyObject>().SelectMany(c => c is T t ? Find<T>(c).Prepend(t) : Find<T>(c));
    });
}
