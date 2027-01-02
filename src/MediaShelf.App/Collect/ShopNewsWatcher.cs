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

    private readonly ShopNewsStore _store;
    private readonly string _pictures;
    private readonly HttpClient _http;
    private readonly Func<DateTimeOffset> _now;
    private readonly ShopReader _reader;

    public ShopNewsWatcher(string dataDirectory, HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null, TimeSpan? gap = null)
    {
        _store = new(Path.Combine(dataDirectory, FileName));
        _pictures = Path.Combine(CollectView.CollectFolder(dataDirectory), PictureFolder);
        _http = CreateClient(handler);
        _now = now ?? (() => DateTimeOffset.Now);
        _reader = new(_http, _now, gap);
    }

    /// <summary>店のページを読むときの名乗り方。</summary>
    internal static HttpClient CreateClient(HttpMessageHandler? handler = null)
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaShelf/{typeof(ShopNewsWatcher).Assembly.GetName().Version?.ToString(3) ?? "0"} (personal library; new item check)");
        return http;
    }

    /// <summary>店のページを読むもの（DLsite の情報を調べるときも使い、店ごとの間隔を合わせる）。</summary>
    internal ShopReader Reader => _reader;

    public IReadOnlyList<ShopNewsItem> Items() => _store.Items(_now());

    public void MarkSeen(IReadOnlyCollection<ShopNewsItem> items) => _store.MarkSeen(items);

    /// <summary>保存してある絵（なければ null）。</summary>
    public string? PictureOf(ShopNewsItem item) => item.File is { } file && Path.Combine(_pictures, file) is var path && File.Exists(path) ? path : null;

    /// <summary>
    /// 読むころのページを読む（店ごとに並べて進める）。新しい品を見つけるたびに found を呼ぶ。見つけた数を返す。
    /// 1 つのページを読めなくても、ほかは続ける。店が休みになったら、その店の残りは次の回に回す。
    /// </summary>
    /// <param name="left">残りのページの数（1 ページごと。呼んだスレッドで呼ぶ）。</param>
    public async Task<int> CheckAsync(IReadOnlyList<string> accounts, bool adult, Action? found, CancellationToken ct, Action<int>? left = null)
    {
        var pages = accounts.SelectMany(a => Shops.PagesOf(a, adult).Select(p => (Account: a, Page: p))).DistinctBy(p => p.Page.Key)
            .Where(p => _store.IsDue(p.Page.Key, _now())).GroupBy(p => p.Page.Shop).Select(g => (g.Key, Pages: g.ToList())).ToList();
        var rest = pages.Sum(p => p.Pages.Count);
        left?.Invoke(rest);
        var counts = await Task.WhenAll(pages.Select(async shop =>
        {
            var (count, done) = (0, 0);
            foreach (var (account, page) in shop.Pages)
            {
                if (_reader.IsResting(shop.Key))
                {
                    left?.Invoke(rest -= shop.Pages.Count - done); // この店の残りは、次の回
                    break;
                }
                if (done++ > 0)
                    left?.Invoke(--rest);
                if (await _reader.ReadAsync(page, ct) is not { } html)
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

    /// <summary>まだ探していない作者の店を自動で探し、本人のものと分かった店をアカウントに足す（<see cref="ShopFinder"/>）。</summary>
    public Task<ShopFill> FillAsync(Store store, bool adult, Action<CreatorSummary, IReadOnlyList<AccountRef>> added, CancellationToken ct) =>
        new ShopFinder(_reader.ReadAsync).FillAsync(store, adult, _reader.IsResting, added, ct);

    /// <summary>作者の名前（サークル名・別名義も）で、店ごとにサークルを探す（読み終えた店から渡す）。</summary>
    public async Task SearchAsync(IReadOnlyList<string> names, bool adult, Action<ShopSearch> found, CancellationToken ct) =>
        await Task.WhenAll(names.SelectMany(n => Shops.SearchPages(n, adult)).DistinctBy(p => p.Url).GroupBy(p => p.Shop).Select(async shop =>
        {
            var pages = new List<(ShopPage, string)>();
            var failed = false;
            foreach (var page in shop)
                if (await _reader.ReadAsync(page, ct) is { Length: > 0 } html && !Shops.AsksAge(page, html))
                    pages.Add((page, html));
                else
                    failed = true;
            var circles = await Task.Run(() => Shops.CirclesOn(names, pages), ct);
            ct.ThrowIfCancellationRequested();
            found(new(shop.Key, circles, failed && circles.Count == 0));
        }));

    /// <summary>新しい品の絵を 1 枚だけ取っておく（取れなくても、題名で出せるので何もしない）。</summary>
    private async Task SavePictureAsync(ShopItem item, CancellationToken ct)
    {
        if (item.Picture is not { } url || !item.Id.All(char.IsAsciiLetterOrDigit))
            return;
        var file = $"{item.Shop}-{item.Id}.img";
        if (await DownloadPictureAsync(url, Path.Combine(_pictures, file), ct))
            _store.SetFile(item, file);
    }

    /// <summary>絵を 1 枚保存する。取れなければ false。</summary>
    internal async Task<bool> DownloadPictureAsync(string url, string path, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.Ordinal) != true
                || response.Content.Headers.ContentLength > LongestPicture)
                return false;
            await response.Content.LoadIntoBufferAsync(LongestPicture, ct);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, await response.Content.ReadAsByteArrayAsync(ct), ct);
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or IOException or UnauthorizedAccessException or InvalidOperationException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return false;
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
