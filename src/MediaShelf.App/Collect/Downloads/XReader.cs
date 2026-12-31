using System.IO;
using System.Text;
using System.Text.Json;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 見えないブラウザで X のページを開き、ページが自分で読んだ投稿を横から見る（<see cref="XPosts"/>）。アプリから X へ、別に頼むことはしない。
/// ログインはサイトの画面と同じ。画面のスレッドで使い、終わったら閉じる。
/// </summary>
internal sealed class XReader : IDisposable
{
    readonly CoreWebView2Controller controller;
    readonly Dictionary<string, SitePost> posts = [];
    int reading;

    XReader(CoreWebView2Controller controller) => this.controller = controller;

    public CoreWebView2 Core => controller.CoreWebView2;

    /// <summary>読めた投稿（出てきた順。ほかの人の投稿も入る）。</summary>
    public IReadOnlyCollection<SitePost> Posts => posts.Values;

    public SitePost? Find(string id) => posts.GetValueOrDefault(id);

    /// <summary>読み終えた返事の数（投稿がなかったものも）。</summary>
    public int Answers { get; private set; }

    /// <summary>アクセスが多すぎると言われた（429）。</summary>
    public bool IsLimited { get; private set; }

    /// <summary>ログインの画面に移された。</summary>
    public bool AsksLogin => Core.Source.Contains("/login", StringComparison.OrdinalIgnoreCase) || Core.Source.Contains("/i/flow/", StringComparison.OrdinalIgnoreCase);

    public static async Task<XReader> OpenAsync(CoreWebView2Environment environment, IntPtr owner, string url, CancellationToken ct)
    {
        var reader = new XReader(await environment.CreateCoreWebView2ControllerAsync(owner));
        try
        {
            reader.controller.IsVisible = true; // 非表示だと一覧を描かないので、画面の外に置いて表示しておく
            reader.controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 1400);
            var core = reader.Core;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !WebUrl.IsSameSite(a.Uri, url)) a.Cancel = true; };
            core.WebResourceResponseReceived += (_, a) => _ = reader.ReadAsync(a);
            await DownloadService.NavigateAsync(core, url, ct);
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    async Task ReadAsync(CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            if (XPosts.Operation(e.Request.Uri) is null) return;
            if (e.Response.StatusCode == 429) IsLimited = true;
            if (e.Response.StatusCode != 200) return;
            reading++;
            try
            {
                using var content = await e.Response.GetContentAsync();
                if (content is null) return;
                using var text = new StreamReader(content, Encoding.UTF8);
                var json = await text.ReadToEndAsync();
                foreach (var post in await Task.Run(() => XPosts.Parse(json)))
                    posts.TryAdd(post.Id, post);
                Answers++;
            }
            finally { reading--; }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException) { } // 閉じたあとに届いた・中身のない返事
    }

    /// <summary>done になるまで待つ（<paramref name="limit"/> まで）。なったら true。</summary>
    public async Task<bool> WaitAsync(Func<bool> done, TimeSpan limit, CancellationToken ct)
    {
        var began = Environment.TickCount64;
        while (reading > 0 || !done())
        {
            if (Environment.TickCount64 - began > limit.TotalMilliseconds) return done();
            await Task.Delay(200, ct);
        }
        return true;
    }

    /// <summary>作者のページの前に「センシティブな内容を含むことがあります」の確認が出ていたら、「プロフィールを表示」を押して進む。押したら true。</summary>
    public async Task<bool> PassNoticeAsync() => await Core.ExecuteScriptAsync("""
        (() => { const button = document.querySelector('[data-testid="empty_state_button_text"]'); button?.click(); return !!button; })()
        """) == "true";

    /// <summary>いちばん下まで送る（続きを読ませる）。</summary>
    public Task ScrollDownAsync() => Core.ExecuteScriptAsync("window.scrollTo(0, document.documentElement.scrollHeight)");

    /// <summary>投稿を横から読めなかったとき（返事の形が変わったときなど）の代わり: 並んでいる絵のリンクから、投稿の URL と小さい絵を読む。</summary>
    public async Task<IReadOnlyList<(string Id, string Url, string? Thumb)>> ReadLinksAsync(string account)
    {
        const string script = """
            (() => [...document.querySelectorAll('a[href*="/status/"]')].filter((a) => /\/status\/\d+\/(?:photo|video)\/1$/.test(a.pathname) && a.querySelector('img'))
              .map((a) => ({ url: a.href, thumb: a.querySelector('img').currentSrc || a.querySelector('img').src })))()
            """;
        using var doc = JsonDocument.Parse(await Core.ExecuteScriptAsync(script));
        var found = new List<(string, string, string?)>();
        foreach (var link in doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToArray() : [])
        {
            if (link.GetProperty("url").GetString() is { } url && Sources.TryParseUrl(url, out var source, out var id) && source == Sources.X
                && string.Equals(CreatorAccounts.AccountOfItem(source, id, url), account, StringComparison.OrdinalIgnoreCase))
                found.Add((id, url, link.TryGetProperty("thumb", out var thumb) && thumb.ValueKind == JsonValueKind.String && thumb.GetString() is { } t && t.StartsWith("https://", StringComparison.Ordinal) ? t : null));
        }
        return found;
    }

    public void Dispose()
    {
        try { controller.Close(); }
        catch (InvalidOperationException) { }
    }
}
