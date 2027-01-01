using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>hitomi.la の索引と作品の記録を、間隔を空けて読む（ADR 0031）。断られたら休む。題名は送らない。</summary>
internal sealed class HitomiReader
{
    /// <summary>1 つの答えの、いちばん大きいバイト数（番号の一覧が約 80 KB）。</summary>
    private const int Longest = 4 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly TimeSpan _gap;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private DateTimeOffset _last = DateTimeOffset.MinValue, _restUntil = DateTimeOffset.MinValue;

    public HitomiReader(HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null, TimeSpan? gap = null)
    {
        _http = new(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = Longest };
        _http.DefaultRequestHeaders.Referrer = new("https://hitomi.la/");
        (_now, _gap) = (now ?? (() => DateTimeOffset.Now), gap ?? TimeSpan.FromMilliseconds(500));
        Index = new(ReadAsync, _now);
    }

    public HitomiIndex Index { get; }

    /// <summary>断られたか、つながらなかったので休んでいる。</summary>
    public bool IsResting => _restUntil > _now();

    /// <summary>索引の形が変わって、読めなくなった。アプリを開き直すまで読まない。</summary>
    public bool IsBroken { get; set; }

    /// <summary>作品の記録。消えていれば null。</summary>
    public async Task<HitomiGallery?> GalleryAsync(int id, CancellationToken ct)
    {
        try { return HitomiPages.ParseGallery(Encoding.UTF8.GetString(await ReadAsync(HitomiPages.GalleryUrl($"{id}", null), null, ct))); }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    private async Task<byte[]> ReadAsync(string url, (long From, long To)? range, CancellationToken ct)
    {
        await _turn.WaitAsync(ct);
        try
        {
            if (IsResting)
                throw new HttpRequestException("hitomi.la は休んでいます。");
            if (_last + _gap - _now() is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (range is { } r)
                request.Headers.Range = new RangeHeaderValue(r.From, r.To);
            using var answer = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (answer.StatusCode != HttpStatusCode.NotFound && !answer.IsSuccessStatusCode)
                _restUntil = _now() + (answer.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1));
            answer.EnsureSuccessStatusCode();
            if (range is not null && answer.StatusCode != HttpStatusCode.PartialContent)
                throw new FormatException("hitomi.la の索引の一部だけを読めませんでした。"); // 全部（数百 MB）を取りに行かない
            await answer.Content.LoadIntoBufferAsync(Longest, ct);
            return await answer.Content.ReadAsByteArrayAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException { StatusCode: null } || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            if (!IsResting)
                _restUntil = _now() + TimeSpan.FromMinutes(30);
            throw ex as HttpRequestException ?? new HttpRequestException("hitomi.la から返事がありませんでした。", ex);
        }
        finally
        {
            _last = _now();
            _turn.Release();
        }
    }
}
