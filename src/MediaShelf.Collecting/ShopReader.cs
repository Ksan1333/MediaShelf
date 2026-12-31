using System.Net;

namespace MediaShelf.Collecting;

/// <summary>店の答え。</summary>
/// <param name="Text">ページの中身。つながらない・休んでいる・断られたときは null、ページがなければ空の文字。</param>
/// <param name="IsRefused">このページを断られた（403・401）。つながらない・混んでいる・もう休んでいるときは false。</param>
public readonly record struct ShopReading(string? Text, bool IsRefused = false);

/// <summary>
/// 店のページを読む。同じ店へは続けて聞かない（DLsite は 10 秒、ほかは 5 秒空ける）。混んでいると言われたら 1 時間、断られたら 1 日、その店を休む。
/// </summary>
public sealed class ShopReader(HttpClient http, Func<DateTimeOffset>? now = null, TimeSpan? gap = null)
{
    private sealed class Door(TimeSpan gap)
    {
        public TimeSpan Gap { get; } = gap;
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public DateTimeOffset Last = DateTimeOffset.MinValue, RestUntil = DateTimeOffset.MinValue;
    }

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly Dictionary<string, Door> _doors = Shops.All.ToDictionary(s => s, s => new Door(gap ?? Shops.GapOf(s)));

    public bool IsResting(string shop) => _doors[shop].RestUntil > _now();

    /// <summary>ページを読む。つながらない・休んでいるときは null、ページがなければ空の文字。</summary>
    public async Task<string?> ReadAsync(ShopPage page, CancellationToken ct) => (await AskAsync(page, ct)).Text;

    /// <summary>ページを読む。断られたのか、つながらない・混んでいるだけなのかも分かる。</summary>
    public async Task<ShopReading> AskAsync(ShopPage page, CancellationToken ct)
    {
        var door = _doors[page.Shop];
        await door.Turn.WaitAsync(ct);
        try
        {
            if (door.RestUntil > _now())
                return default;
            if (door.Last + door.Gap - _now() is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
            if (page.Cookie is { } cookie)
                request.Headers.Add("Cookie", cookie);
            using var response = await http.SendAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                    return new(""); // 一般向けか成人向けのどちらかにしか、ページのないサークルもある
                case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable:
                    var asked = response.Headers.RetryAfter is { } after ? after.Delta ?? after.Date - DateTimeOffset.Now ?? TimeSpan.Zero : TimeSpan.Zero;
                    door.RestUntil = _now() + (asked > TimeSpan.FromHours(1) ? asked : TimeSpan.FromHours(1));
                    return default;
                case HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized:
                    door.RestUntil = _now() + TimeSpan.FromDays(1);
                    return new(null, IsRefused: true);
                default:
                    return response.IsSuccessStatusCode ? new(await response.Content.ReadAsStringAsync(ct)) : default;
            }
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return default;
        }
        finally
        {
            door.Last = _now();
            door.Turn.Release();
        }
    }
}
