using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Downloads;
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
/// 本物の集めるの画面を、見えない窓（画面には出ない）に置いたもの。この PC の WebView2 で動かす。
/// ブラウザのページの移動は、ふだんはすべて止める。<see cref="Serve"/> を渡すと、架空のページ（FakeSites）を返す。どちらでも外のサイトにはつながない。
/// </summary>
internal sealed class CollectWindow
{
    /// <summary>WS_POPUP だけ（WS_VISIBLE を付けないので、窓は画面に出ない）。</summary>
    private const int Invisible = unchecked((int)0x80000000);

    /// <summary>YouTube のログインの画面の印（Started・Opened で使う）。</summary>
    public const string Login = "login";

    public required CollectView View { get; init; }

    public required ShellViewModel Shell { get; init; }

    /// <summary>集めるの DB（画面と同じファイル）。</summary>
    public required Store Store { get; init; }

    /// <summary>集めるの画面を置いたところ（アプリでは CollectHost）。</summary>
    public required Grid Host { get; init; }

    public required HwndSource Window { get; init; }

    /// <summary>URL の欄を置くところ（アプリでは窓の最上段の SiteAddressHost）。</summary>
    public ContentControl AddressHost { get; } = new();

    /// <summary>作った画面（2026-12-15 から、初めて見せるときに 1 つずつ作る）のうち、サイトとログインのブラウザ。作った順。</summary>
    public List<(string Page, WebView2 Browser)> Browsers { get; } = [];

    /// <summary>ブラウザが開こうとしたページ。</summary>
    public List<(string Page, string Url)> Navigations { get; } = [];

    public CoreWebView2Environment? Environment => Private<CoreWebView2Environment?>("environment");

    public DownloadService Downloads => Private<DownloadService>("downloads");

    public Dictionary<string, FrameworkElement> Created => Private<Dictionary<string, FrameworkElement>>("created");

    public RouteBar Bar => ((Grid)View.Content).Children.OfType<RouteBar>().Single();

    /// <summary>ブラウザを起動した画面。</summary>
    public List<string> Started => [.. Browsers.Where(b => b.Browser.CoreWebView2 is not null).Select(b => b.Page)];

    public List<string> Opened(string page) => [.. Navigations.Where(n => n.Page == page).Select(n => n.Url)];

    /// <summary>見えている画面の名前（いつも 1 つ）。</summary>
    public List<string> ShownPages => [.. Created.Where(p => p.Value.Visibility == Visibility.Visible).Select(p => p.Key)];

    private T Private<T>(string field) => (T)typeof(CollectView).GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(View)!;

    /// <param name="prepare">画面を作る前に、集めるの DB に入れておくもの。</param>
    /// <param name="serve">ページの移動を止めずに、架空のページを返す（提供元 → HTML。null なら空のページ）。</param>
    /// <param name="width">窓の幅（狭いと、サイトの帯は一部を省く）。</param>
    public static CollectWindow Open(TempDirectory temp, bool shown, Action<Store>? prepare = null, Func<string, string?>? serve = null, int width = 1000)
    {
        var data = temp.Combine("data");
        Directory.CreateDirectory(data);
        var store = new Store(Path.Combine(data, CollectImport.FileName));
        CollectImport.MarkOwned(store); // MediaPick から引き継ぎ済み
        prepare?.Invoke(store);
        // YouTube のアイコンを置いておく（ないとインターネットへ取りに行く）
        var icons = Path.Combine(CollectView.CollectFolder(data), "icons");
        Directory.CreateDirectory(icons);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgra32, null, new byte[4], 4)));
        using (var file = File.Create(Path.Combine(icons, Sources.YouTube + ".png")))
            encoder.Save(file);

        // Pawchive の作者の一覧の控え（ないとインターネットへ取りに行く）。patreon.102 は載っていない作者
        var cache = Path.Combine(CollectView.CollectFolder(data), "cache");
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "pawchive-creators.json"), "[" + string.Join(",", Enumerable.Range(100, 60).Where(n => n != 102)
            .Select(n => $$"""{"service":"patreon","id":"{{n}}","name":"架空の作者 {{n}}","public_id":"sample{{n}}"}""")) + "]");

        var database = new CatalogDatabase(temp.Combine("library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
        var shell = new ShellViewModel(library, new NullOpener(), new Dialogs(), dataDirectory: data);
        var view = new CollectView(shell, data);

        var host = new Grid { Visibility = shown ? Visibility.Visible : Visibility.Collapsed };
        host.Children.Add(view);
        var root = new Grid { Width = width, Height = 700 };
        root.Children.Add(host);
        var window = new HwndSource(new HwndSourceParameters("MediaShelf.Tests") { Width = width, Height = 700, WindowStyle = Invisible }) { RootVisual = root };
        var collect = new CollectWindow { View = view, Shell = shell, Store = store, Host = host, Window = window };
        view.PlaceAddress(collect.AddressHost);
        view.PageCreated += (_, made) =>
        {
            if (made is not (SitePage or LoginPage))
                return;
            var page = made is SitePage site ? site.Source : Login;
            var browser = (WebView2)made.GetType().GetField("view", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(made)!;
            collect.Browsers.Add((page, browser));
            browser.CoreWebView2InitializationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) return;
                var core = browser.CoreWebView2;
                core.NavigationStarting += (_, a) =>
                {
                    collect.Navigations.Add((page, a.Uri));
                    if (serve is null) a.Cancel = true; // 移動を記録して止める
                };
                if (serve is not null)
                {
                    core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
                    core.WebResourceRequested += (_, a) =>
                    {
                        // どの URL にも、この PC の中の架空のページだけを返す（外へは取りに行かない）
                        var html = a.ResourceContext == CoreWebView2WebResourceContext.Document ? serve(page) : null;
                        a.Response = core.Environment.CreateWebResourceResponse(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html ?? "")),
                            html is null ? 404 : 200, html is null ? "Not Found" : "OK", "Content-Type: text/html; charset=utf-8");
                    };
                }
            };
        };
        return collect;
    }

    public static async Task WaitAsync(Func<bool> done, string what)
    {
        for (var i = 0; i < 600 && !done(); i++)
            await Task.Delay(50);
        Assert.True(done(), $"{what}が 30 秒で始まらない");
    }

    /// <summary>帯のボタンが押せるようになるのを待って、押す。</summary>
    public static async Task PressAsync(ButtonBase button, string what)
    {
        await WaitAsync(() => button is { Visibility: Visibility.Visible, IsEnabled: true }, what);
        button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    }

    /// <summary>そのサイトのページの中で、スクリプトを動かして結果を読む（JSON）。</summary>
    public Task<string> RunAsync(string page, string script) => Browsers.Single(b => b.Page == page).Browser.CoreWebView2.ExecuteScriptAsync(script);

    /// <summary>ブラウザを閉じ、ブラウザのフォルダーを消せるようになるまで待つ。</summary>
    public async Task CloseAsync()
    {
        var exited = new TaskCompletionSource();
        var environment = Environment;
        var started = Started.Count > 0; // 閉じる前に見る（閉じたブラウザは読めない）
        if (environment is not null)
            environment.BrowserProcessExited += (_, _) => exited.TrySetResult();
        Host.Visibility = Visibility.Collapsed; // 先に隠す（隠れたときの処理が、閉じたブラウザを読まないように）
        foreach (var (_, browser) in Browsers)
            browser.Dispose();
        Window.Dispose();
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
