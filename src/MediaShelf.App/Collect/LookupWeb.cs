using System.IO;
using System.Net;
using System.Net.Http;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 国立国会図書館サーチと Wikipedia に聞くところ。新刊の検知と、題名と作者を調べる処理が 1 つを分け合い、合わせて
/// 国立国会図書館サーチへは 20 秒に 1 回まで、Wikipedia へは 3 秒に 1 回までにする。429（回数の制限）や 503 が来たら、言われた時間だけ待って聞き直し
/// （Wikipedia は、続けて聞くとすぐ返す。決まりがなければ 1 分）、それでもだめなとき・長く待つよう言われたときは、その相手は 1 時間休む。
/// </summary>
internal sealed class LookupWeb
{
    /// <summary>これより長く待つよう言われたら、その場では待たずに休む。</summary>
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(2);

    private sealed class Host(TimeSpan gap, TimeSpan defaultWait)
    {
        /// <summary>待つ時間を言われなかったとき。</summary>
        public TimeSpan DefaultWait { get; } = defaultWait;
        public TimeSpan Gap { get; } = gap;
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public DateTimeOffset Last = DateTimeOffset.MinValue, RestUntil = DateTimeOffset.MinValue;
    }

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly Host _ndl, _wikipedia;

    public LookupWeb(HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null, TimeSpan? ndlGap = null, TimeSpan? wikipediaGap = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaShelf/{typeof(LookupWeb).Assembly.GetName().Version?.ToString(3) ?? "0"} (personal library; title and new volume check)");
        _now = now ?? (() => DateTimeOffset.Now);
        _ndl = new(ndlGap ?? TimeSpan.FromSeconds(20), TimeSpan.FromHours(1));
        _wikipedia = new(wikipediaGap ?? TimeSpan.FromSeconds(3), TimeSpan.FromMinutes(1));
    }

    public DateTimeOffset Now => _now();

    /// <summary>休んでいる相手がいるか（どちらかが休んでいれば、調べきれない）。</summary>
    public bool IsResting => RestUntil > _now();

    public DateTimeOffset RestUntil => _ndl.RestUntil > _wikipedia.RestUntil ? _ndl.RestUntil : _wikipedia.RestUntil;

    /// <summary>本を引く。つながらない・休んでいるときは null。</summary>
    public async Task<IReadOnlyList<BookRecord>?> BooksAsync(Uri url, CancellationToken ct)
    {
        if (await GetAsync(_ndl, url, ct) is not { } xml) return null;
        try { return NewReleases.ParseNdl(xml); }
        catch (System.Xml.XmlException) { return null; }
    }

    public Task<string?> WikipediaAsync(Uri url, CancellationToken ct) => GetAsync(_wikipedia, url, ct);

    private async Task<string?> GetAsync(Host host, Uri url, CancellationToken ct)
    {
        await host.Turn.WaitAsync(ct);
        try
        {
            if (_now() < host.RestUntil) return null;
            for (var attempt = 0; ; attempt++)
            {
                var wait = host.Last + host.Gap - _now();
                if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                host.Last = _now();
                using var response = await _http.GetAsync(url, ct);
                if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
                    return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
                var asked = response.Headers.RetryAfter is { } after ? after.Delta ?? after.Date - DateTimeOffset.Now ?? host.DefaultWait : host.DefaultWait;
                if (asked > LongestWait || attempt >= 3)
                {
                    host.RestUntil = _now() + (asked > TimeSpan.FromHours(1) ? asked : TimeSpan.FromHours(1));
                    return null;
                }
                if (asked > TimeSpan.Zero) await Task.Delay(asked, ct);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            host.Turn.Release();
        }
    }
}
