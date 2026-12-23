using System.IO;
using System.Net;
using System.Net.Http;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>1 つの店で作者を探した結果。</summary>
/// <param name="Failed">店につながらない・断られた（見つからないのとは分けて出す）。</param>
public sealed record ShopSearch(string Shop, IReadOnlyList<ShopCircle> Circles, bool Failed);

/// <summary>
/// 作者の新作（docs/spec/authors-collect.md）。作者に登録した店（BOOTH・DLsite・メロンブックス・とらのあな）のサークルのページを 1 日に 1 回読み、
/// 前になかった品を shop-news.json に覚える。読むのは誰でも見られるページだけで、同じ店へは続けて聞かない（DLsite は 10 秒、ほかは 5 秒空ける）。
/// 混んでいると言われたら 1 時間、断られたら 1 日、その店を休む。
/// </summary>
internal sealed class ShopNewsWatcher
{
    public const string FileName = "shop-news.json";

    /// <summary>絵を置くフォルダー（collect の下）。</summary>
    public const string PictureFolder = "shop-pictures";

    private const int LongestPicture = 8 * 1024 * 1024;

    private sealed class Door(TimeSpan gap)
    {
        public TimeSpan Gap { get; } = gap;
        public SemaphoreSlim Turn { get; } = new(1, 1);
        public DateTimeOffset Last = DateTimeOffset.MinValue, RestUntil = DateTimeOffset.MinValue;
    }

    private readonly ShopNewsStore _store;
    private readonly string _pictures;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly Dictionary<string, Door> _doors;

    public ShopNewsWatcher(string dataDirectory, HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null, TimeSpan? gap = null)
    {
        _store = new(Path.Combine(dataDirectory, FileName));
        _pictures = Path.Combine(CollectView.CollectFolder(dataDirectory), PictureFolder);
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaShelf/{typeof(ShopNewsWatcher).Assembly.GetName().Version?.ToString(3) ?? "0"} (personal library; new item check)");
        _now = now ?? (() => DateTimeOffset.Now);
        _doors = Shops.All.ToDictionary(s => s, s => new Door(gap ?? Shops.GapOf(s)));
    }

    public IReadOnlyList<ShopNewsItem> Items() => _store.Items(_now());

    public void MarkSeen(IReadOnlyCollection<ShopNewsItem> items) => _store.MarkSeen(items);

    /// <summary>保存してある絵（なければ null）。</summary>
    public string? PictureOf(ShopNewsItem item) => item.File is { } file && Path.Combine(_pictures, file) is var path && File.Exists(path) ? path : null;

    /// <summary>
    /// 読むころのページを読む（店ごとに並べて進める）。新しい品を見つけるたびに found を呼ぶ。見つけた数を返す。
    /// 1 つのページを読めなくても、ほかは続ける。店が休みになったら、その店の残りは次の回に回す。
    /// </summary>
    public async Task<int> CheckAsync(IReadOnlyList<string> accounts, bool adult, Action? found, CancellationToken ct)
    {
        var pages = accounts.SelectMany(a => Shops.PagesOf(a, adult).Select(p => (Account: a, Page: p))).DistinctBy(p => p.Page.Key)
            .Where(p => _store.IsDue(p.Page.Key, _now())).GroupBy(p => p.Page.Shop);
        var counts = await Task.WhenAll(pages.Select(async shop =>
        {
            var count = 0;
            foreach (var (account, page) in shop)
            {
                if (_doors[shop.Key].RestUntil > _now())
                    break;
                if (await ReadAsync(page, ct) is not { } html)
                    continue;
                var fresh = await Task.Run(() => _store.Put(page, account, Shops.ItemsOn(page, html), _now()), ct);
                if (fresh.Count == 0)
                    continue;
                foreach (var item in fresh)
                    await SavePictureAsync(item.Item, ct);
                count += fresh.Count;
                found?.Invoke();
            }
            return count;
        }));
        await Task.Run(DropOldPictures, ct);
        return counts.Sum();
    }

    /// <summary>作者の名前で、店ごとにサークルを探す（読み終えた店から渡す）。</summary>
    public async Task SearchAsync(string name, bool adult, Action<ShopSearch> found, CancellationToken ct) =>
        await Task.WhenAll(Shops.SearchPages(name, adult).GroupBy(p => p.Shop).Select(async shop =>
        {
            var pages = new List<(ShopPage, string)>();
            var failed = false;
            foreach (var page in shop)
                if (await ReadAsync(page, ct) is { Length: > 0 } html && !Shops.AsksAge(page, html))
                    pages.Add((page, html));
                else
                    failed = true;
            var circles = await Task.Run(() => Shops.CirclesOn(name, pages), ct);
            ct.ThrowIfCancellationRequested();
            found(new(shop.Key, circles, failed && circles.Count == 0));
        }));

    /// <summary>ページを読む。つながらない・休んでいるときは null、ページがなければ空の文字。</summary>
    private async Task<string?> ReadAsync(ShopPage page, CancellationToken ct)
    {
        var door = _doors[page.Shop];
        await door.Turn.WaitAsync(ct);
        try
        {
            if (door.RestUntil > _now())
                return null;
            if (door.Last + door.Gap - _now() is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait, ct);
            using var request = new HttpRequestMessage(HttpMethod.Get, page.Url);
            if (page.Cookie is { } cookie)
                request.Headers.Add("Cookie", cookie);
            using var response = await _http.SendAsync(request, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound or HttpStatusCode.Gone:
                    return ""; // 一般向けか成人向けのどちらかにしか、ページのないサークルもある
                case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable:
                    var asked = response.Headers.RetryAfter is { } after ? after.Delta ?? after.Date - DateTimeOffset.Now ?? TimeSpan.Zero : TimeSpan.Zero;
                    door.RestUntil = _now() + (asked > TimeSpan.FromHours(1) ? asked : TimeSpan.FromHours(1));
                    return null;
                case HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized:
                    door.RestUntil = _now() + TimeSpan.FromDays(1);
                    return null;
                default:
                    return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
            }
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            door.Last = _now();
            door.Turn.Release();
        }
    }

    /// <summary>新しい品の絵を 1 枚だけ取っておく（取れなくても、題名で出せるので何もしない）。</summary>
    private async Task SavePictureAsync(ShopItem item, CancellationToken ct)
    {
        if (item.Picture is not { } url || !item.Id.All(char.IsAsciiLetterOrDigit))
            return;
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true
                || response.Content.Headers.ContentLength > LongestPicture)
                return;
            await response.Content.LoadIntoBufferAsync(LongestPicture, ct);
            var file = $"{item.Shop}-{item.Id}.img";
            Directory.CreateDirectory(_pictures);
            await File.WriteAllBytesAsync(Path.Combine(_pictures, file), await response.Content.ReadAsByteArrayAsync(ct), ct);
            _store.SetFile(item, file);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            // 次の品へ
        }
    }

    /// <summary>もう出さない品の絵を消す（このフォルダーには、自分で保存した絵しかない）。</summary>
    private void DropOldPictures()
    {
        if (!Directory.Exists(_pictures))
            return;
        var used = Items().Select(i => i.File).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(_pictures, "*.img").Where(p => !used.Contains(Path.GetFileName(p))).ToList())
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // 次に調べたときに消す
            }
        }
    }
}
