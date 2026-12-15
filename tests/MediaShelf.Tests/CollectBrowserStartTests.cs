using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 集めるの画面は、前は作ると（作者別を開いたときも）
/// 7 つのサイトと「URL から保存」のブラウザを全部起動していた。今はその画面が見えたときに起動する。
/// 本物の集めるの画面を見えない窓（画面には出ない）に置き、この PC の WebView2 で確かめる。ブラウザのページの移動はすべて止める（外のサイトにはつながない）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class CollectBrowserStartTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>作者別だけを開いたとき（集めるの画面は作るが見えない）は、どのブラウザも起動しない。見えたら、出しているサイトのものだけを起動する。</summary>
    [Fact]
    public void Browsers_StartOnlyForThePagesShown() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false);
        try
        {
            await CollectWindow.WaitAsync(() => collect.Environment is not null, "ブラウザの準備");
            await Task.Delay(1000);
            Assert.Empty(collect.Started);
            Assert.Empty(collect.Navigations);
            Assert.Empty(collect.Browsers); // 画面もまだ作らない

            collect.Host.Visibility = Visibility.Visible; // 集めるの画面を開いた
            collect.View.Show("サイト");
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイトのページ");
            Assert.Equal([Sources.Rule34Video], collect.Started);

            collect.View.SelectTab("hitomi.la");
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Hitomi).Count > 0, "選んだサイトのページ");
            Assert.Equal([Sources.Rule34Video, Sources.Hitomi], collect.Started);
            Assert.Equal(["https://hitomi.la/popular/today-japanese.html"], collect.Opened(Sources.Hitomi));

            // 「ダウンロード」を見て「サイト」に戻ると、最後に見ていたサイト（前はいつも最初のサイトに戻っていた）
            collect.View.Show("ダウンロード");
            Assert.Equal(["ダウンロード"], collect.ShownPages);
            collect.View.Show("サイト");
            Assert.Equal(["hitomi.la"], collect.ShownPages);
            Assert.Equal([Sources.Rule34Video, Sources.Hitomi], collect.Started);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>集めるの画面を開いた状態でブラウザの準備ができたら、出しているサイトのものだけを起動する。</summary>
    [Fact]
    public void Browsers_StartTheSelectedPage_WhenShownFromTheStart() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true);
        try
        {
            collect.View.Show("サイト");
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイトのページ");
            await Task.Delay(1000);
            Assert.Equal([Sources.Rule34Video], collect.Started);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// 作者別から開いたページは、そのサイトのブラウザをまだ起動していなくても、トップページではなくそのページを開く。
    /// 前はブラウザを先に全部起動していたので、ほとんど起動済みだった。今は起動していないことが多い。
    /// </summary>
    [Fact]
    public void PageOpenedFromArtists_OpensThatPage_EvenBeforeTheBrowserStarts() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true);
        try
        {
            collect.View.Show("サイト");
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイトのページ");
            var openFromArtists = typeof(CollectView).GetMethod("OpenFromArtists", BindingFlags.NonPublic | BindingFlags.Instance)!;

            openFromArtists.Invoke(collect.View, ["https://www.pixiv.net/users/1"]); // 対応サイトはそのサイトの画面
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Pixiv).Count > 0, "pixiv のページ");
            await Task.Delay(500);
            Assert.Equal(["https://www.pixiv.net/users/1"], collect.Opened(Sources.Pixiv)); // トップページ（https://www.pixiv.net/）は開かない
            // ログインなどを入れた集めるのブラウザで開く（前の作りでは、起動する前に開くと既定の設定の別のブラウザになった）
            Assert.Equal(collect.Environment!.UserDataFolder, collect.Browsers.Single(b => b.Page == Sources.Pixiv).Browser.CoreWebView2.Environment.UserDataFolder);

            openFromArtists.Invoke(collect.View, ["https://example.com/watch/1"]); // ほかは「URL から保存」
            await CollectWindow.WaitAsync(() => collect.Opened(CollectWindow.Url).Count > 0, "URL から保存のページ");
            await Task.Delay(500);
            Assert.Equal(["https://example.com/watch/1"], collect.Opened(CollectWindow.Url)); // 最初の画面（説明のページ）は出さない
            Assert.Equal([Sources.Rule34Video, Sources.Pixiv, CollectWindow.Url], collect.Started);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// 2026-12-01 ユーザー「youtube-dl を更新するとクラッシュする気がする」: 2.23.0 の「yt-dlp を更新」は進み具合を裏のスレッドから下の帯に出し、
    /// 画面のスレッドでない所から変えてアプリが落ちた。下の帯は、裏から呼ばれても画面のスレッドで変える。
    /// </summary>
    [Fact]
    public void Status_FromABackgroundThread_IsShownWithoutCrashing() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false);
        try
        {
            // アプリの ShellView と同じく、知らせを受けたら画面のスレッドのものに触る（違うスレッドなら投げる）
            var wrongThread = false;
            collect.Shell.PropertyChanged += (_, _) => { if (!collect.View.Dispatcher.CheckAccess()) wrongThread = true; };
            var setStatus = typeof(CollectView).GetMethod("SetStatus", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await Task.Run(() => setStatus.Invoke(collect.View, ["yt-dlp：架空の進み具合"])); // 前はここで「別のスレッドに所有されている」
            for (var i = 0; i < 50 && collect.Shell.StatusText != "yt-dlp：架空の進み具合"; i++)
                await Task.Delay(20);
            Assert.Equal("yt-dlp：架空の進み具合", collect.Shell.StatusText);
            Assert.False(wrongThread, "下の帯を画面のスレッドでない所から変えた");
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// サイトの URL の欄は、窓の最上段（ほかの画面の検索欄の場所）に入れる（2026-12-16。前はサイトの画面の中に 1 段取っていた）。
    /// 集めるの画面をほかの窓へ移したら、移った先の窓に付いていく。
    /// </summary>
    [Fact]
    public void Address_FollowsTheWindowThatShowsTheSites() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false);
        try
        {
            var box = Assert.IsType<TextBox>(collect.AddressHost.Content);
            var second = new ContentControl();
            collect.View.PlaceAddress(second);
            Assert.Null(collect.AddressHost.Content);
            Assert.Same(box, second.Content);
            collect.View.PlaceAddress(null);
            Assert.Null(second.Content);
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>
    /// サイトの画面では、窓の最上段に URL の欄を出し、パンくずの代わりに巡回の帯を出す。← → ⟳ は開いているページのもの（2026-12-16）。
    /// ダウンロードの画面と、集めるの画面をほかの窓に出しているときは、ほかの画面と同じ形のまま。
    /// </summary>
    [Fact]
    public void Shell_ShowsTheAddressOnlyOnTheSitesPage() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false);
        try
        {
            var shell = collect.Shell;
            shell.ShowNavPage(ShellViewModel.SitesLabel);
            Assert.Equal((false, true, true), (shell.ShowSiteAddress, shell.ShowPlainCrumb, shell.ShowPlaceholderSearch)); // この窓には出していない

            var changed = new List<string?>();
            shell.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            shell.SiteBrowser = collect.View;
            Assert.Equal((true, false, false), (shell.ShowSiteAddress, shell.ShowPlainCrumb, shell.ShowPlaceholderSearch));
            Assert.Contains(nameof(ShellViewModel.ShowSiteAddress), changed);
            Assert.Equal((false, false, false), (shell.CanPageBack, shell.CanPageForward, shell.CanPageReload)); // まだどのページも出していない
            collect.View.Show(ShellViewModel.SitesLabel);
            Assert.Equal((false, false, true), (shell.CanPageBack, shell.CanPageForward, shell.CanPageReload));

            shell.ShowNavPage(ShellViewModel.DownloadsLabel);
            Assert.Equal((false, true), (shell.ShowSiteAddress, shell.ShowPlainCrumb));
            shell.ShowNavPage(ShellViewModel.SitesLabel);
            shell.SiteBrowser = null;
            Assert.Equal((false, true), (shell.ShowSiteAddress, shell.ShowPlainCrumb));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });

    /// <summary>ダウンロードの画面は、最大化しても横に伸びきらない（2026-12-15。1120 まで・中央）。ふつうの幅では、前と同じくいっぱいに使う。</summary>
    [Fact]
    public void Downloads_StayReadableWhenMaximized() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: false);
        try
        {
            collect.View.Show("ダウンロード");
            var page = collect.Created["ダウンロード"];
            ((Panel)page.Parent).Children.Remove(page);
            var window = new Grid { Children = { page } };
            var body = (FrameworkElement)page.FindName("Body");

            UiThread.Layout(window, 2290, 1200);
            Assert.Equal(1120, body.ActualWidth);
            Assert.Equal((2290 - 1120) / 2, body.TranslatePoint(new Point(), page).X, 0.6);

            UiThread.Layout(window, 994, 700);
            Assert.Equal(994 - 2 * 16, body.ActualWidth); // 左右の余白 16 のほかは、いっぱいに
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
