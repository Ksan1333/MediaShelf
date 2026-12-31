using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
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
        // 絵のリンクを並べただけのページ（隠さずに薄くするサイト）
        if (source == Sources.Pixiv)
            return "<!doctype html><title>pixiv</title><body>" + string.Concat(Enumerable.Range(1, 3).Select(i =>
                $"<a href=\"/artworks/{i}\"><img width=200 height=200 src=\"data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSIzMjAiIGhlaWdodD0iMTgwIi8+\"></a>"
                + $"<a href=\"/images/{i}\"><img width=200 height=200 src=\"data:image/svg+xml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHdpZHRoPSIzMjAiIGhlaWdodD0iMTgwIi8+\"></a>"));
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

    /// <summary>
    /// サイトは帯のアイコンで替え、次のページは「続きを読む」で足す。確認済みにするのは「確認済みにする」を押したときだけ。
    /// 帯の右端の「届いたもの」は、ダウンロードの欄を右に出し入れする。
    /// </summary>
    [Fact]
    public void Sites_AreChosenFromTheBar_AndConfirmedByHand() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            var (bar, address) = (collect.Bar, (TextBox)collect.AddressHost.Content);
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧の 24 件");
            Assert.Equal(["Rule34Video", "hitomi.la", "nhentai", "e-hentai", "Pawchive", "ASMR Online", "pixiv", "X", "Misskey", "DLsite", "BOOTH", "YouTube"], bar.Shown.Select(s => s.Site));
            Assert.StartsWith("https://rule34video.com/", address.Text);
            var home = address.Text;
            Assert.False(bar.ConfirmButton.IsEnabled); // ページが出てすぐは押せない（続けて押して、見ていないページを確認済みにしないように）
            Assert.Equal("確認済みにする", bar.ConfirmButton.Content);
            Assert.Equal(0, Reviewed(collect, Sources.Rule34Video, VideoIds(1)));

            await CollectWindow.PressAsync(Page(collect, "Rule34Video").ItemsView!.MoreButton, "続きを読む");
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 48件", "2 ページ目");
            Assert.Equal(0, Reviewed(collect, Sources.Rule34Video, VideoIds(1))); // 次のページへ進むだけでは、確認済みにしない
            Assert.Equal("https://rule34video.com/latest-updates/2/", address.Text);

            await CollectWindow.PressAsync(bar.ConfirmButton, "確認済みにする");
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認なし" && bar.ConfirmButton.Content is "✓ 確認済み", "確認済み");
            Assert.Equal(48, Reviewed(collect, Sources.Rule34Video, VideoIds(1).Concat(VideoIds(2))));
            Assert.False(bar.ConfirmButton.IsEnabled);

            await CollectWindow.PressAsync(bar.ButtonOf("hitomi.la"), "hitomi.la");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["hitomi.la"]) && Count(collect) == "未確認 25件", "hitomi.la の一覧");
            Assert.All(Page(collect, "hitomi.la").ItemsView!.Items, i => Assert.Equal(($"架空の漫画 {i.Id}", "架空の作者"), (i.Name, i.Author))); // 絵のリンクの中は空白だけ
            Assert.Equal("https://hitomi.la/popular/today-japanese.html", address.Text);

            await CollectWindow.PressAsync(bar.ButtonOf("Pawchive"), "Pawchive");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["Pawchive"]) && Count(collect) == "未確認 50件", "Pawchive の一覧");
            await CollectWindow.PressAsync(bar.ConfirmButton, "確認済みにする");
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認なし", "Pawchive を確認済みに");
            Assert.Equal(50, Reviewed(collect, Sources.Pawchive, Enumerable.Range(0, 50).Select(i => $"patreon.{100 + i}.{700100 + i}")));

            // さっき確認済みにしたサイトへ戻ると、見ていたページのまま。前の晩に確認済みにしたままなら、最初のページから
            await CollectWindow.PressAsync(bar.ButtonOf("Rule34Video"), "Rule34Video");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["Rule34Video"]), "Rule34Video へ戻る");
            Assert.Equal("https://rule34video.com/latest-updates/2/", address.Text);
            await CollectWindow.PressAsync(bar.ButtonOf("Pawchive"), "Pawchive");
            Page(collect, "Rule34Video").FinishedAt = DateTimeOffset.Now.AddHours(-10);
            await CollectWindow.PressAsync(bar.ButtonOf("Rule34Video"), "Rule34Video");
            await CollectWindow.WaitAsync(() => address.Text == home, "最初のページ");
            Assert.Null(Page(collect, "Rule34Video").FinishedAt);

            // 右端の「届いたもの」: サイトの右に、ダウンロードの欄を出す・閉じる
            await CollectWindow.PressAsync(bar.ArrivedButton, "届いたもの");
            await CollectWindow.WaitAsync(() => bar.ArrivedButton.Tag is true && collect.View.IsArrivalPanelOpen, "ダウンロードの欄");
            Assert.Equal(["Rule34Video"], collect.ShownPages);
            await CollectWindow.PressAsync(bar.ArrivedButton, "届いたもの");
            await CollectWindow.WaitAsync(() => bar.ArrivedButton.Tag is false && !collect.View.IsArrivalPanelOpen, "欄を閉じる");
            Assert.Empty(collect.Downloads.Jobs); // 確認済みにしただけでは、何も保存しない
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>ブラウザーを片付けたあとに、遅れて動いたタイマーなどが見に来ても落ちない（落ちると、テストの組が途中で終わる）。</summary>
    [Fact]
    public void AfterTheBrowserIsGone_LateWorkFindsNothing() => UiThread.Run(async () =>
    {
        var collect = Open();
        SitePage page;
        try
        {
            collect.Shell.ShowNavPage(ShellViewModel.SitesLabel);
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧の 24 件");
            page = Page(collect, collect.ShownPages.Single());
            Assert.StartsWith("https://rule34video.com/", page.Address);
        }
        finally
        {
            await collect.CloseAsync();
        }
        Assert.Equal(("", false, false, null), (page.Address, page.CanGoBack, page.CanGoForward, page.ReturnLabel));
        page.GoBack();
        page.GoForward();
        page.Reload();
        await page.FinishAsync();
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

    /// <summary>隠さないサイトでも、保存済みはいつも灰色にする（「薄くする」を切っていても）。Civitai などの重ねるスクリプトも同じ（2026-12-19）。</summary>
    [Fact]
    public void SavedWorks_AreAlwaysGray_OnPagesThatAreNotHidden() => UiThread.Run(async () =>
    {
        var collect = Open(store =>
        {
            store.SetSetting(SettingKeys.DimSeen, "false");
            store.RecordSaved(Sources.Pixiv, "1", null, "架空の絵", _temp.Combine("a.png"));
            store.MarkReviewed(Sources.Pixiv, "2", null, null);
        });
        try
        {
            collect.View.SelectTab("pixiv");
            await CollectWindow.WaitAsync(() => collect.ShownPages.SequenceEqual(["pixiv"]) && Count(collect) == "未確認 1件", "pixiv の一覧");
            Assert.Equal("\"/artworks/1\"", await collect.RunAsync(Sources.Pixiv, "[...document.querySelectorAll('.md-dim')].map((a) => a.getAttribute('href')).join()"));

            using var stream = typeof(SiteItem).Assembly.GetManifestResourceStream("MediaShelf.create-overlay.js")!;
            var script = await new StreamReader(stream).ReadToEndAsync();
            await collect.RunAsync(Sources.Pixiv, "((location) => {" + script + "\n})({ hostname: 'civitai.com', href: 'https://civitai.com/images' })");
            Assert.Equal("\"/images/1\"", await collect.RunAsync(Sources.Pixiv, "(window.__mediaShelfSite.state({ 'i:1': { s: 'saved' }, 'i:2': { s: 'busy', p: 5 } }), "
                + "[...document.querySelectorAll('[data-ms-have]')].map((a) => a.getAttribute('href')).join())"));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>YouTube の一覧でも、保存済みの動画の絵は灰色で薄くする（2026-12-19）。絵は取りに行かせず、手元で作る。</summary>
    [Fact]
    public void SavedVideos_AreGray_OnTheYouTubeScreen() => UiThread.Run(async () =>
    {
        var proxy = System.Net.WebRequest.DefaultWebProxy;
        System.Net.WebRequest.DefaultWebProxy = new System.Net.WebProxy("http://127.0.0.1:9"); // 外へ出さない
        var collect = Open();
        try
        {
            var panel = new PlaylistPanel(collect.Store, collect.Downloads, _temp.Combine("youtube"), _ => { });
            await panel.WhenRead;
            panel.VideoTiles.ItemsSource = new[]
            {
                new PlaylistPanel.VideoRow("a", "架空の動画（未保存）", "未保存", "#636366", "", [], CanSave: true, DurationText: "3:21"),
                new PlaylistPanel.VideoRow("b", "架空の動画（保存済み）", "✓ 保存済み", "#1F7A3A", "", [], CanSave: false, DurationText: "3:21", CanRedownload: true, IsSaved: true),
            };
            UiThread.Layout(panel, 1000, 500);
            var images = Images(panel.VideoTiles).Where(i => i.Name == "Thumb").ToList();
            Assert.Equal([1, 0.35], images.Select(i => i.Opacity));
            var pixels = Enumerable.Repeat(new byte[] { 40, 90, 220, 255 }, 64).SelectMany(x => x).ToArray();
            foreach (var image in images)
            {
                image.Source = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 32);
                image.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            }
            Assert.Equal([System.Windows.Media.PixelFormats.Bgra32, System.Windows.Media.PixelFormats.Gray8],
                images.Select(i => ((System.Windows.Media.Imaging.BitmapSource)i.Source).Format));
            UiThread.Layout(panel, 1000, 500);
            var shot = new System.Windows.Media.Imaging.RenderTargetBitmap(1000, 500, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
            shot.Render(panel);
            var png = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", "site-youtube.png");
            Directory.CreateDirectory(Path.GetDirectoryName(png)!);
            using var file = File.Create(png);
            new System.Windows.Media.Imaging.PngBitmapEncoder { Frames = { System.Windows.Media.Imaging.BitmapFrame.Create(shot) } }.Save(file);
        }
        finally
        {
            await collect.CloseAsync();
            System.Net.WebRequest.DefaultWebProxy = proxy;
        }
    });

    private static IEnumerable<Image> Images(DependencyObject from)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(from); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(from, i);
            if (child is Image image)
                yield return image;
            foreach (var inner in Images(child))
                yield return inner;
        }
    }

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

    /// <summary>作品を開くと、帯のボタンは「最高画質で保存」になる。押すと予約し、もう一度押すと取りやめる。「確認済みにする」は出さない。</summary>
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
            Assert.Equal(Visibility.Collapsed, bar.ConfirmButton.Visibility);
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
            await CollectWindow.WaitAsync(() => bar.ConfirmButton.Visibility == Visibility.Visible, "一覧に戻る");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// 作者の作品を全部集めるスクリプト: hitomi.la のページ番号の並びには今のページの印がないので、URL の ?page= から次のページを見つける
    /// （2026-12-22 まで 1 ページ目の 25 件で止まっていた）。最後のページでは止まる。
    /// 一括の見えないブラウザは架空のページにつながらないので、サイトの画面のブラウザで同じスクリプトを動かす。
    /// </summary>
    [Fact]
    public void BulkScript_FindsTheNextPage_OnHitomi() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイト");
            var script = BulkCollect.CollectScript(SitePage.HostPattern(Sources.Hitomi), SitePage.ItemPattern(Sources.Hitomi));
            async Task<(int Items, string? Next)> ReadAsync(string url)
            {
                Assert.True(collect.View.OpenTyped(url));
                await CollectWindow.WaitAsync(() => collect.Opened(Sources.Hitomi).Contains("https://" + url), url);
                for (var i = 0; ; i++)
                {
                    using var json = JsonDocument.Parse(await collect.RunAsync(Sources.Hitomi, script));
                    var root = json.RootElement;
                    var items = root.ValueKind == JsonValueKind.Object ? root.GetProperty("items").GetArrayLength() : 0;
                    if (items == 25 && (root.GetProperty("next").ValueKind != JsonValueKind.Null || i >= 10) || i >= 60)
                        return (items, root.GetProperty("next").GetString());
                    await Task.Delay(100);
                }
            }

            Assert.Equal((25, "https://hitomi.la/artist/fictional-japanese.html?page=2"), await ReadAsync("hitomi.la/artist/fictional-japanese.html"));
            Assert.Equal((25, "https://hitomi.la/artist/fictional-japanese.html?page=3"), await ReadAsync("hitomi.la/artist/fictional-japanese.html?page=2"));
            Assert.Equal((25, null), await ReadAsync("hitomi.la/artist/fictional-japanese.html?page=3"));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>URL の欄: 対応サイトの URL はそのサイト、ほかの URL は今のサイトの画面で開き、言葉は今のサイトの中の検索。X の投稿の URL は保存を予約する。</summary>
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

            collect.View.SelectTab("ASMR Online");
            Assert.False(collect.View.OpenTyped("架空の言葉")); // 検索のページの形が分からないサイト: 何も開かず、下の帯で知らせる
            Assert.Contains("ASMR Online の中は", collect.Shell.StatusText);
            Assert.Equal(["ASMR Online"], collect.ShownPages);

            Assert.True(collect.View.OpenTyped("https://x.com/fictional/status/1000000000000000001\nhttps://x.com/fictional/status/1000000000000000002"));
            Assert.Equal(["X"], collect.ShownPages);
            Assert.Equal(["1000000000000000001", "1000000000000000002"], collect.Downloads.Jobs.Select(j => j.Id).Order());

            Assert.True(collect.View.OpenTyped("https://example.com/watch/1")); // 2026-12-30: 対応していないサイトも、今の画面で開ける
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.X).Contains("https://example.com/watch/1"), "ほかのサイトのページ");
            Assert.Equal(["X"], collect.ShownPages);
            collect.View.SelectTab("YouTube");
            Assert.False(collect.View.OpenTyped("https://example.com/watch/2")); // ページを出す画面でなければ、開けない
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    // ───────────── 作品を並べる（2026-12-17） ─────────────

    private static SitePage Page(CollectWindow collect, string name) => (SitePage)collect.Created[name];

    private static BrowserFrame Frame(CollectWindow collect, string source) => (BrowserFrame)collect.Browsers.Single(b => b.Page == source).Browser.Parent;

    /// <summary>サイトのページの代わりに作品が並ぶ。押すと保存、もう一度で取りやめ。作品のページではサイトのページを出し、戻ると並びに戻る。</summary>
    [Fact]
    public void Works_AreListedInsteadOfThePage_AndPressedToSave() => UiThread.Run(async () =>
    {
        var collect = Open(store => store.MarkReviewed(Sources.Rule34Video, VideoIds(1).Take(4).Select(id => (id, (string?)null, (string?)null))));
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 20件", "一覧");
            var page = Page(collect, "Rule34Video");
            var items = page.ItemsView!;
            Assert.True(page.ShowsItems);
            Assert.True(Frame(collect, Sources.Rule34Video).IsAside); // ページは画面の外で動いている
            Assert.Equal(VideoIds(1).Skip(4), items.Tiles.Select(t => t.Item.Id)); // ページの並びの順。もう見たものは出さない
            Assert.Equal((4, "架空の動画 1005"), (items.HiddenCount, items.Tiles[0].Item.Name));
            Assert.Equal("https://example.invalid/contents/1006.jpg", items.Tiles[1].Item.Thumb); // まだ読み込まれていない絵
            Assert.Equal("https://example.invalid/get_file/1005_preview.mp4/", items.Tiles[0].Item.Preview);
            Assert.Equal("3:21", items.Tiles[0].Item.Time); // 再生時間を絵に重ねる

            var tile = items.Tiles[0];
            tile.Press(new Point(100, 100));
            tile.Press(new Point(100, 100)); // ダブルクリック
            await CollectWindow.WaitAsync(() => collect.Downloads.Jobs.Count > 0, "保存の予約"); // もう持っていないか、裏で見てから
            var job = Assert.Single(collect.Downloads.Jobs);
            Assert.Equal(("1005", DownloadState.Waiting), (job.Id, job.State));
            Assert.Equal("待機中", tile.Item.StatusText);
            Assert.Contains(tile, items.Tiles);
            await Task.Delay(900);
            tile.Press(new Point(100, 100));
            Assert.Empty(collect.Downloads.Jobs);
            Assert.Contains(tile, items.Tiles); // 取りやめても、その場に残る

            tile.Press(new Point(20, 20)); // 左上のボタン: 作品のページ
            await CollectWindow.WaitAsync(() => collect.Bar.ItemButton.Visibility == Visibility.Visible, "作品のページ");
            Assert.False(page.ShowsItems);
            Assert.False(Frame(collect, Sources.Rule34Video).IsAside);
            page.GoBack();
            await CollectWindow.WaitAsync(() => page.ShowsItems, "並びに戻る");
            Assert.Contains(tile, items.Tiles); // 同じページなので、並べ直さない
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>Pawchive の一覧に、投稿日と作者の名前を出す（2026-12-31 ユーザー希望）。日付はカードから、名前は作者の一覧の控えから。</summary>
    [Fact]
    public void Pawchive_ShowsTheDayAndTheAuthor() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("Pawchive");
            var page = Page(collect, "Pawchive");
            await CollectWindow.WaitAsync(() => page.ItemsView is { Tiles: { Count: 50 } tiles } && tiles[0].Item.Author is not null, "一覧と作者の名前");
            var items = page.ItemsView!.Tiles.Select(t => t.Item).ToList();
            Assert.Equal(("架空の作者 100", "2019/3/1"), (items[0].Author, items[0].PostedText));
            Assert.Equal(("架空の作者 149", "2019/3/22"), (items[49].Author, items[49].PostedText));
            Assert.Equal((null, "2019/3/3"), (items[2].Author, items[2].PostedText)); // 控えに載っていない作者は、日付だけ
            Assert.Contains("架空の作者 100", (string)page.ItemsView.Tiles[0].ToolTip, StringComparison.Ordinal);
            Assert.All(items, i => Assert.Null(i.Thumb)); // 架空のページの絵は data: なので渡らない。絵のない投稿に、隅の小さい印（patreon.png）を絵として出さない
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// Pawchive の「作者で調べる」「タイトルで調べる」（2026-12-31 ユーザー希望）。作者は、この PC の控えから候補を出して選ぶ（1 人だけなら、すぐその人のページ）。
    /// 題名は、サイトの投稿の検索を開く。URL の欄に言葉を入れたときも同じ。
    /// </summary>
    [Fact]
    public void Pawchive_FindsByAuthorOrByTitle() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("Pawchive");
            var page = Page(collect, "Pawchive");
            await CollectWindow.WaitAsync(() => page.ShowsItems, "最初のページ");
            async Task Find(string words, string button, Func<bool> done)
            {
                page.FindBox!.Text = words;
                await CollectWindow.PressAsync(((StackPanel)page.FindBox.Parent).Children.OfType<Chip>().Single(c => c.Text == button), button);
                await CollectWindow.WaitAsync(done, $"{button}：{words}");
            }

            await Find("架空の作者 101", "作者で調べる", () => page.Address == "https://pawchive.pw/patreon/user/101" && page.ShowsItems);

            // 何人もいれば、候補から選ぶ
            await Find("架空の作者 15", "作者で調べる", () => page.AuthorMenu is not null); // 見えない窓では、開いたままにはならない
            var choices = page.AuthorMenu!.Items.OfType<MenuItem>().ToList();
            Assert.Equal(["架空の作者 150", "架空の作者 151"], choices.Take(2).Select(c => (string)c.Header));
            Assert.Equal((11, "patreon", "サイトの作者の一覧で探す"), (choices.Count, choices[0].InputGestureText, (string)choices[^1].Header));
            choices[1].RaiseEvent(new System.Windows.RoutedEventArgs(MenuItem.ClickEvent));
            page.AuthorMenu.IsOpen = false;
            await CollectWindow.WaitAsync(() => page.Address == "https://pawchive.pw/patreon/user/151" && page.ShowsItems, "選んだ作者のページ");

            await Find("夏の 本", "タイトルで調べる", () => page.Address == "https://pawchive.pw/posts?q=" + Uri.EscapeDataString("夏の 本") && page.ShowsItems);
            Assert.True(collect.View.OpenTyped("冬の本"));
            await CollectWindow.WaitAsync(() => page.Address == "https://pawchive.pw/posts?q=" + Uri.EscapeDataString("冬の本"), "URL の欄の言葉");

            // 作品のページでも、欄はそのまま使える
            Assert.True(page.FindBox!.IsVisible);
            page.Open("https://pawchive.pw/patreon/user/101/post/700101");
            await CollectWindow.WaitAsync(() => page.Address.Contains("/post/", StringComparison.Ordinal) && !page.ShowsItems, "作品のページ");
            Assert.True(page.FindBox.IsVisible);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>Pawchive の人気の投稿は、サイトと同じように、前の日・前の月などへ送れる。</summary>
    [Fact]
    public void Pawchive_StepsThroughTheDays() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("Pawchive");
            var page = Page(collect, "Pawchive");
            string Names() => string.Join(' ', page.Steps.Select(s => s.Name + (s.Url is null ? "×" : "")));
            async Task Press(string name, string address)
            {
                await CollectWindow.PressAsync(page.FilterButtons.OfType<Chip>().Single(c => c.Text == name), name);
                await CollectWindow.WaitAsync(() => page.Address == "https://pawchive.pw/posts/popular" + address && page.ShowsItems, name);
            }
            await CollectWindow.WaitAsync(() => page.ShowsItems && Names() == "前の日 前の週 前の月", "最初のページ");
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            string Month(DateOnly day) => $"?date={day:yyyy-MM-dd}&period=month";
            await Press("前の月", Month(today.AddMonths(-1)));

            // ページにサイト自身のリンクが出たら、その日（この架空のサイトは、月の 1 日）へ送る
            var first = new DateOnly(today.AddMonths(-1).Year, today.AddMonths(-1).Month, 1);
            await CollectWindow.WaitAsync(() => page.Steps is [{ Url: { } back }, { Url: { } next }] && back.EndsWith(Month(first.AddMonths(-1)), StringComparison.Ordinal) && next.EndsWith(Month(first.AddMonths(1)), StringComparison.Ordinal), "サイトのリンク");
            Assert.Equal("前の月 次の月", Names());
            Assert.Contains(page.FilterButtons.OfType<TextBlock>(), t => t.Text.Contains(today.AddMonths(-1).ToString("M/d", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)); // 見ている日
            await Press("前の月", Month(first.AddMonths(-1)));
            await Press("次の月", Month(first));

            // 期間を替えても、見ている日はそのまま。最初のページにするときは、日付を外す
            page.PickFilter(SiteFilters.Sort, "day");
            await CollectWindow.WaitAsync(() => page.Address.EndsWith($"?date={first:yyyy-MM-dd}&period=day", StringComparison.Ordinal) && Names() == "前の日 次の日", "同じ日の 1 日分");
            page.KeepFilters();
            Assert.Equal("https://pawchive.pw/posts/popular?period=day", collect.Store.GetSetting(SettingKeys.SiteHome(Sources.Pawchive)));
            page.GoHome();
            await CollectWindow.WaitAsync(() => page.Address.EndsWith("?period=day", StringComparison.Ordinal) && Names() == "前の日 次の日×", "いちばん新しい日");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>並びの上の絞り込みで条件を変えると、その一覧を開く。「いつもこの条件で開く」で、最初に開くページも変わる。</summary>
    [Fact]
    public void Filters_OpenTheListWithThatCondition_AndCanBecomeTheStart() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            collect.View.SelectTab("hitomi.la");
            var page = Page(collect, "hitomi.la");
            string Value(string key) => page.Filters.FirstOrDefault(f => f.Key == key)?.Value ?? "?";
            await CollectWindow.WaitAsync(() => page.ShowsItems && Value(SiteFilters.Sort) == "today", "最初のページ");
            Assert.Equal("japanese", Value(SiteFilters.Language));
            page.PickFilter(SiteFilters.Sort, "week");
            await CollectWindow.WaitAsync(() => page.Address == "https://hitomi.la/popular/week-japanese.html" && Value(SiteFilters.Sort) == "week", "今週の人気");
            page.PickFilter(SiteFilters.Language, "all");
            await CollectWindow.WaitAsync(() => page.Address == "https://hitomi.la/popular/week-all.html" && page.ShowsItems, "すべての言語");
            Assert.Equal("all", collect.Store.GetSetting(SettingKeys.HitomiLanguage));

            page.KeepFilters();
            page.PickFilter(SiteFilters.Kind, "manga");
            await CollectWindow.WaitAsync(() => page.Address == "https://hitomi.la/type/popular/week/manga-all.html", "漫画だけ");
            page.GoHome();
            await CollectWindow.WaitAsync(() => page.Address == "https://hitomi.la/popular/week-all.html", "決めた最初のページ");
            page.KeepFilters(); // もう一度で、はじめの条件に戻す
            Assert.Null(collect.Store.GetSetting(SettingKeys.SiteHome(Sources.Hitomi)));

            // 作品のページの「全部保存」は、選んでいる言語の作者のページから。作者のページでは、見えているとおり
            const string all = "https://hitomi.la/artist/fictional-all.html", japanese = "https://hitomi.la/artist/fictional-japanese.html";
            page.Navigate("https://hitomi.la/galleries/1.html");
            await CollectWindow.WaitAsync(() => page.Address.Contains("galleries") && page.Filters.Count == 0, "作品のページ");
            Assert.Equal(all, page.BulkUrl(all));
            collect.Store.SetSetting(SettingKeys.HitomiLanguage, null);
            Assert.Equal((japanese, japanese), (page.BulkUrl(all), page.BulkUrl(japanese)));
            page.Navigate(all);
            await CollectWindow.WaitAsync(() => page.Address == all, "作者のページ");
            Assert.Equal(all, page.BulkUrl(all));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>「続きを読む」は、確認済みにせずに次のページを足す。「確認済みにする」で、足した分も全部確認済みにする。</summary>
    [Fact]
    public void ReadingOn_AddsTheNextPage_AndFinishingConfirmsThemAll() => UiThread.Run(async () =>
    {
        var collect = Open();
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧");
            var items = Page(collect, "Rule34Video").ItemsView!;
            await CollectWindow.PressAsync(items.MoreButton, "続きを読む");
            await CollectWindow.WaitAsync(() => items.Tiles.Count == 48, "2 ページ目を足す");
            Assert.Equal(VideoIds(1).Concat(VideoIds(2)), items.Tiles.Select(t => t.Item.Id));
            Assert.Equal(0, Reviewed(collect, Sources.Rule34Video, VideoIds(1)));
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 48件", "帯の数");

            await CollectWindow.PressAsync(collect.Bar.ConfirmButton, "確認済みにする");
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認なし", "確認済み");
            await CollectWindow.PressAsync(items.MoreButton, "続きを読む"); // 確認済みにしたあとも、続きを足せる
            await CollectWindow.WaitAsync(() => items.Tiles.Count == 72 && items.Tiles[48].Item.Id == "3001" && Count(collect) == "未確認 24件", "3 ページ目");
            Assert.Equal(48, Reviewed(collect, Sources.Rule34Video, VideoIds(1).Concat(VideoIds(2))));
            Assert.Equal(0, Reviewed(collect, Sources.Rule34Video, VideoIds(3)));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>「サイトのページ」にすると、これまでどおりページを見せる（サイトごとに覚える）。</summary>
    [Fact]
    public void ThePlainPage_CanBeShownInstead_PerSite() => UiThread.Run(async () =>
    {
        var collect = Open(store => store.SetSetting(SettingKeys.PlainSites, Sources.Rule34Video));
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧");
            var page = Page(collect, "Rule34Video");
            Assert.False(page.ShowsItems);
            Assert.False(Frame(collect, Sources.Rule34Video).IsAside);
            page.IsPlain = false;
            Assert.True(page.ShowsItems);
            Assert.Equal(24, page.ItemsView!.Tiles.Count);
            Assert.Null(collect.Store.GetSetting(SettingKeys.PlainSites));

            collect.View.SelectTab("Pawchive");
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 50件", "Pawchive");
            Assert.Equal(50, Page(collect, "Pawchive").ItemsView!.Tiles.Count);
            collect.View.SelectTab("X");
            Assert.Null(Page(collect, "X").ItemsView); // ほかのサイトは、ページのまま
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>動画などを重ねたら、ブラウザは隠れる（別の窓なので、そのままだと重ねたものの上に描かれる）。一部に重ねるときは、大きさを変えずに、その場所だけ穴を開ける。</summary>
    [Fact]
    public void TheBrowser_MakesRoom_ForWhatIsShownOverIt() => UiThread.Run(async () =>
    {
        var collect = Open(store => store.SetSetting(SettingKeys.PlainSites, Sources.Rule34Video));
        try
        {
            collect.View.Show(ShellViewModel.SitesLabel);
            await CollectWindow.WaitAsync(() => Count(collect) == "未確認 24件", "一覧");
            var browser = collect.Browsers.Single(b => b.Page == Sources.Rule34Video).Browser;
            Assert.True(browser.IsVisible);
            BrowserFrame.SetIsCovered(collect.Host, true);
            Assert.False(browser.IsVisible);
            Assert.True(Page(collect, "Rule34Video").IsVisible); // 画面そのものは切り替えない（戻り先・並びを忘れないように）
            BrowserFrame.SetIsCovered(collect.Host, false);
            Assert.True(browser.IsVisible);

            collect.Host.UpdateLayout();
            var (width, height) = (browser.ActualWidth, browser.ActualHeight);
            var frame = (BrowserFrame)VisualTreeHelper.GetParent(browser);
            var panel = new Border { Width = 200, Height = 90, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 20, 40) };
            ((Grid)collect.Host.Parent).Children.Add(panel);
            BrowserFrame.SetCovers(collect.Host, [panel]);
            foreach (var tall in new[] { 90, 300, 60 }) // 行が増えても減っても、ページの大きさは変えない
            {
                panel.Height = tall;
                ((Grid)collect.Host.Parent).UpdateLayout();
                Assert.Equal((width, height), (browser.ActualWidth, browser.ActualHeight));
                var scale = VisualTreeHelper.GetDpi(frame).DpiScaleY;
                Assert.Equal(tall * scale, Assert.Single(frame.Holes).Height, 1.0);
                var at = panel.TranslatePoint(new Point(100, tall / 2.0), frame);
                Assert.False(IsPage(at));
                Assert.True(IsPage(new Point(at.X - 150, at.Y)));
            }
            panel.Visibility = Visibility.Collapsed;
            ((Grid)collect.Host.Parent).UpdateLayout();
            Assert.Empty(frame.Holes);
            Assert.Equal(0, GetWindowRgn(browser.Handle, CreateRectRgn(0, 0, 0, 0))); // 切り抜きなし

            // その場所に、ブラウザの窓が残っているか
            bool IsPage(Point point)
            {
                var (scale, region) = (VisualTreeHelper.GetDpi(frame).DpiScaleX, CreateRectRgn(0, 0, 0, 0));
                Assert.NotEqual(0, GetWindowRgn(browser.Handle, region));
                return PtInRegion(region, (int)(point.X * scale), (int)(point.Y * scale));
            }
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowRgn(nint window, nint region);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool PtInRegion(nint region, int x, int y);
}
