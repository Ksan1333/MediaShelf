using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 集めるの画面は、前は作ると（作者別を開いたときも）
/// 7 つのサイトのブラウザを全部起動していた。今はその画面が見えたときに起動する。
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

            // ダウンロードの欄を出しても、最後に見ていたサイトのまま（ほかのブラウザは起動しない）
            collect.View.Show("ダウンロード");
            Assert.Equal(["hitomi.la"], collect.ShownPages);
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
    public void PageOpenedFromAuthors_OpensThatPage_EvenBeforeTheBrowserStarts() => UiThread.Run(async () =>
    {
        var collect = CollectWindow.Open(_temp, shown: true);
        try
        {
            collect.View.Show("サイト");
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のサイトのページ");

            collect.View.OpenFromCreators(collect.Shell, "https://www.pixiv.net/users/1"); // 対応サイトはそのサイトの画面
            await CollectWindow.WaitAsync(() => collect.Opened(Sources.Pixiv).Count > 0, "pixiv のページ");
            await Task.Delay(500);
            Assert.Equal(["https://www.pixiv.net/users/1"], collect.Opened(Sources.Pixiv)); // トップページ（https://www.pixiv.net/）は開かない
            // ログインなどを入れた集めるのブラウザで開く（前の作りでは、起動する前に開くと既定の設定の別のブラウザになった）
            Assert.Equal(collect.Environment!.UserDataFolder, collect.Browsers.Single(b => b.Page == Sources.Pixiv).Browser.CoreWebView2.Environment.UserDataFolder);

            collect.View.OpenLogin("https://example.com/login"); // 設定の「YouTube にログイン」。サイトの帯には並ばない
            await CollectWindow.WaitAsync(() => collect.Opened(CollectWindow.Login).Count > 0, "ログインのページ");
            await Task.Delay(500);
            Assert.Equal(["https://example.com/login"], collect.Opened(CollectWindow.Login));
            Assert.Equal([Sources.Rule34Video, Sources.Pixiv, CollectWindow.Login], collect.Started);
            Assert.Equal(collect.Environment.UserDataFolder, collect.Browsers.Single(b => b.Page == CollectWindow.Login).Browser.CoreWebView2.Environment.UserDataFolder); // 保存のときに使うのと同じログイン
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
    /// サイトの画面では、窓の最上段に URL の欄を出し、パンくずの代わりに巡回の帯を出す。← → ⟳ は開いているページのもの（2026-12-16）。ページの履歴がなければ、← は来る前の画面へ。
    /// 新着の整理と、集めるの画面をほかの窓に出しているときは、ほかの画面と同じ形のまま。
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
            Assert.Equal((true, false, true), (shell.ShowSiteAddress, shell.ShowPlainCrumb, shell.ShowPlaceholderSearch));
            Assert.Contains(nameof(ShellViewModel.ShowSiteAddress), changed);
            Assert.Equal((true, false, false), (shell.CanPageBack, shell.CanPageForward, shell.CanPageReload)); // まだどのページも出していない。戻るは、来る前の画面へ
            collect.View.Show(ShellViewModel.SitesLabel);
            Assert.Equal((true, false, true), (shell.CanPageBack, shell.CanPageForward, shell.CanPageReload));

            shell.ShowNavPage("新着の整理");
            Assert.Equal((false, true), (shell.ShowSiteAddress, shell.ShowPlainCrumb));
            shell.ShowNavPage(ShellViewModel.SitesLabel);
            shell.PageBackCommand.Execute(null); // ページの履歴がなければ、来る前の画面へ戻る（2026-12-27 ユーザー指摘）
            Assert.Equal("新着の整理", shell.SelectedNav?.Label);
            shell.ShowNavPage(ShellViewModel.SitesLabel);
            shell.SiteBrowser = null;
            Assert.Equal((false, true), (shell.ShowSiteAddress, shell.ShowPlainCrumb));
        }
        finally
        {
            await collect.CloseAsync();
        }
    });
}
