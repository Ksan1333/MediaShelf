using System.Drawing;
using System.Text.Json;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect;

/// <summary>サイトの一覧の作品 1 つ。</summary>
internal sealed record SiteEntry(string Id, string Url, string? Title, string? Thumb, string? Author = null, DateTimeOffset? Posted = null);

/// <summary>読んだ分。Fresh は前に渡していない作品。More は続きがありそうか。</summary>
internal sealed record SiteRead(int Session, IReadOnlyList<SiteEntry> Fresh, bool More, string Url);

/// <summary>
/// スマホの「集める」のために、サイトの一覧を見えないブラウザで読む（2026-12-17 ユーザー回答「GO の中に新着の一覧も出す」）。
/// PC のサイトの画面と同じログインで開き、作品の見つけ方も同じ（overlay.js）。開いておくのは 1 ページだけで、5 分使わなければ閉じる。
/// 画面のスレッドで使う。
/// </summary>
internal sealed class SiteReader : IDisposable
{
    private static readonly TimeSpan Idle = TimeSpan.FromMinutes(5);

    private readonly Func<Task<CoreWebView2Environment?>> _environment;
    private readonly Func<IntPtr> _owner;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly DispatcherTimer _close;
    private readonly HashSet<string> _given = [];
    private CoreWebView2Controller? _controller;
    private string _source = "";
    private int _session;

    public SiteReader(Func<Task<CoreWebView2Environment?>> environment, Func<IntPtr> owner)
    {
        (_environment, _owner) = (environment, owner);
        _close = new DispatcherTimer { Interval = Idle };
        _close.Tick += (_, _) => Close();
    }

    /// <summary>開く前にブラウザを整える（テストで、外につながずに架空のページを返す）。</summary>
    internal Action<CoreWebView2>? Prepare { get; set; }

    /// <summary>ページが落ち着くのを待つ長さの上限。</summary>
    internal TimeSpan Patience { get; set; } = TimeSpan.FromSeconds(15);

    public async Task<SiteRead> OpenAsync(string source, string url, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            Close();
            if (await _environment() is not { } environment)
                throw new InvalidOperationException("PC のブラウザの準備ができていません。少し待ってから、もう一度開いてください。");
            var controller = await environment.CreateCoreWebView2ControllerAsync(_owner());
            _controller = controller;
            _source = source;
            _session++;
            controller.IsVisible = true; // 非表示だと一覧を描くスクリプトが止まるサイトがあるため、画面の外に置いて表示しておく
            controller.Bounds = new Rectangle(-4000, -4000, 1280, 1600);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            core.DownloadStarting += (_, a) => a.Cancel = true;
            core.NavigationStarting += (_, a) => { if (!a.IsRedirected && !WebUrl.IsSameSite(a.Uri, url)) a.Cancel = true; };
            Prepare?.Invoke(core);
            await core.AddScriptToExecuteOnDocumentCreatedAsync(SitePage.ReaderScript(source));
            await DownloadService.NavigateAsync(core, url, cancel);
            return await ReadAsync(core, cancel);
        }
        catch
        {
            Close();
            throw;
        }
        finally
        {
            Touch();
            _gate.Release();
        }
    }

    /// <summary>続き（次のページか、下へ送った分）。別の一覧を開いたあとなら null。</summary>
    public async Task<SiteRead?> MoreAsync(int session, CancellationToken cancel)
    {
        await _gate.WaitAsync(cancel);
        try
        {
            if (_controller is null || session != _session)
                return null;
            var core = _controller.CoreWebView2;
            if (await core.ExecuteScriptAsync("window.__mediaDeskMore ? window.__mediaDeskMore() : 'end'") == "\"end\"")
                return new SiteRead(_session, [], false, core.Source);
            return await ReadAsync(core, cancel);
        }
        finally
        {
            Touch();
            _gate.Release();
        }
    }

    /// <summary>一覧はあとから描かれることが多いので、新しい作品の数が落ち着くまで待って読む。</summary>
    private async Task<SiteRead> ReadAsync(CoreWebView2 core, CancellationToken cancel)
    {
        var until = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        List<SiteEntry> fresh = [];
        var (next, url, stable, last) = (false, core.Source, 0, -1);
        while (Environment.TickCount64 < until)
        {
            await Task.Delay(500, cancel);
            using var doc = JsonDocument.Parse(await core.ExecuteScriptAsync("window.__mediaDeskRead ? window.__mediaDeskRead() : null"));
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                continue; // 次のページへ移る途中
            fresh = [.. Entries(doc.RootElement).Where(e => !_given.Contains(e.Id))];
            next = doc.RootElement.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.True;
            url = doc.RootElement.GetProperty("url").GetString() ?? url;
            stable = fresh.Count > 0 && fresh.Count == last ? stable + 1 : 0;
            last = fresh.Count;
            if (stable >= 2)
                break;
        }
        foreach (var entry in fresh)
            _given.Add(entry.Id);
        return new SiteRead(_session, fresh, fresh.Count > 0 || next, url);
    }

    /// <summary>ページから届いた作品。その提供元の作品の形のものだけを受け付け、URL は決まった形に直す（PC のサイトの画面と同じ）。</summary>
    private IEnumerable<SiteEntry> Entries(JsonElement page)
    {
        var own = Sources.ItemsOf(_source);
        foreach (var item in page.GetProperty("items").EnumerateArray())
        {
            string? Read(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
            if (Read("id") is not { } id || !Sources.IsValidId(own, id))
                continue;
            var url = Read("url");
            if (!(Sources.TryParseUrl(url, out var source, out var parsed) && source == own && parsed == id))
                url = Sources.CanonicalUrl(own, id);
            var thumb = Read("thumb");
            if (!(Uri.TryCreate(thumb, UriKind.Absolute, out var picture) && picture.Scheme is "https" or "http" && thumb!.Length <= 2000))
                thumb = null;
            yield return new SiteEntry(id, url!, Read("title")?.Trim(), thumb, Read("author")?.Trim() is { Length: > 0 and <= 200 } author ? author : null, SiteFound.ReadPosted(Read("posted")));
        }
    }

    private void Touch()
    {
        _close.Stop();
        if (_controller is not null)
            _close.Start();
    }

    public void Close()
    {
        _close.Stop();
        _given.Clear();
        var controller = _controller;
        _controller = null;
        try { controller?.Close(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException) { }
    }

    public void Dispose() => Close();
}
