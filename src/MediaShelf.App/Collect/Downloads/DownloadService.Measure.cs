using System.Globalization;
using System.Text.Json;
using MediaShelf.Collecting;
using Microsoft.Web.WebView2.Core;

namespace MediaShelf.App.Collect.Downloads;

// サイトにある作品の、長さ・容量・ページ数を調べる（もう持っているものと比べるため。保存はしない。2027-01-01）
public sealed partial class DownloadService
{
    /// <summary>保存する前にページ数が分かるサイトか。</summary>
    internal bool CountsPages(string source) => source == Sources.Hitomi;

    /// <summary>保存する前に容量が分かるサイトか（hitomi.la は、保存するときにページの中で絵を集めて zip を作るので分からない）。</summary>
    internal bool CanMeasure(string source) => source == Sources.Rule34Video && environment is not null;

    internal async Task<int?> ReadPagesAsync(string source, string id, string? thumb, CancellationToken ct) =>
        await ReadHitomiAsync(id, thumb, ct) is { Pages.Count: > 0 } gallery ? gallery.Pages.Count : null;

    /// <summary>hitomi.la の作品の記録を取ってくるところ（テストで差し替える）。</summary>
    internal Func<string, CancellationToken, Task<string?>> HitomiGetter { get; set; } = (url, ct) => ThumbnailCache.ReadTextAsync(url, "https://hitomi.la/", ct);

    /// <summary>hitomi.la の作品の記録。読めなければ（hitomi.la にない作品も）null。</summary>
    internal async Task<HitomiGallery?> ReadHitomiAsync(string id, string? thumb, CancellationToken ct) =>
        await HitomiGetter(HitomiPages.GalleryUrl(id, thumb), ct) is { } script ? HitomiPages.ParseGallery(script) : null;

    /// <summary>hitomi.la の題名（番号 → 題名）。e-hentai で見つけた作品に使う。hitomi.la にないものと、しばらく待っても読めないものは入らない。</summary>
    internal async Task<IReadOnlyDictionary<string, string>> ReadHitomiTitlesAsync(IEnumerable<string> ids)
    {
        var titles = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        try
        {
            await Parallel.ForEachAsync(ids.Distinct(), new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = limit.Token }, async (id, ct) =>
            {
                if (await ReadHitomiAsync(id, null, ct) is { Title: { } title }) titles[id] = title;
            });
        }
        catch (OperationCanceledException) { }
        return titles;
    }

    /// <summary>動画の長さ（秒）。ページの印（og）か、動画の部品から。</summary>
    internal const string VideoSecondsScript = """
        (() => {
          const meta = document.querySelector('meta[property="video:duration"], meta[property="og:video:duration"], meta[itemprop="duration"]')?.content || '';
          if (/^\d+(\.\d+)?$/.test(meta)) return +meta;
          const iso = (meta + ' ' + [...document.querySelectorAll('script[type="application/ld+json"]')].map((s) => s.textContent).join(' ')).match(/PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?/);
          if (iso && (iso[1] || iso[2] || iso[3])) return (+iso[1] || 0) * 3600 + (+iso[2] || 0) * 60 + (+iso[3] || 0);
          const d = document.querySelector('video')?.duration;
          return Number.isFinite(d) && d > 0 ? d : 0;
        })()
        """;

    /// <summary>作品のページを見えないブラウザで開き、いちばん高い画質の容量と長さを調べる。保存を始めて、大きさが届いたところでやめる。読めなければ null。</summary>
    internal async Task<SiteCopy?> MeasureAsync(string source, string url, CancellationToken ct)
    {
        if (!CanMeasure(source) || !Sources.TryParseUrl(url, out var parsed, out _) || parsed != source) return null;
        CoreWebView2Controller? controller = null;
        try
        {
            controller = await environment!.CreateCoreWebView2ControllerAsync(hostWindow);
            controller.IsVisible = true;
            controller.Bounds = new System.Drawing.Rectangle(-4000, -4000, 1280, 900);
            var core = controller.CoreWebView2;
            core.IsMuted = true;
            core.Settings.AreDefaultScriptDialogsEnabled = false;
            core.NewWindowRequested += (_, a) => a.Handled = true;
            ExternalLaunch.BlockAll(core);
            var size = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
            core.DownloadStarting += (_, a) =>
            {
                size.TrySetResult((long)(a.DownloadOperation.TotalBytesToReceive ?? 0));
                a.Cancel = true;
            };
            await NavigateAsync(core, url, ct);
            var (href, quality) = await FindRule34LinkAsync(core, ct);
            var seconds = double.TryParse(await core.ExecuteScriptAsync(VideoSecondsScript), CultureInfo.InvariantCulture, out var s) && s > 0 ? s : 0;
            core.Navigate(href);
            var bytes = await size.Task.WaitAsync(PageTimeout, ct);
            Log($"容量を調べた {Short(url)} → {bytes:N0} バイト・{quality}p・{seconds:0} 秒");
            return new(seconds > 0 ? TimeSpan.FromSeconds(seconds) : null, null, bytes > 0 ? bytes : null, quality);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or JsonException or System.Runtime.InteropServices.COMException)
        {
            Log($"容量を調べる 失敗 {Short(url)}：{ex.GetType().Name} {ex.Message}");
            return null;
        }
        finally
        {
            controller?.Close();
        }
    }
}
