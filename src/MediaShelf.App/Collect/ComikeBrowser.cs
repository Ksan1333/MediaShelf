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

/// <summary>画面に出ている X の投稿か pixiv の作品。</summary>
/// <param name="User">投稿した人（X の名前か、pixiv の番号）。</param>
/// <param name="Photos">まだ受け取っていない絵（全部そろっていれば空）。</param>
/// <param name="Name">投稿した人の、画面に出す名前（pixiv だけ）。</param>
/// <param name="Total">作品の全部の枚数（pixiv だけ。何十枚もある作品は、頼んだ枚数だけを読む）。</param>
public sealed record ComikeTweet(string? User, string Text, IReadOnlyList<ComikeTweetPhoto> Photos, string? Name = null, int Total = 0)
{
    /// <summary>X の、画面に出ている名前（「架空の作者@土曜東ア12a」のように、場所を書く人が多い。読めなければ空）。</summary>
    public string Shown { get; init; } = "";
}

/// <summary>投稿の絵 1 枚。まだ読み込み中なら <paramref name="Image"/> は null（<paramref name="Failed"/> なら、受け取れなかった）。</summary>
/// <param name="Large">もっと大きい元の絵の URL（pixiv だけ。お品書きにするときに受け取る）。</param>
public sealed record ComikeTweetPhoto(int Number, BitmapSource? Image, bool Failed, string? Large = null);

/// <summary>
/// 即売会の「サイト」：公式の Web カタログ・pixiv・X・DLsite・FANZA などを、アプリの中で開く。
/// ログインは「集める」のサイトと同じものを使う（同じプロフィール）。
/// サークルカットは、公式の Web カタログの利用規約が「Web ブラウザ以外のプログラムから」のアクセスと、サーバーに負荷をかけることを禁じているので、
/// 自動では取りに行かない。利用者が自分でログインしてこの画面で開いたページに、今出ている絵だけを、ボタンを押したときに保存する（もう一度取りにも行かない）。
/// </summary>
public sealed partial class ComikeBrowser : UserControl
{
    /// <summary>ページが自分で移ってよい別のサイト（ログインの画面など）。ほかは、利用者が押したときだけ。</summary>
    static readonly string[] OwnSites = ["circle.ms", "pixiv.net", "x.com", "twitter.com", "dlsite.com", "dmm.co.jp", "dmm.com"];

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

    /// <summary>ページの題（X のプロフィールのページでは、その人の名前と ID）。</summary>
    public string Title => view.CoreWebView2?.DocumentTitle ?? "";

    public bool CanGoBack => view.CoreWebView2?.CanGoBack == true;

    public bool CanGoForward => view.CoreWebView2?.CanGoForward == true;

    public bool IsLoading { get; private set; }

    /// <summary>ページ・読み込みの状態・戻れるかが変わった。</summary>
    public event Action? PageChanged;

    /// <summary>ページの絵を右クリックして、入れる種類を選んだ（X の投稿・pixiv の作品の絵なら、その URL も）。</summary>
    public event Action<BitmapSource, ComikePictureKind, string?>? ImagePicked;

    /// <summary>開いた最初のページで、マウスの戻るボタンを押した。</summary>
    public event Action? LeavingBack;

    /// <summary>右クリックに「サークルカットにする」も出す（コミケだけ）。</summary>
    public bool OffersCut { get; set; } = true;

    /// <summary>ページを開く。見えていない・まだ起動していないときは、見えたときに開く。</summary>
    public void Open(string url)
    {
        if (!WebUrl.IsValidUrl(url, out var valid))
            return;
        opening = true;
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

    /// <summary>最後に <see cref="Open"/> で開いたページの、履歴の番号。これより前は、前に開いたサークルのページ。</summary>
    int? first;
    bool opening;

    /// <summary><see cref="Open"/> で頼んだページへ、まだ移っていない（<see cref="Url"/> は、前のページのことがある）。</summary>
    public bool IsOpening => opening;

    /// <summary>1 つ戻る。最後に開いた最初のページにいる（か、まだ開いている途中）なら、戻らずに false。</summary>
    public async Task<bool> GoBackAsync()
    {
        if (await IsAtFirstAsync())
            return false;
        GoBack();
        return true;
    }

    async Task<bool> IsAtFirstAsync() => opening || !CanGoBack || await ReadHistoryAsync() is var (at, ids) && first is { } id && ids.IndexOf(id) is >= 0 and var start && at <= start;

    /// <summary>今開いているページを、戻るの終わりにする。</summary>
    public async Task MarkFirstAsync()
    {
        first = await ReadHistoryAsync() is var (at, ids) && at >= 0 && at < ids.Count ? ids[at] : null;
        opening = false;
    }

    /// <summary>履歴の中の今の場所と、ページごとの番号（WebView2 には数える手だてがないので、開発者用の口に聞く。ページには触らない）。</summary>
    async Task<(int At, List<int> Ids)?> ReadHistoryAsync()
    {
        if (view.CoreWebView2 is not { } core)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(await core.CallDevToolsProtocolMethodAsync("Page.getNavigationHistory", "{}"));
            return (doc.RootElement.GetProperty("currentIndex").GetInt32(), [.. doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetInt32())]);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return null; // 閉じた・ページを移っている途中
        }
    }

    /// <summary>マウスの戻るボタンは、ページの上ではブラウザーが受ける。押したことだけを知らせてもらう（戻るのはブラウザー）。</summary>
    const string BackPressed = "mediashelf:back";
    const string TellBack = $"addEventListener('mousedown', e => {{ if (e.button === 3) window.chrome?.webview?.postMessage('{BackPressed}'); }}, true);";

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
        await core.AddScriptToExecuteOnDocumentCreatedAsync(TellBack);
        core.WebMessageReceived += async (_, a) =>
        {
            if (a.WebMessageAsJson == $"\"{BackPressed}\"" && await IsAtFirstAsync())
                LeavingBack?.Invoke();
        };
        core.ContentLoading += async (_, _) =>
        {
            if (opening)
                await MarkFirstAsync();
        };
        ExternalLaunch.OnlyWhenClicked(core);
        // 新しい窓で開くリンク（カタログから pixiv・X など）は、押したときだけ、この画面で開く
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
        core.DocumentTitleChanged += (_, _) => PageChanged?.Invoke();
        WebPageMenu.Attach(view, MenuFor);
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
    IEnumerable<WebMenuItem> MenuFor(CoreWebView2ContextMenuTarget target)
    {
        if (target is not { Kind: CoreWebView2ContextMenuTargetKind.Image, HasSourceUri: true })
            return [];
        var source = target.SourceUri;
        var post = (PostLink.Find(target.HasLinkUri ? target.LinkUri : null) is [var linked, ..] ? linked : PostLink.Find(view.Source?.ToString()).FirstOrDefault())?.Url;
        return Enum.GetValues<ComikePictureKind>().Where(k => k != ComikePictureKind.Cut).Append(ComikePictureKind.Cut).Where(k => OffersCut || k != ComikePictureKind.Cut)
            .Select(kind => new WebMenuItem($"この画像を{(kind == ComikePictureKind.Cut ? "サークルカット" : ComikeFiles.NameOf(kind))}にする", () => _ = PickAsync(source, kind, post)));
    }

    internal async Task PickAsync(string source, ComikePictureKind kind, string? post)
    {
        var image = LargeOf(source) is { } large && await LoadAsync(large) ? await ReadImageAsync(large) : null;
        image ??= await ReadImageAsync(source);
        if (image is not null)
            ImagePicked?.Invoke(image, kind, post);
        else
            status("この画像は読めませんでした。");
    }

    /// <summary>X の投稿か pixiv の一覧の小さい絵なら、開いて見るときと同じ大きさの URL（ほかの絵・もう大きい絵は null）。</summary>
    internal static string? LargeOf(string source) =>
        !Uri.TryCreate(source, UriKind.Absolute, out var url) || url.Scheme != "https" ? null
        : url.Host == "i.pximg.net" ? SmallOnPixiv().Match(url.AbsolutePath) is { Success: true } m ? $"https://i.pximg.net/img-master/img/{m.Groups[1].Value}_master1200.jpg" : null
        : url.Host == "pbs.twimg.com" && url.AbsolutePath.StartsWith("/media/", StringComparison.Ordinal) && SmallName().IsMatch(url.Query)
            ? $"https://pbs.twimg.com{url.AbsolutePath}{SmallName().Replace(url.Query, "${1}name=large").Replace("format=webp", "format=jpg", StringComparison.Ordinal)}" : null;

    [GeneratedRegex(@"([?&])name=(?!large|orig|4096)[^&]*")]
    private static partial Regex SmallName();

    [GeneratedRegex(@"^/c/[^/]+/(?:img-master|custom-thumb)/img/([\d/]+_p\d+)_(?:square|master|custom)1200\.jpg$")]
    private static partial Regex SmallOnPixiv();

    /// <summary>ページに絵を読ませて、終わるのを待つ（<paramref name="seconds"/> 秒まで）。読めたら true。</summary>
    async Task<bool> LoadAsync(string url, int seconds = 5)
    {
        if (view.CoreWebView2 is not { } core)
            return false;
        var script = """
            (() => {
              const kept = window.__mediaShelfPhotos ||= new Map(), url = %URL%;
              if (!kept.has(url)) { const i = new Image(); i.src = url; kept.set(url, i); }
              const i = kept.get(url);
              return !i.complete ? 'loading' : i.naturalWidth > 0 ? 'ready' : 'failed';
            })()
            """.Replace("%URL%", JsonSerializer.Serialize(url), StringComparison.Ordinal);
        try
        {
            for (var i = 0; i < seconds * 5; i++)
            {
                if (await core.ExecuteScriptAsync(script) is not "\"loading\"" and var state)
                    return state == "\"ready\"";
                await Task.Delay(200);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException) { } // ページを移った
        return false;
    }

    // ───────────── X の投稿・pixiv の作品 ─────────────

    /// <summary>元の大きさの絵（10 秒待っても読めなければ null）。</summary>
    public async Task<BitmapSource?> ReadLargeAsync(string url) => await LoadAsync(url, 10) ? await ReadImageAsync(url) : null;

    /// <summary>
    /// 今のページに出ている投稿か作品（まだ出ていなければ null）。絵は、押して大きく見るときと同じ大きさのものをページに読ませて、ブラウザの中から受け取る。
    /// </summary>
    /// <param name="have">もう受け取った絵の番号。</param>
    /// <param name="most">pixiv の作品の、はじめの何枚を読むか。</param>
    public async Task<ComikeTweet?> ReadPostAsync(PostLink post, IReadOnlySet<int> have, int most = int.MaxValue)
    {
        if (view.CoreWebView2 is not { } core || !post.Id.All(char.IsAsciiDigit))
            return null;
        try
        {
            var script = (post.IsPixiv ? FindWork : FindTweet).Replace("%ID%", post.Id, StringComparison.Ordinal).Replace("%MOST%", most.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            var found = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(script));
            if (string.IsNullOrEmpty(found))
                return null;
            using var doc = JsonDocument.Parse(found);
            var root = doc.RootElement;
            var photos = new List<ComikeTweetPhoto>();
            foreach (var p in root.GetProperty("photos").EnumerateArray())
            {
                var (number, state) = (p.GetProperty("n").GetInt32(), p.GetProperty("state").GetString());
                if (have.Contains(number))
                    continue;
                var image = state switch
                {
                    "ready" => await ReadImageAsync(p.GetProperty("big").GetString() ?? "") ?? await ReadImageAsync(p.GetProperty("src").GetString() ?? ""),
                    "failed" => await ReadImageAsync(p.GetProperty("src").GetString() ?? ""),
                    _ => null,
                };
                photos.Add(new(number, image, image is null && state is ("ready" or "failed"), Text(p, "large")));
            }
            var text = root.GetProperty("text").GetString() ?? "";
            if (Text(root, "html") is { } html)
                text += "\n" + Pixiv.PlainText(html);
            return new(Text(root, "user"), text, photos, Text(root, "name"), root.TryGetProperty("total", out var total) ? total.GetInt32() : 0) { Shown = Text(root, "shown") ?? "" };
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return null; // ページを移っている途中
        }

        static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var value) && value.GetString() is { Length: > 0 } text ? text : null;
    }

    /// <summary>
    /// 開いている pixiv の作品を読む。題・説明・作者と、ページごとの絵の URL は、pixiv の画面が使うのと同じ所（/ajax/illust/番号）を、そのページの中から
    /// 1 回だけ読む（<see cref="Pixiv"/> の保存と同じ）。絵は長いほうが 1200px のものを、3 枚ずつ順に読ませる。
    /// ログインしないと見られない作品は、絵の URL が返らない。
    /// </summary>
    internal const string FindWork = """
        (() => {
          const id = '%ID%', most = %MOST%;
          if (!/^(www\.)?pixiv\.net$/.test(location.hostname) || !new RegExp('(/artworks/|/i/|[?&]illust_id=)' + id + '(?!\\d)').test(location.pathname + location.search)) return '';
          const works = window.__mediaShelfWorks ||= new Map(), kept = window.__mediaShelfPhotos ||= new Map();
          if (!works.has(id)) {
            const work = {}, get = (path) => fetch(path, { credentials: 'include', headers: { accept: 'application/json' } }).then((r) => r.json()).then((j) => { if (j.error) throw new Error(j.message); return j.body; });
            works.set(id, work);
            get(`/ajax/illust/${id}?lang=ja`).then((info) => { work.info = info; return get(`/ajax/illust/${id}/pages?lang=ja`); }).then((pages) => { work.pages = pages; }).catch(() => { work.failed = true; });
          }
          const { info, pages, failed } = works.get(id);
          if (!info || !pages && !failed) return '';
          const photos = [], all = Array.isArray(pages) ? pages : [];
          let busy = 0;
          for (const [i, p] of all.slice(0, most).entries()) {
            const src = p.urls?.regular;
            if (!src || !/(^|\.)pximg\.net$/.test(new URL(src).hostname)) continue;
            if (!kept.has(src)) {
              if (busy >= 3) { photos.push({ n: i + 1, src: '', big: '', state: 'loading' }); continue; }
              const image = new Image(); image.src = src; kept.set(src, image);
            }
            const image = kept.get(src), state = !image.complete ? 'loading' : image.naturalWidth > 0 ? 'ready' : 'failed';
            if (state === 'loading') busy++;
            photos.push({ n: i + 1, src, big: src, state, large: Math.max(p.width, p.height) > 1200 && p.urls.original || '' });
          }
          const cut = (text, most) => [...String(text ?? '')].slice(0, most).join('');
          return JSON.stringify({ user: String(info.userId ?? ''), name: cut(info.userName, 100), total: photos.length ? all.length : 0,
            text: cut(info.illustTitle ?? info.title, 200) + '\n' + cut((info.tags?.tags ?? []).map((t) => t.tag).join(' '), 500), html: cut(info.description ?? info.illustComment, 8000), photos });
        })()
        """;

    /// <summary>
    /// その番号の投稿を探す。絵は「/status/番号/photo/1」へのリンクの中の img（引用した別の投稿の絵は番号が違うので入らない）、
    /// 投稿した人はリンクの名前、文と画面に出ている名前は、日時のリンクがある article の tweetText と User-Name。
    /// </summary>
    internal const string FindTweet = """
        (() => {
          const kept = window.__mediaShelfPhotos ||= new Map();
          const path = /^\/(\w+)\/status\/%ID%(?:\/photo\/(\d+))?\/?$/;
          let user = '', shown = '', text = '', found = false;
          const photos = new Map();
          for (const a of document.querySelectorAll('a[href*="/status/%ID%"]')) {
            const m = path.exec(new URL(a.getAttribute('href'), location.href).pathname);
            if (!m) continue;
            if (m[1] !== 'i') user ||= m[1];
            if (!m[2]) {
              if (!a.querySelector('time')) continue;
              found = true;
              text ||= a.closest('article')?.querySelector('[data-testid="tweetText"]')?.innerText || '';
              shown ||= a.closest('article')?.querySelector('[data-testid="User-Name"] a')?.innerText || '';
              continue;
            }
            found = true;
            const n = Number(m[2]), img = a.querySelector('img');
            if (photos.has(n) || !img || !(img.currentSrc || img.src)) { if (!photos.has(n)) photos.set(n, { n, src: '', big: '', state: 'loading' }); continue; }
            const src = img.currentSrc || img.src, url = new URL(src, location.href);
            if (url.searchParams.has('name')) url.searchParams.set('name', 'large');
            if (url.searchParams.get('format') === 'webp') url.searchParams.set('format', 'jpg');
            const big = url.href;
            if (!kept.has(big)) { const i = new Image(); i.src = big; kept.set(big, i); }
            const i = kept.get(big);
            photos.set(n, { n, src, big, state: !i.complete ? 'loading' : i.naturalWidth > 0 ? 'ready' : 'failed' });
          }
          return found ? JSON.stringify({ user, shown: [...shown].slice(0, 100).join(''), text: [...text].slice(0, 2000).join(''), photos: [...photos.values()].sort((a, b) => a.n - b.n) }) : '';
        })()
        """;

    /// <summary>一覧のページ（X の検索の結果・その人のページ）に今出ている、絵の付いた投稿とその文。利用者がボタンを押したときに、出ているものを 1 回だけ読む（下へ送ったり、取りに行ったりはしない）。</summary>
    public async Task<IReadOnlyList<(PostLink Post, string Text)>> ReadListAsync()
    {
        if (view.CoreWebView2 is not { } core)
            return [];
        try
        {
            var found = JsonSerializer.Deserialize<string>(await core.ExecuteScriptAsync(FindList));
            if (string.IsNullOrEmpty(found))
                return [];
            using var doc = JsonDocument.Parse(found);
            return [.. doc.RootElement.EnumerateArray().Select(p => (Post: PostLink.Find(p.GetProperty("url").GetString()), Text: p.GetProperty("text").GetString() ?? ""))
                .Where(p => p.Post is [{ IsPixiv: false }]).Select(p => (p.Post[0], p.Text))];
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or JsonException or KeyNotFoundException)
        {
            return []; // ページを移っている途中
        }
    }

    /// <summary>投稿は article で、日時のリンクがその投稿の URL。絵は「/status/番号/photo/1」へのリンク（引用した別の投稿の絵は番号が違うので数えない）。</summary>
    internal const string FindList = """
        (() => {
          if (!/^(\w+\.)?(x|twitter)\.com$/.test(location.hostname)) return '';
          const posts = new Map();
          for (const article of document.querySelectorAll('article')) {
            const own = [...article.querySelectorAll('a[href*="/status/"]')].find((a) => a.querySelector('time'));
            const m = own && /^\/(\w+)\/status\/(\d+)/.exec(new URL(own.getAttribute('href'), location.href).pathname);
            if (!m || posts.has(m[2]) || !article.querySelector(`a[href*="/status/${m[2]}/photo/"]`)) continue;
            posts.set(m[2], { url: `https://x.com/${m[1]}/status/${m[2]}`, text: [...(article.querySelector('[data-testid="tweetText"]')?.innerText || '')].slice(0, 2000).join('') });
          }
          return JSON.stringify([...posts.values()]);
        })()
        """;

    // ───────────── カットを読む ─────────────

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
    public static ILookup<string, ComikeCircle> ByPlace(IEnumerable<ComikeCircle> circles) => circles.Where(c => c.Place.Length > 1).ToLookup(c => Letters(c.Place[1..]), StringComparer.Ordinal);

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
