using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>お役立ち情報の画面に出す、読むためのブラウザー。</summary>
internal interface IGuideBrowser : IGuideWeb, IDisposable
{
    FrameworkElement View { get; }
}

/// <summary>
/// お役立ち情報のサイトを、アプリの中のブラウザー（WebView2）で開いて読む。「読み直す」を押したときだけ使い、画面にそのまま出しておく
/// （サイトの検査の画面が出たら、利用者が答えられるように）。開いたサイトの中から、ページを間を空けて 1 つずつ取る。
/// </summary>
internal sealed class EventGuideBrowser(Func<Task<CoreWebView2Environment?>> environment) : UserControl, IGuideBrowser
{
    private static readonly TimeSpan Gap = TimeSpan.FromSeconds(1.5), Patience = TimeSpan.FromSeconds(90), OneFetch = TimeSpan.FromSeconds(40);

    private const int LargestPicture = 8_000_000;
    private static readonly HttpClient Outside = new(new Services.LiveHttp.AnswerLimit(new SocketsHttpHandler { UseCookies = false })) { Timeout = OneFetch };

    private readonly WebView2 _view = new();
    private bool _opened;
    private DateTimeOffset _last = DateTimeOffset.MinValue;

    public FrameworkElement View => this;

    /// <summary>開く前にブラウザーを整える（テストで、外につながずに架空のページを返す）。</summary>
    internal Action<CoreWebView2>? Prepare { get; init; }

    public Task<string> PageAsync(Uri url, CancellationToken ct) => Dispatcher.InvokeAsync(async () =>
    {
        await OpenAsync(ct);
        if (_last + Gap - DateTimeOffset.Now is var wait && wait > TimeSpan.Zero)
            await Task.Delay(wait, ct);
        var (status, text) = await FetchAsync(url, "r.text()", ct);
        _last = DateTimeOffset.Now;
        return status switch
        {
            200 => text,
            401 or 403 or 429 => throw new FormatException("サイトが読み取りを断りました。少し待ってから、もう一度読み直してください。"),
            404 or 410 => throw new FormatException("ページがなくなりました。"),
            _ => throw new HttpRequestException($"ページを開けませんでした（{status}）。"),
        };
    }).Task.Unwrap();

    public Task<byte[]?> PictureAsync(Uri url, CancellationToken ct) => Dispatcher.InvokeAsync(async () =>
    {
        if (!url.Host.Equals(new Uri(EventGuideFinder.HubUrl).Host, StringComparison.OrdinalIgnoreCase))
            return await OutsidePictureAsync(url, ct); // ほかのサイトの絵は、ページの中からは取れない
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            var (status, text) = await FetchAsync(url, "r.blob().then(b => b.type.startsWith('image/') && b.size < 8e6 ? new Promise((ok, no) => { const f = new FileReader(); f.onload = () => ok(f.result.slice(f.result.indexOf(',') + 1)); f.onerror = no; f.readAsDataURL(b); }) : '')", ct);
            return status == 200 && text.Length > 0 ? Convert.FromBase64String(text) : (byte[]?)null;
        }
        catch (Exception e) when (e is HttpRequestException or FormatException or TimeoutException)
        {
            return null;
        }
    }).Task.Unwrap();

    /// <summary>ほかのサイトに置いてある絵（ページに出ているもの）を、直に取る。取れなければ null。</summary>
    internal static async Task<byte[]?> OutsidePictureAsync(Uri url, CancellationToken ct, HttpClient? http = null)
    {
        if (url.Scheme != Uri.UriSchemeHttps || url.HostNameType != UriHostNameType.Dns || !url.Host.Contains('.'))
            return null; // 家の中の機器などへは、つながない
        try
        {
            using var answer = await (http ?? Outside).GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!answer.IsSuccessStatusCode || answer.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true || answer.Content.Headers.ContentLength > LargestPicture)
                return null;
            var bytes = await answer.Content.ReadAsByteArrayAsync(ct);
            return bytes.Length is > 0 and <= LargestPicture ? bytes : null;
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>特集のページを画面に開き、本文が出るまで待つ。</summary>
    private async Task OpenAsync(CancellationToken ct)
    {
        if (_opened)
            return;
        try
        {
            if (_view.CoreWebView2 is null)
            {
                Content = new BrowserFrame(_view);
                if (await environment() is not { } env)
                    throw new FormatException("ブラウザー（WebView2）の準備ができていません。少し待ってから、もう一度読み直してください。");
                await _view.EnsureCoreWebView2Async(env);
                var core = _view.CoreWebView2!;
                core.Settings.IsStatusBarEnabled = false;
                core.NewWindowRequested += (_, a) => a.Handled = true; // 読んでいる間は、別の窓を開かない
                core.DownloadStarting += (_, a) => a.Cancel = true;
                ExternalLaunch.OnlyWhenClicked(core);
                WebPageMenu.Attach(_view);
                Prepare?.Invoke(core);
            }
            _view.CoreWebView2!.Navigate(EventGuideFinder.HubUrl);
            for (var until = DateTimeOffset.Now + Patience; DateTimeOffset.Now < until;)
            {
                await Task.Delay(400, ct);
                if (await _view.CoreWebView2.ExecuteScriptAsync($"location.href.startsWith({JsonSerializer.Serialize(EventGuideFinder.HubUrl)}) && document.readyState === 'complete' && !!document.querySelector('main h1')") == "true")
                {
                    _opened = true;
                    return;
                }
            }
        }
        catch (Exception e) when (e is COMException or ArgumentException or ObjectDisposedException)
        {
            throw new FormatException("ブラウザー（WebView2）を使えませんでした：" + e.Message);
        }
        throw new FormatException("サイトのページが開きませんでした。つながっているか確かめて、もう一度読み直してください。");
    }

    /// <summary>開いているページの中から読む（同じサイトだけ）。</summary>
    private async Task<(int Status, string Text)> FetchAsync(Uri url, string body, CancellationToken ct)
    {
        var expression = $"fetch({JsonSerializer.Serialize(url.AbsoluteUri)}, {{ credentials: 'same-origin' }}).then(r => (r.ok ? Promise.resolve({body}) : Promise.resolve('')).then(t => JSON.stringify([r.status, t]))).catch(() => '[0,\"\"]')";
        try
        {
            var raw = await _view.CoreWebView2.CallDevToolsProtocolMethodAsync("Runtime.evaluate", JsonSerializer.Serialize(new { expression, awaitPromise = true, returnByValue = true })).WaitAsync(OneFetch, ct);
            using var answer = JsonDocument.Parse(raw);
            using var pair = JsonDocument.Parse(answer.RootElement.GetProperty("result").GetProperty("value").GetString()!);
            return (pair.RootElement[0].GetInt32(), pair.RootElement[1].GetString() ?? "");
        }
        catch (Exception e) when (e is COMException or JsonException or KeyNotFoundException or ArgumentNullException or InvalidOperationException)
        {
            throw new HttpRequestException("ページの中身を受け取れませんでした。", e);
        }
    }

    public void Dispose() => _view.Dispose();
}
