using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 集めるの画面は、前は作ると（作者別を開いたときも）
/// 7 つのサイトと「URL から保存」のブラウザを全部起動していた。今はその画面が見えたときに起動する。
/// 本物の集めるの画面を見えない窓（画面には出ない）に置き、この PC の WebView2 で確かめる。ブラウザのページの移動はすべて止める（外のサイトにはつながない）。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class CollectBrowserStartTests : IDisposable
{
    /// <summary>WS_POPUP だけ（WS_VISIBLE を付けないので、窓は画面に出ない）。</summary>
    private const int Invisible = unchecked((int)0x80000000);

    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>作者別だけを開いたとき（集めるの画面は作るが見えない）は、どのブラウザも起動しない。見えたら、選んでいるタブのものだけを起動する。</summary>
    [Fact]
    public void Browsers_StartOnlyForThePagesShown() => UiThread.Run(async () =>
    {
        var collect = Open(shown: false);
        try
        {
            await WaitAsync(() => collect.Environment is not null, "ブラウザの準備");
            await Task.Delay(1000);
            Assert.Empty(collect.Started);
            Assert.Empty(collect.Navigations);
            Assert.Empty(collect.Browsers); // 画面もまだ作らない

            collect.Host.Visibility = Visibility.Visible; // 集めるの画面を開いた
            collect.View.Show("サイト");
            await WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のタブのページ");
            Assert.Equal([Sources.Rule34Video], collect.Started);

            collect.View.SelectTab("hitomi.la");
            await WaitAsync(() => collect.Opened(Sources.Hitomi).Count > 0, "選んだタブのページ");
            Assert.Equal([Sources.Rule34Video, Sources.Hitomi], collect.Started);
            Assert.Equal(["https://hitomi.la/popular/today-japanese.html"], collect.Opened(Sources.Hitomi));

            // 「ダウンロード」を見て「サイト」に戻ると、最後に見ていたタブ（前はいつも最初のタブに戻っていた）
            collect.View.Show("ダウンロード");
            Assert.Equal(["ダウンロード"], collect.ShownPages);
            collect.View.Show("サイト");
            Assert.Equal(["hitomi.la"], collect.ShownPages);
            Assert.Equal([Sources.Rule34Video, Sources.Hitomi], collect.Started);
        }
        finally
        {
            await CloseAsync(collect);
        }
    });

    /// <summary>集めるの画面を開いた状態でブラウザの準備ができたら、選んでいるタブのものだけを起動する。</summary>
    [Fact]
    public void Browsers_StartTheSelectedPage_WhenShownFromTheStart() => UiThread.Run(async () =>
    {
        var collect = Open(shown: true);
        try
        {
            collect.View.Show("サイト");
            await WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のタブのページ");
            await Task.Delay(1000);
            Assert.Equal([Sources.Rule34Video], collect.Started);
        }
        finally
        {
            await CloseAsync(collect);
        }
    });

    /// <summary>
    /// 作者別から開いたページは、そのサイトのブラウザをまだ起動していなくても、トップページではなくそのページを開く。
    /// 前はブラウザを先に全部起動していたので、ほとんど起動済みだった。今は起動していないことが多い。
    /// </summary>
    [Fact]
    public void PageOpenedFromArtists_OpensThatPage_EvenBeforeTheBrowserStarts() => UiThread.Run(async () =>
    {
        var collect = Open(shown: true);
        try
        {
            collect.View.Show("サイト");
            await WaitAsync(() => collect.Opened(Sources.Rule34Video).Count > 0, "最初のタブのページ");
            var openFromArtists = typeof(CollectView).GetMethod("OpenFromArtists", BindingFlags.NonPublic | BindingFlags.Instance)!;

            openFromArtists.Invoke(collect.View, ["https://www.pixiv.net/users/1"]); // 対応サイトはそのサイトの画面
            await WaitAsync(() => collect.Opened(Sources.Pixiv).Count > 0, "pixiv のページ");
            await Task.Delay(500);
            Assert.Equal(["https://www.pixiv.net/users/1"], collect.Opened(Sources.Pixiv)); // トップページ（https://www.pixiv.net/）は開かない
            // ログインなどを入れた集めるのブラウザで開く（前の作りでは、起動する前に開くと既定の設定の別のブラウザになった）
            Assert.Equal(collect.Environment!.UserDataFolder, collect.Browsers.Single(b => b.Page == Sources.Pixiv).Browser.CoreWebView2.Environment.UserDataFolder);

            openFromArtists.Invoke(collect.View, ["https://example.com/watch/1"]); // ほかは「URL から保存」
            await WaitAsync(() => collect.Opened(Url).Count > 0, "URL から保存のページ");
            await Task.Delay(500);
            Assert.Equal(["https://example.com/watch/1"], collect.Opened(Url)); // 最初の画面（説明のページ）は出さない
            Assert.Equal([Sources.Rule34Video, Sources.Pixiv, Url], collect.Started);
        }
        finally
        {
            await CloseAsync(collect);
        }
    });

    /// <summary>
    /// 2026-12-01 ユーザー「youtube-dl を更新するとクラッシュする気がする」: 2.23.0 の「yt-dlp を更新」は進み具合を裏のスレッドから下の帯に出し、
    /// 画面のスレッドでない所から変えてアプリが落ちた。下の帯は、裏から呼ばれても画面のスレッドで変える。
    /// </summary>
    [Fact]
    public void Status_FromABackgroundThread_IsShownWithoutCrashing() => UiThread.Run(async () =>
    {
        var collect = Open(shown: false);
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
            await CloseAsync(collect);
        }
    });

    /// <summary>「URL から保存」の画面の印（Started・Opened で使う）。</summary>
    private const string Url = "url";

    private sealed class Collect
    {
        public required CollectView View { get; init; }

        public required ShellViewModel Shell { get; init; }

        /// <summary>集めるの画面を置いたところ（アプリでは CollectHost）。</summary>
        public required Grid Host { get; init; }

        public required HwndSource Window { get; init; }

        /// <summary>作った画面（2026-12-15 から、初めて見せるときに 1 つずつ作る）のうち、サイトと「URL から保存」のブラウザ。作った順。</summary>
        public List<(string Page, WebView2 Browser)> Browsers { get; } = [];

        /// <summary>ブラウザが開こうとしたページ（移動はすべて止めている）。</summary>
        public List<(string Page, string Url)> Navigations { get; } = [];

        public CoreWebView2Environment? Environment =>
            (CoreWebView2Environment?)typeof(CollectView).GetField("environment", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(View);

        /// <summary>ブラウザを起動した画面。</summary>
        public List<string> Started => [.. Browsers.Where(b => b.Browser.CoreWebView2 is not null).Select(b => b.Page)];

        public List<string> Opened(string page) => [.. Navigations.Where(n => n.Page == page).Select(n => n.Url)];

        /// <summary>見えている画面の名前（いつも 1 つ）。</summary>
        public List<string> ShownPages =>
            [.. ((Dictionary<string, FrameworkElement>)typeof(CollectView).GetField("created", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(View)!)
                .Where(p => p.Value.Visibility == Visibility.Visible).Select(p => p.Key)];
    }

    /// <summary>
    /// サイトのタブは、画面の名前のパンくずの段へ入れる（2026-12-15: 上に 4 段・約 200px あったので 1 段減らした）。
    /// 集めるの画面をほかの窓へ移したら、移った先の段に付いていく。
    /// </summary>
    [Fact]
    public void SiteTabs_FollowTheWindowThatShowsThem() => UiThread.Run(async () =>
    {
        var collect = Open(shown: false);
        try
        {
            static bool HasTabs(ContentControl host) => host.Content is ScrollViewer { Content: StackPanel { Children.Count: > 5 } };
            var (first, second) = (new ContentControl(), new ContentControl());
            Assert.Single(((Grid)collect.View.Content).Children.OfType<ScrollViewer>()); // 置き場所を渡すまでは、画面のいちばん上

            collect.View.PlaceTabs(first);
            Assert.True(HasTabs(first));
            Assert.Empty(((Grid)collect.View.Content).Children.OfType<ScrollViewer>());

            collect.View.PlaceTabs(second);
            Assert.Null(first.Content);
            Assert.True(HasTabs(second));

            collect.View.PlaceTabs(null);
            Assert.Null(second.Content);
            Assert.Single(((Grid)collect.View.Content).Children.OfType<ScrollViewer>());
        }
        finally
        {
            await CloseAsync(collect);
        }
    });

    /// <summary>ダウンロードの画面は、最大化しても横に伸びきらない（2026-12-15。1120 まで・中央）。ふつうの幅では、前と同じくいっぱいに使う。</summary>
    [Fact]
    public void Downloads_StayReadableWhenMaximized() => UiThread.Run(async () =>
    {
        var collect = Open(shown: false);
        try
        {
            collect.View.Show("ダウンロード");
            var page = ((Dictionary<string, FrameworkElement>)typeof(CollectView).GetField("created", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(collect.View)!)
                ["ダウンロード"];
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
            await CloseAsync(collect);
        }
    });

    private Collect Open(bool shown)
    {
        var data = _temp.Combine("data");
        Directory.CreateDirectory(data);
        CollectImport.MarkOwned(new Store(Path.Combine(data, CollectImport.FileName))); // MediaPick から引き継ぎ済み
        // YouTube のタブのアイコンを置いておく（ないとインターネットへ取りに行く）
        var icons = Path.Combine(CollectView.CollectFolder(data), "icons");
        Directory.CreateDirectory(icons);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4)));
        using (var file = File.Create(Path.Combine(icons, Sources.YouTube + ".png")))
            encoder.Save(file);

        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new NullOpener(), new Dialogs(), dataDirectory: data);
        var view = new CollectView(shell, data);

        var host = new Grid { Visibility = shown ? Visibility.Visible : Visibility.Collapsed };
        host.Children.Add(view);
        var root = new Grid { Width = 1000, Height = 700 };
        root.Children.Add(host);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = 1000, Height = 700, WindowStyle = Invisible }) { RootVisual = root };
        var collect = new Collect { View = view, Shell = shell, Host = host, Window = window };
        view.PageCreated += (_, made) =>
        {
            if (made is not (SitePage or UrlPage))
                return;
            var page = made is SitePage site ? site.Source : Url;
            var browser = (WebView2)made.GetType().GetField("view", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(made)!;
            collect.Browsers.Add((page, browser));
            // 起動したら、ページの移動を記録して止める（外のサイトにはつながない）
            browser.CoreWebView2InitializationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) return;
                browser.CoreWebView2.NavigationStarting += (_, a) =>
                {
                    collect.Navigations.Add((page, a.Uri));
                    a.Cancel = true;
                };
            };
        };
        return collect;
    }

    private static async Task WaitAsync(Func<bool> done, string what)
    {
        for (var i = 0; i < 300 && !done(); i++)
            await Task.Delay(100);
        Assert.True(done(), $"{what}が 30 秒で始まらない");
    }

    /// <summary>ブラウザを閉じ、ブラウザのフォルダーを消せるようになるまで待つ。</summary>
    private static async Task CloseAsync(Collect collect)
    {
        var exited = new TaskCompletionSource();
        var environment = collect.Environment;
        var started = collect.Started.Count > 0; // 閉じる前に見る（閉じたブラウザは読めない）
        if (environment is not null)
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
        collect.Host.Visibility = Visibility.Collapsed; // 先に隠す（隠れたときの処理が、閉じたブラウザを読まないように）
        foreach (var (_, browser) in collect.Browsers)
            browser.Dispose();
        collect.Window.Dispose();
        if (environment is not null && started)
            await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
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

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }
}
