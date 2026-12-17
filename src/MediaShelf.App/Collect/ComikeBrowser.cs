using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>ページに出ているサークルカット 1 枚。</summary>
/// <param name="CircleId">そのカットの枠にあるサークルのページへのリンクの番号（なければ null）。</param>
/// <param name="Text">そのカットの枠の文字（場所・サークル名）。</param>
public sealed record ComikePageCut(long? CircleId, string Text, BitmapSource Image);

/// <summary>
/// コミケモードの「サイト」：公式の Web カタログ・コミケラボ・pixiv・X・DLsite・FANZA などを、アプリの中で開く。
/// ログインは「集める」のサイトと同じものを使う（同じプロフィール）。
/// サークルカットは、公式の Web カタログの利用規約が「Web ブラウザ以外のプログラムから」のアクセスと、サーバーに負荷をかけることを禁じているので、
/// 自動では取りに行かない。利用者が自分でログインしてこの画面で開いたページに、今出ている絵だけを、ボタンを押したときに保存する（もう一度取りにも行かない）。
/// </summary>
public sealed partial class ComikeBrowser : UserControl
{
    /// <summary>ページが自分で移ってよい別のサイト（ログインの画面など）。ほかは、利用者が押したときだけ。</summary>
    static readonly string[] OwnSites = ["circle.ms", "comicmarket-labo.com", "pixiv.net", "x.com", "twitter.com", "dlsite.com", "dmm.co.jp", "dmm.com"];

    readonly WebView2 view = new();
    readonly Action<string> status;
    readonly Func<Task<CoreWebView2Environment?>> environment;
    string? pending;
    bool starting;

    /// <param name="environment">「集める」のブラウザの環境（ログインを一緒に使う。起動できないときは null）。</param>
    public ComikeBrowser(Action<string> status, Func<Task<CoreWebView2Environment?>> environment)
    {
        this.status = status;
        this.environment = environment;
        var frame = new BrowserFrame(view);
        Content = frame;
        WebViewSleep.Attach(frame, view);
        IsVisibleChanged += (_, e) => { if (e.NewValue is true && pending is not null) _ = StartAsync(); };
    }

    /// <summary>開いているページ（まだなら、これから開くページ）。</summary>
    public string? Url => pending ?? (view.CoreWebView2?.Source is { } url && !url.StartsWith("about:", StringComparison.OrdinalIgnoreCase) ? url : null);

    public bool CanGoBack => view.CoreWebView2?.CanGoBack == true;

    public bool CanGoForward => view.CoreWebView2?.CanGoForward == true;

    public bool IsLoading { get; private set; }

    /// <summary>ページ・読み込みの状態・戻れるかが変わった。</summary>
    public event Action? PageChanged;

    /// <summary>ページの絵を右クリックして「サークルカットにする」を選んだ。</summary>
    public event Action<BitmapSource>? ImagePicked;

    /// <summary>ページを開く。見えていない・まだ起動していないときは、見えたときに開く。</summary>
    public void Open(string url)
    {
        if (!WebUrl.IsValidUrl(url, out var valid))
            return;
        if (view.CoreWebView2 is { } core && IsVisible)
        {
            pending = null;
            core.Navigate(valid);
            return;
        }
        pending = valid;
        PageChanged?.Invoke();
        if (IsVisible)
            _ = StartAsync();
    }

    public void GoBack()
    {
        if (CanGoBack)
            view.CoreWebView2.GoBack();
    }

    public void GoForward()
    {
        if (CanGoForward)
            view.CoreWebView2.GoForward();
    }

    public void Reload() => view.CoreWebView2?.Reload();

    /// <summary>ブラウザを起動して（初めて見えたときだけ）、開くページへ移る。</summary>
    async Task StartAsync()
    {
        if (starting)
            return;
        starting = true;
        try
        {
            if (view.CoreWebView2 is null)
            {
                SetLoading(true);
                if (await environment() is not { } env)
                {
                    SetLoading(false);
                    return; // 起動できない理由は、環境を作る側が出している
                }
                await AttachAsync(env);
            }
            if (pending is { } url)
            {
                pending = null;
                view.CoreWebView2!.Navigate(url);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            SetLoading(false);
            status("ページを開くブラウザ（WebView2）を起動できません：" + ex.Message);
        }
        finally { starting = false; }
    }

    internal async Task AttachAsync(CoreWebView2Environment env)
    {
        await view.EnsureCoreWebView2Async(env);
        var core = view.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        await core.AddScriptToExecuteOnDocumentCreatedAsync(MediaPause.Script);
        ExternalLaunch.OnlyWhenClicked(core);
        // 新しい窓で開くリンク（コミケラボから pixiv・X など）は、押したときだけ、この画面で開く
        core.NewWindowRequested += (_, a) =>
        {
            if (a.IsUserInitiated || WebUrl.IsSameSite(a.Uri, core.Source))
            {
                a.Handled = true;
                if (Uri.TryCreate(a.Uri, UriKind.Absolute, out var u) && u.Scheme is "https" or "http")
                    core.Navigate(a.Uri);
                return;
            }
            PopupSink.Swallow(core, a, this);
        };
        core.NavigationStarting += (_, a) =>
        {
            if (a.IsUserInitiated || a.IsRedirected || core.Source.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
                || a.Uri.StartsWith("about:", StringComparison.OrdinalIgnoreCase) || WebUrl.IsSameSite(a.Uri, core.Source) || IsOwnSite(a.Uri))
            {
                SetLoading(true);
                return;
            }
            a.Cancel = true;
            status("押していない別のサイトへの移動を止めました。");
        };
        core.NavigationCompleted += (_, a) =>
        {
            SetLoading(false);
            if (!a.IsSuccess && a.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled)
                status("ページを読み込めませんでした：" + a.WebErrorStatus);
        };
        core.SourceChanged += (_, _) => PageChanged?.Invoke();
        core.HistoryChanged += (_, _) => PageChanged?.Invoke();
        core.ContextMenuRequested += OnContextMenu;
    }

    static bool IsOwnSite(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https"
        && OwnSites.Any(s => u.Host.Equals(s, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase));

    void SetLoading(bool on)
    {
        IsLoading = on;
        PageChanged?.Invoke();
    }

    /// <summary>ページを閉じる（アプリを閉じる・テスト）。</summary>
    internal void Close() => view.Dispose();

    internal WebView2 View => view;

    // ───────────── サークルカット ─────────────

    /// <summary>絵の右クリックに「この画像をサークルカットにする」を足す（カットの形が変わって見つからないとき・告知の絵を使いたいとき）。</summary>
    void OnContextMenu(object? sender, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        if (e.ContextMenuTarget is not { Kind: CoreWebView2ContextMenuTargetKind.Image, HasSourceUri: true } target || view.CoreWebView2 is not { } core)
            return;
        var source = target.SourceUri;
        var item = core.Environment.CreateContextMenuItem("この画像をサークルカットにする", null, CoreWebView2ContextMenuItemKind.Command);
        item.CustomItemSelected += (_, _) => Dispatcher.BeginInvoke(async () =>
        {
            if (await ReadImageAsync(source) is { } image)
                ImagePicked?.Invoke(image);
            else
                status("この画像は読めませんでした。");
        });
        e.MenuItems.Insert(0, item);
        e.MenuItems.Insert(1, core.Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
    }

    /// <summary>
    /// 今のページに出ているサークルカット（<paramref name="onlyLargest"/> なら、いちばん大きく出ている 1 枚）。なければ空。
    /// </summary>
    public async Task<IReadOnlyList<ComikePageCut>> ReadCutsAsync(bool onlyLargest)
    {
        if (view.CoreWebView2 is not { } core)
            return [];
        try
        {
            var found = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(FindCuts));
            if (string.IsNullOrEmpty(found))
                return [];
            using var doc = JsonDocument.Parse(found);
            var items = doc.RootElement.EnumerateArray().Select(e => (
                Source: e.GetProperty("src").GetString() ?? "",
                Id: long.TryParse(e.GetProperty("id").GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : (long?)null,
                Text: e.GetProperty("text").GetString() ?? "",
                X: e.GetProperty("x").GetDouble(), Y: e.GetProperty("y").GetDouble(), Width: e.GetProperty("w").GetDouble(), Height: e.GetProperty("h").GetDouble(),
                Natural: e.GetProperty("nw").GetDouble())).ToList();
            if (onlyLargest)
                items = [.. items.OrderByDescending(i => i.Width * i.Height).Take(1)];
            var cuts = new List<ComikePageCut>();
            foreach (var item in items)
                if ((await ReadImageAsync(item.Source) ?? await CaptureAsync(item.X, item.Y, item.Width, item.Height, item.Natural)) is { } image)
                    cuts.Add(new(item.Id, item.Text, image));
            return cuts;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return [];
        }
    }

    /// <summary>
    /// ページが出すために読んだ絵を、ブラウザの中から受け取る（サイトへはもう一度取りに行かない）。受け取れない形（blob: など）は null。
    /// </summary>
    async Task<BitmapSource?> ReadImageAsync(string source)
    {
        if (view.CoreWebView2 is not { } core)
            return null;
        if (source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            var comma = source.IndexOf(',');
            try { return comma > 0 && source[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ? ComikeCuts.Decode(Convert.FromBase64String(source[(comma + 1)..])) : null; }
            catch (FormatException) { return null; }
        }
        try
        {
            await core.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            using var tree = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}"));
            var frame = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
            using var content = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getResourceContent", JsonSerializer.Serialize(new { frameId = frame, url = source })));
            return content.RootElement.GetProperty("base64Encoded").GetBoolean() && content.RootElement.GetProperty("content").GetString() is { Length: > 0 } text
                ? ComikeCuts.Decode(Convert.FromBase64String(text)) : null;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or JsonException or KeyNotFoundException or FormatException)
        {
            return null; // ブラウザが中身を渡せない絵
        }
    }

    /// <summary>ページのその場所を、元の絵の大きさで写す（中身を受け取れないとき）。</summary>
    async Task<BitmapSource?> CaptureAsync(double x, double y, double width, double height, double natural)
    {
        if (view.CoreWebView2 is not { } core || width < 20 || height < 20)
            return null;
        try
        {
            var clip = new { x, y, width, height, scale = Math.Clamp(natural / width, 1, 4) };
            using var shot = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
                JsonSerializer.Serialize(new { format = "png", captureBeyondViewport = true, clip })));
            return ComikeCuts.Decode(Convert.FromBase64String(shot.RootElement.GetProperty("data").GetString() ?? ""));
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException or JsonException or KeyNotFoundException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// 公式の Web カタログのページから、出ているカットを探す。カットは <c>.circle-image-list</c> の中の <c>img.native-cut-image</c>
    /// （読めなかったときは failed_loading の絵）。1 サークルに絵が何枚もあれば最初のもの。そのカットだけを含むいちばん外の枠から、
    /// サークルのページへのリンクの番号と文字（場所・サークル名）を読む。
    /// </summary>
    internal const string FindCuts = """
        (() => {
          const bad = /failed_loading|no[-_]?image|\/loading/i;
          const ok = (i) => { const r = i.getBoundingClientRect(); return i.complete && i.naturalWidth >= 60 && i.naturalHeight >= 80 && r.width >= 20 && r.height >= 20 && !bad.test(i.currentSrc || i.src); };
          const groups = new Map();
          for (const i of document.querySelectorAll('img.native-cut-image, .circle-image-list img')) {
            const key = i.closest('.circle-image-list') || i;
            if (!groups.has(key) && ok(i)) groups.set(key, i);
          }
          const out = [];
          for (const [key, i] of groups) {
            const many = key === i ? 'img.native-cut-image' : '.circle-image-list';
            let box = key;
            while (box.parentElement && box.parentElement !== document.body && box.parentElement.querySelectorAll(many).length <= 1) box = box.parentElement;
            const ids = new Set();
            for (const a of box.querySelectorAll('a[href]')) { const m = /\/circle\/(\d+)\/?(?:[?#]|$)/i.exec(a.getAttribute('href')); if (m) ids.add(m[1]); }
            const link = key.closest('a[href]');
            if (link) { const m = /\/circle\/(\d+)\/?(?:[?#]|$)/i.exec(link.getAttribute('href')); if (m) { ids.clear(); ids.add(m[1]); } }
            const r = i.getBoundingClientRect();
            out.push({ src: i.currentSrc || i.src, id: ids.size === 1 ? [...ids][0] : '', text: (box.innerText || '').slice(0, 600),
              x: r.left + scrollX, y: r.top + scrollY, w: r.width, h: r.height, nw: i.naturalWidth });
            if (out.length >= 300) break;
          }
          return JSON.stringify(out);
        })()
        """;

    /// <summary>場所の文字（「ア05ab」）から引けるようにした、すべてのサークル。</summary>
    public static ILookup<string, ComikeCircle> ByPlace(IEnumerable<ComikeCircle> circles) => circles.ToLookup(c => Letters(c.Place[1..]), StringComparer.Ordinal);

    /// <summary>
    /// 一覧のページのカットが、どのサークルのものか。リンクの番号が分かればそれ、なければ枠の文字に場所（「ア05ab」）と名前の両方があるサークル。
    /// 1 つに決まらなければ null（違うサークルのカットとして保存しない）。
    /// </summary>
    public static ComikeCircle? CircleOf(ComikePageCut cut, IReadOnlyDictionary<long, ComikeCircle> byId, ILookup<string, ComikeCircle> byPlace)
    {
        if (cut.CircleId is { } id)
            return byId.GetValueOrDefault(id);
        var text = Letters(cut.Text);
        var found = new HashSet<ComikeCircle>();
        foreach (Match m in PlaceText().Matches(text))
        {
            // 「a」のすぐあとの名前が「b」で始まると「ab」に見えるので、「a」も見る
            string[] places = m.Groups[2].Value == "ab" ? [m.Value, m.Groups[1].Value + "a"] : [m.Value];
            foreach (var place in places)
                foreach (var circle in byPlace[place])
                    if (Letters(circle.Name) is { Length: > 0 } name && text.Replace(place, " ", StringComparison.Ordinal).Contains(name, StringComparison.Ordinal))
                        found.Add(circle);
        }
        return found.Count == 1 ? found.First() : null;
    }

    [GeneratedRegex(@"(\p{L}\d{2})(ab|a|b)")]
    private static partial Regex PlaceText();

    /// <summary>文字と数字だけ（全角・半角、大文字・小文字の違いも見ない）。</summary>
    static string Letters(string text) => string.Concat(ComikeEntry.KeyOf(text).Where(char.IsLetterOrDigit));
}
