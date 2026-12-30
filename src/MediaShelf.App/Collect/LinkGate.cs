using System.Text.Json;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトの画面から、ほかのサイトへ移ってよいか（2026-12-30 ユーザー希望「サイト画面で指定のドメイン意外に飛べないのちょっとゆるくできない？」）。
/// 自分で押したリンクと、アプリから開いたページだけを通す。どこを押しても開く広告の窓と、押していないのにページごと移る広告は止める。
/// </summary>
/// <param name="isOwn">そのサイトのページの URL か。</param>
/// <param name="open">この画面で開く。</param>
internal sealed class LinkGate(Func<string, bool> isOwn, Action<string> open)
{
    /// <summary>押してから、ページが移り始めるまで。</summary>
    private static readonly TimeSpan Press = TimeSpan.FromSeconds(3);

    /// <summary>右クリックのメニューを出してから、選び終わるまで。</summary>
    private static readonly TimeSpan Menu = TimeSpan.FromMinutes(2);

    /// <summary>押したという知らせが、移動のあとに届いたときに待つ長さ。</summary>
    private static readonly TimeSpan Late = TimeSpan.FromSeconds(1);

    /// <summary>行き先のページが、自動で次へ送る（短くした URL など）のを待つ長さ。</summary>
    private static readonly TimeSpan Forward = TimeSpan.FromSeconds(10);

    /// <summary>
    /// 押したリンクの行き先を知らせる。押した瞬間にほかのサイトへ差し替えるものは、差し替える前の行き先を開く。絵も字もない大きなリンク（押させるための透明な広告）は知らせない。
    /// </summary>
    internal const string Script = """
        (() => {
          'use strict';
          if (window.top !== window || window.__mediaShelfLinks) return;
          window.__mediaShelfLinks = true;
          let down = null;
          const swapped = new WeakMap(); // 差し替えられたままのリンク（もう一度押したときのため）
          const hostOf = (url) => { try { return new URL(url).host; } catch { return ''; } };
          const linkOf = (e) => e.composedPath().find((n) => n instanceof Element && (n.localName === 'a' || n.localName === 'area') && n.href);
          const urlOf = (a) => { try { return new URL(typeof a.href === 'string' ? a.href : a.href.baseVal, document.baseURI).href; } catch { return ''; } };
          const isSeen = (a) => {
            const style = getComputedStyle(a), box = a.getBoundingClientRect();
            if (Number(style.opacity) < 0.1) return false;
            return box.width * box.height < 120 * 120 || !!a.textContent.trim() || !!a.querySelector('img, svg, picture, video, canvas') || style.backgroundImage !== 'none';
          };
          const tell = (e) => {
            const a = e.isTrusted && linkOf(e);
            if (!a || !isSeen(a)) return;
            const now = urlOf(a), was = swapped.get(a);
            const url = was && was.to === now ? was.url : down && down.a === a ? down.url : now;
            if (!/^https?:/i.test(url)) return;
            const isSwapped = hostOf(now) !== hostOf(url) && hostOf(now) !== location.host;
            if (isSwapped) {
              swapped.set(a, { url, to: now });
              e.preventDefault();
            }
            window.chrome.webview.postMessage(JSON.stringify({ type: 'link', url, open: isSwapped }));
          };
          addEventListener('pointerdown', (e) => { const a = e.isTrusted && linkOf(e); down = a ? { a, url: urlOf(a) } : null; }, true);
          addEventListener('click', tell, true);
          addEventListener('auxclick', tell, true);
        })();
        """;

    private readonly Dictionary<string, long> _allowed = new(StringComparer.Ordinal);
    private (string Url, long Until) _stopped = ("", 0);
    private long _forwardUntil;

    private static long After(TimeSpan time) => Environment.TickCount64 + (long)time.TotalMilliseconds;

    public async Task AttachAsync(CoreWebView2 core)
    {
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Script);
        core.WebMessageReceived += (_, e) =>
        {
            if (Read(e) is not { } link)
                return;
            Pressed(link.Url);
            if (link.Open)
                open(link.Url);
        };
        // 右クリックの「新しいウィンドウで開く」も、自分で選んだもの
        core.ContextMenuRequested += (_, e) =>
        {
            if (e.ContextMenuTarget is { HasLinkUri: true, LinkUri: { } url })
                Allow(url, Menu);
        };
    }

    private static (string Url, bool Open)? Read(CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var json = JsonDocument.Parse(e.TryGetWebMessageAsString());
            return json.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                && type.GetString() == "link" && root.TryGetProperty("url", out var url) && url.ValueKind == JsonValueKind.String
                ? (url.GetString()!, root.TryGetProperty("open", out var open) && open.ValueKind == JsonValueKind.True) : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>ページの中のリンクを、自分で押した。移動の知らせのほうが先に届いて止めていたら、ここで開く。</summary>
    internal void Pressed(string url)
    {
        Allow(url);
        if (Inner(url) is { } inner)
            Allow(inner, Menu);
        if (_stopped.Url != Key(url) || Environment.TickCount64 > _stopped.Until)
            return;
        _stopped = ("", 0);
        open(url);
    }

    /// <summary>「外部のサイトへ移動します」のページへのリンクに書いてある、その先の URL（なければ null）。</summary>
    internal static string? Inner(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u)
        ? u.Query.TrimStart('?').Split('&').Select(p => Uri.UnescapeDataString(p[(p.IndexOf('=') + 1)..])).FirstOrDefault(IsWeb) : null;

    /// <summary>止めた移動の行き先（いちばん新しいもの。開いたら null）。</summary>
    public string? Stopped { get; private set; }

    /// <summary>アプリから開くページ（URL の欄に入れたものなど）を、通すようにする。</summary>
    public void Allow(string url) => Allow(url, Press);

    private void Allow(string url, TimeSpan time)
    {
        foreach (var old in _allowed.Where(a => a.Value < Environment.TickCount64).Select(a => a.Key).ToList())
            _allowed.Remove(old);
        _allowed[Key(url)] = After(time);
        if (Stopped is not null && Key(Stopped) == Key(url))
            Stopped = null;
    }

    /// <summary>ページの移動を通すか。</summary>
    /// <param name="page">今のページの URL。</param>
    /// <param name="isRedirected">通した移動の続き（サーバーが行き先を変えたもの）。</param>
    /// <param name="isHistory">戻る・進む・更新。</param>
    /// <param name="isClicked">ページの中で何かを押した続き。</param>
    public bool Passes(string url, string page, bool isRedirected = false, bool isHistory = false, bool isClicked = false)
    {
        if (isRedirected || isHistory || isOwn(url) || IsLocal(url))
            return true;
        if (IsAllowed(url))
        {
            _forwardUntil = After(Forward);
            return true;
        }
        // もうほかのサイトにいるときは、その中の移動と、押した移動・自動で次へ送るものを通す
        if (IsAway(page) && (isClicked || WebUrl.IsSameSite(url, page) || Environment.TickCount64 < _forwardUntil))
            return true;
        return Stop(url);
    }

    /// <summary>新しい窓で開こうとしたページを、この画面で開くか。</summary>
    public bool Opens(string url, string page) => isOwn(url) || IsAllowed(url) || IsAway(page) && WebUrl.IsSameSite(url, page) || Stop(url);

    /// <summary>ほかのサイトのページか。</summary>
    public bool IsAway(string? page) => page is not null && IsWeb(page) && !isOwn(page);

    private bool Stop(string url)
    {
        _stopped = (Key(url), After(Late));
        Stopped = IsWeb(url) ? url : null;
        return false;
    }

    private bool IsAllowed(string url) => IsWeb(url) && _allowed.TryGetValue(Key(url), out var until) && Environment.TickCount64 <= until;

    private static string Key(string url) => (Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.AbsoluteUri : url).Split('#')[0];

    private static bool IsWeb(string url) => url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    /// <summary>ページ自身が作る URL（about:blank、ダウンロード用の blob: / data:）。</summary>
    public static bool IsLocal(string url) => url.StartsWith("about:", StringComparison.OrdinalIgnoreCase)
        || url.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
}
