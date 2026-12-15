using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-12-16 ユーザー希望「サイト、ダウンロードのUIを刷新できないか？」: サイトの画面の帯・URL の欄・ページに重ねるボタン（overlay.js）を、
/// 本物の画面と WebView2 で通して確かめる。ページは、どの URL にもこの PC の中の架空の一覧（FakeSites）を返す。外のサイトにはつながない。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class SiteFlowTests : IDisposable
{
    private const string Arguments = "WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS";

    /// <summary>ページに重ねたボタンの入っている、overlay.js のレイヤー。</summary>
    private const string Layer = "[...document.documentElement.children].map((e) => e.shadowRoot).find((r) => r && r.querySelector('.cards'))";

    /// <summary>見えている（隠していない）作品の数。</summary>
    private const string ShownWorks = "[...document.querySelectorAll('[data-md-id]')].filter((a) => a.getClientRects().length).length";

    private readonly TempDirectory _temp = new();
    private readonly string? _arguments = Environment.GetEnvironmentVariable(Arguments);

    public SiteFlowTests() => Environment.SetEnvironmentVariable(Arguments, "--host-resolver-rules=\"MAP * ~NOTFOUND\""); // 念のため、名前を引けなくして外へ出さない

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(Arguments, _arguments);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>架空のページ（絵は、取りに行かないように中に書き込む）。</summary>
    private static string? FakeSite(string source)
    {
        if (source == CollectWindow.Url)
            return "<!doctype html><meta charset=utf-8><title>架空の動画のページ</title><p>架空の動画</p>";
        var name = source switch { Sources.Rule34Video => "rule34video", Sources.Hitomi => "hitomi", Sources.Pawchive => "pawchive", _ => null };
        return name is null ? null : File.ReadAllText(Path.Combine(Folder(), name + ".html"))
            .Replace("/thumbs/${id}.svg", "data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSIzMjAiIGhlaWdodD0iMTgwIi8+");
    }

    private static string Folder([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "FakeSites");

    /// <summary>保存は、予約だけにする（全部のサイトを一時停止にしておく。本物のサイトへ取りに行かないように）。</summary>
    private CollectWindow Open(Action<Store>? prepare = null) => CollectWindow.Open(_temp, shown: true, store =>
    {
        store.SetSetting(SettingKeys.PausedSources, string.Join(',', Sources.Downloadable));
        store.SetSetting(SettingKeys.SaveFolder, _temp.Combine("saved"));
        prepare?.Invoke(store);
    }, FakeSite, width: 1600);

    private static int Reviewed(CollectWindow collect, string source, IEnumerable<string> ids) => collect.Store.GetStates(source, ids).Count(s => s.Value.Reviewed);

    private static IEnumerable<string> VideoIds(int page) => Enumerable.Range(1, 24).Select(i => (page * 1000 + i).ToString());

    /// <summary>今いるサイトの札に出ている件数。</summary>
    private static string Count(CollectWindow collect) => collect.Bar.CountText;

    /// <summary>Rule34Video → hitomi.la → Pawchive と、1 つのボタンで見終えて進む。最後は「届いたもの」（ダウンロードの画面）。</summary>
    [Fact]
    public void TheRound_GoesFromSiteToSite_AndEndsWithWhatArrived() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            var (bar, address) = (collect.Bar, (TextBox)collect.AddressHost.Content);
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧の 24 件");
            Assert.StartsWith("https://rule34video.com/", address.Text);
            Assert.False(bar.NextPageButton.IsEnabled); // ページが出てすぐは押せない（続けて押して、見ていないページを確認済みにしないように）
            Assert.Equal("2ページ目へ", bar.NextPageButton.Content);
            Assert.Equal("hitomi.laへ", bar.NextSiteText.Text);
            Assert.Equal(0, Reviewed(collect, Sources.Rule34Video, VideoIds(1)));

            await CollectWindow.PressAsync(bar.NextPageButton, "2ページ目へ");
            await CollectWindow.WaitAsync(() => bar.NextPageButton.Content is "3ページ目へ" && Count(collect) == "未確認 24件", "2 ページ目");
            Assert.Equal(24, Reviewed(collect, Sources.Rule34Video, VideoIds(1)));
            Assert.Equal(0, Reviewed(collect, Sources.Rule34Video, VideoIds(2)));
            Assert.Equal("https://rule34video.com/latest-updates/2/", address.Text);

            await CollectWindow.PressAsync(bar.NextSiteButton, "hitomi.la へ");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["hitomi.la"]) && Count(collect) == "未確認 25件", "hitomi.la の一覧");
            Assert.Equal(24, Reviewed(collect, Sources.Rule34Video, VideoIds(2)));
            Assert.Equal("Pawchiveへ", bar.NextSiteText.Text);
            Assert.Equal("https://hitomi.la/popular/today-japanese.html", address.Text);

            await CollectWindow.PressAsync(bar.NextSiteButton, "Pawchive へ");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["Pawchive"]) && Count(collect) == "未確認 50件", "Pawchive の一覧");
            Assert.Equal("届いたものへ", bar.NextSiteText.Text);

            await CollectWindow.PressAsync(bar.NextSiteButton, "届いたものへ");
            await CollectWindow.WaitAsync(() => collect.Shell.SelectedNav.Label == ShellViewModel.DownloadsLabel, "ダウンロードの画面");
            Assert.Equal(50, Reviewed(collect, Sources.Pawchive, Enumerable.Range(0, 50).Select(i => $"patreon.{100 + i}.{700100 + i}")));
            var route = new SiteRoute(collect.Store.GetSetting, collect.Store.SetSetting, Sources.Downloadable);
            Assert.All([Sources.Rule34Video, Sources.Hitomi, Sources.Pawchive], s => Assert.True(route.IsDone(s)));
            Assert.Empty(collect.Downloads.Jobs); // 見終わっただけでは、何も保存しない
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>もう見た作品は隠し、切り替えで出せる。切り替えは覚えておく。全部見終わったページを開き直しても、空のままにしない。</summary>
    [Fact]
    public void SeenWorks_AreHidden_AndTheSwitchBringsThemBack() => UiThread.Run(async () =>
    {
        var collect = Open(store => store.MarkReviewed(Sources.Rule34Video, VideoIds(1).Take(18).Select(id => (id, (string?)null, (string?)null))));
        try
        {
            var bar = collect.Bar;
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 6件", "一覧");
            Assert.Equal("見たもの 18件を隠す", bar.HideText.Text);
            Assert.True(bar.HideToggle.IsChecked);
            Assert.Equal("6", await collect.RunAsync(Sources.Rule34Video, ShownWorks));

            bar.HideToggle.IsChecked = false;
            await CollectWindow.PressAsync(bar.HideToggle, "隠す切り替え");
            await Task.Delay(400);
            Assert.Equal("24", await collect.RunAsync(Sources.Rule34Video, ShownWorks));
            Assert.Equal("false", collect.Store.GetSetting(SettingKeys.HideSeen));

            bar.HideToggle.IsChecked = true;
            await CollectWindow.PressAsync(bar.HideToggle, "隠す切り替え");
            await Task.Delay(400);
            Assert.Equal("6", await collect.RunAsync(Sources.Rule34Video, ShownWorks));
            Assert.Null(collect.Store.GetSetting(SettingKeys.HideSeen));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>一覧の「保存」は 1 度押すと予約し、もう一度押すと取りやめる（押し間違いを戻せるように）。すぐの 2 度押しでは取りやめない。</summary>
    [Fact]
    public void Save_PressedAgain_TakesItBack() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧");
            const string press = Layer + ".querySelector('.dl').click()";
            await collect.RunAsync(Sources.Rule34Video, press);
            await collect.RunAsync(Sources.Rule34Video, press); // ダブルクリック
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 1, "保存の予約");
            await Task.Delay(900);
            var job = Assert.Single(collect.Downloads.Jobs);
            Assert.Equal((Sources.Rule34Video, "1001", DownloadState.Waiting), (job.Source, job.Id, job.State));
            Assert.Equal("架空の動画 1001", job.Title);
            Assert.Single(collect.Store.GetQueued());
            Assert.Equal("未確認 23件", Count(collect)); // 保存を押した作品は確認済み
            Assert.Equal("\"待機中\"", await collect.RunAsync(Sources.Rule34Video, Layer + ".querySelector('.dl .t').textContent"));

            await collect.RunAsync(Sources.Rule34Video, press);
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 0, "取りやめ");
            Assert.Empty(collect.Store.GetQueued()); // 起動し直しても戻ってこない
            await Task.Delay(200);
            Assert.Equal("\"保存\"", await collect.RunAsync(Sources.Rule34Video, Layer + ".querySelector('.dl .t').textContent"));
            Assert.Equal("24", await collect.RunAsync(Sources.Rule34Video, ShownWorks)); // 取りやめた作品は、隠さずに残す
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>作品を開くと、帯のボタンは「最高画質で保存」になる。押すと予約し、もう一度押すと取りやめる。「見終わったら」は出さない。</summary>
    [Fact]
    public void AWorksPage_IsSavedFromTheBar() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            var bar = collect.Bar;
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧");
            Assert.Equal(Visibility.Collapsed, bar.ItemButton.Visibility);

            await collect.RunAsync(Sources.Rule34Video, "document.querySelector('a.th').click()"); // ページを読み直さずに、重ねて開く
            await CollectWindow.WaitAsync(() => bar.ItemButton.Visibility == Visibility.Visible, "作品のページ");
            Assert.Equal("最高画質で保存", bar.ItemButton.Content);
            Assert.Equal((Visibility.Collapsed, Visibility.Collapsed), (bar.NextPageButton.Visibility, bar.NextSiteButton.Visibility));
            Assert.Equal("「架空の作者」を全部保存", bar.BulkText.Text);

            await CollectWindow.PressAsync(bar.ItemButton, "最高画質で保存");
            await CollectWindow.WaitAsync(() => bar.ItemText.Text == "待機中", "保存の予約");
            Assert.Equal("取りやめる", bar.ItemButton.Content);
            Assert.Equal("1001", Assert.Single(collect.Downloads.Jobs).Id);
            await Task.Delay(900);
            await CollectWindow.PressAsync(bar.ItemButton, "取りやめる");
            await CollectWindow.WaitAsync(() => bar.ItemButton.Content is "最高画質で保存", "取りやめ");
            Assert.Empty(collect.Downloads.Jobs);

            await collect.RunAsync(Sources.Rule34Video, "document.querySelector('#close').click()");
            await CollectWindow.WaitAsync(() => bar.NextSiteButton.Visibility == Visibility.Visible, "一覧に戻る");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>「URL から保存」: ページの右下のボタンで予約し、もう一度押すと取りやめる。帯のボタンも同じ。すぐの 2 度押しでは取りやめない。</summary>
    [Fact]
    public void AnyPage_IsSavedFromItsButton_AndTakenBack() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            var (bar, address) = (collect.Bar, (TextBox)collect.AddressHost.Content);
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("URL から保存");
            await CollectWindow.WaitAsync(() => collect.Started.Contains(CollectWindow.Url), "URL から保存のブラウザ");
            Assert.Equal("", address.Text); // 最初の画面では空
            Assert.Equal(Visibility.Collapsed, bar.ItemButton.Visibility);

            Assert.True(collect.View.OpenTyped("example.com/watch/1"));
            await CollectWindow.WaitAsync(() => bar.ItemButton.Visibility == Visibility.Visible && address.Text == "https://example.com/watch/1", "動画のページ");
            Assert.Equal("このページの動画を保存", bar.ItemButton.Content);

            var page = collect.Browsers.Single(b => b.Page == CollectWindow.Url).Browser.CoreWebView2;
            await CollectWindow.WaitAsync(() => page.DocumentTitle == "架空の動画のページ", "ページの中身");
            var size = JsonDocument.Parse(await page.ExecuteScriptAsync("[innerWidth, innerHeight]")).RootElement;
            async Task MouseAsync(string type, double x, double y) => await page.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent",
                JsonSerializer.Serialize(new { type, x, y, button = type == "mouseMoved" ? "none" : "left", clickCount = type == "mouseMoved" ? 0 : 1 }));
            async Task ClickAsync()
            {
                var (x, y) = (size[0].GetDouble() - 70, size[1].GetDouble() - 38); // 右下のボタンの上
                await MouseAsync("mouseMoved", x, y);
                await MouseAsync("mousePressed", x, y);
                await MouseAsync("mouseReleased", x, y);
            }
            await ClickAsync();
            await ClickAsync(); // ダブルクリック
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 1 && bar.ItemText.Text == "待機中", "保存の予約");
            Assert.Equal((Sources.Web, "架空の動画のページ"), (collect.Downloads.Jobs[0].Source, collect.Downloads.Jobs[0].Title));
            await Task.Delay(900);
            Assert.Single(collect.Downloads.Jobs);
            await ClickAsync();
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 0, "取りやめ");
            await CollectWindow.WaitAsync(() => bar.ItemButton.Content is "このページの動画を保存", "帯のボタン");

            await CollectWindow.PressAsync(bar.ItemButton, "このページの動画を保存");
            await CollectWindow.WaitAsync(() => bar.ItemButton.Content is "取りやめる", "保存の予約");
            await CollectWindow.PressAsync(bar.ItemButton, "取りやめる");
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count == 0, "取りやめ");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>URL の欄: 対応サイトの URL はそのサイト、ほかの URL は「URL から保存」、言葉は今のサイトの中の検索。X の投稿の URL は保存を予約する。</summary>
    [Fact]
    public void TheAddressBox_OpensUrls_AndSearchesTheSite() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイト");

            Assert.True(collect.View.OpenTyped("hitomi.la/artist/fictional-japanese.html")); // https:// は省ける
            Assert.Equal(["hitomi.la"], collect.ShownPages);
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Hitomi).Contains("https://hitomi.la/artist/fictional-japanese.html"), "hitomi.la のページ");

            Assert.True(collect.View.OpenTyped("架空 の言葉"));
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Hitomi).Any(u => u.StartsWith("https://hitomi.la/search.html?", StringComparison.Ordinal)), "hitomi.la の中の検索");

            collect.View.SelectTab("Pawchive");
            Assert.False(collect.View.OpenTyped("架空の言葉")); // 検索のページの形が分からないサイト: 何も開かず、下の帯で知らせる
            Assert.Contains("Pawchive の中は", collect.Shell.StatusText);
            Assert.Equal(["Pawchive"], collect.ShownPages);

            Assert.True(collect.View.OpenTyped("https://x.com/fictional/status/1000000000000000001\nhttps://x.com/fictional/status/1000000000000000002"));
            Assert.Equal(["X"], collect.ShownPages);
            Assert.Equal(["1000000000000000001", "1000000000000000002"], collect.Downloads.Jobs.Select(j => j.Id).Order());

            Assert.True(collect.View.OpenTyped("https://example.com/watch/1"));
            Assert.Equal(["URL から保存"], collect.ShownPages);
            await CollectWindow.WaitAsync(() => collect.Opened(CollectWindow.Url).Contains("https://example.com/watch/1"), "URL から保存のページ");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
