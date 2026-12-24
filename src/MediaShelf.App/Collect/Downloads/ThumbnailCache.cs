using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// ダウンロード一覧に出すサムネイルを、データフォルダの thumbs に「提供元-ID」の名前で保存しておく。
/// 画像は利用者が見ていたページのサムネイル（または作品ページの og:image）だけを、そのページを Referer にして1枚取得する。
/// </summary>
public sealed class ThumbnailCache(string folder)
{
    const long MaxBytes = 5 << 20, MaxTeaserBytes = 12 << 20;
    static readonly HttpClient http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return c;
    }

    /// <summary>サイトの作品を並べて見るための絵（保存していない作品の分も入るので、別の場所に置き、数日で消す）。</summary>
    public ThumbnailCache Browsing => field ??= OpenBrowsing();

    private ThumbnailCache OpenBrowsing()
    {
        var pages = Path.Combine(folder, "pages");
        _ = Task.Run(() => Prune(pages, DateTime.UtcNow.AddDays(-3)));
        return new ThumbnailCache(pages);
    }

    /// <summary>before より前に取った絵・短い動画を消す。</summary>
    internal static void Prune(string folder, DateTime before)
    {
        try
        {
            if (!Directory.Exists(folder))
                return;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            {
                if (file.LastWriteTimeUtc < before && file.Extension is ".img" or ".mp4" or ".part")
                    file.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // 次に開いたときに消す
    }

    public string PathFor(string source, string id) => Path.Combine(folder, $"{source}-{id}.img");

    /// <summary>控えのある絵のファイルの名前（何千件もあるかどうかを 1 つずつ聞かずに済むように）。裏で呼ぶ。</summary>
    public HashSet<string> Names() =>
        Directory.Exists(folder) ? [.. Directory.EnumerateFiles(folder, "*.img").Select(f => Path.GetFileName(f))] : [];

    /// <summary>キャッシュ済みなら読み込んだ画像を返す。</summary>
    public ImageSource? TryLoad(string source, string id) =>
        id.Length == 0 ? null : Load(PathFor(source, id));

    /// <summary>未取得なら取得して保存し、画像を返す。取得できなければ null。</summary>
    public async Task<ImageSource?> GetAsync(string source, string id, string? imageUrl, string? referer) =>
        await FetchAsync(source, id, imageUrl, referer) is { } path ? await Task.Run(() => Load(path)) : null;

    /// <summary>未取得なら取得して保存し、その場所を返す（画像は開かない。スマホから見る画面には、ファイルのまま渡す）。取得できなければ null。</summary>
    public async Task<string?> FetchAsync(string source, string id, string? imageUrl, string? referer)
    {
        if (id.Length == 0) return null;
        return await FetchFileAsync(PathFor(source, id), imageUrl, referer, "image/", MaxBytes, CancellationToken.None);
    }

    /// <summary>名前（拡張子つき）を決めて、絵を 1 枚保存する。未取得なら取得し、その場所を返す。取得できなければ null。</summary>
    public async Task<string?> FetchNamedAsync(string name, string url, string referer, CancellationToken ct) =>
        await FetchFileAsync(Path.Combine(folder, name), url, referer, "image/", MaxBytes, ct);

    /// <summary>作品に乗せたときに流す短い動画。未取得なら取得して保存し、その場所を返す。取得できなければ null。</summary>
    public async Task<string?> FetchTeaserAsync(string source, string id, string? url, string? referer, CancellationToken ct) =>
        id.Length == 0 ? null : await FetchFileAsync(Path.Combine(folder, $"{source}-{id}.mp4"), url, referer, "video/", MaxTeaserBytes, ct);

    /// <summary>読めなかった控えを捨てる（次は取り直す）。</summary>
    public void Forget(string source, string id)
    {
        try { File.Delete(PathFor(source, id)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>小さい文字のファイルを読む（控えは残さない）。読めなければ null。</summary>
    public static async Task<string?> ReadTextAsync(string url, string referer, CancellationToken ct)
    {
        using var limit = LimitOf(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Referrer = new Uri(referer);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxBytes) return null;
            return await response.Content.ReadAsStringAsync(limit.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
        {
            return null;
        }
    }

    /// <summary>HttpClient の時間制限は返事の始まりまでしか効かないので、中身が届かなくなったものもやめる。</summary>
    private static CancellationTokenSource LimitOf(CancellationToken ct)
    {
        var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        return limit;
    }

    private static async Task<string?> FetchFileAsync(string path, string? url, string? referer, string type, long most, CancellationToken ct)
    {
        if (File.Exists(path)) return path;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        using var limit = LimitOf(ct);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (Uri.TryCreate(referer, UriKind.Absolute, out var r)) request.Headers.Referrer = r;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentType?.MediaType?.StartsWith(type, StringComparison.OrdinalIgnoreCase) != true) return null;
            if (response.Content.Headers.ContentLength > most) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync(limit.Token);
            if (bytes.Length == 0 || bytes.Length > most) return null;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // 書きかけのファイルを、取り終えた控えと見間違えないように、書き終えてから名前を変える
            var part = $"{path}.{Guid.NewGuid():N}.part";
            await File.WriteAllBytesAsync(part, bytes, CancellationToken.None);
            File.Move(part, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>ファイルをロックせずに読み込む。読めない形式（Windows に AVIF などの拡張機能がない場合）なら null。</summary>
    static ImageSource? Load(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache; // 同じ場所に取り直したら、新しいほうを出す
            image.DecodePixelWidth = 240;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or FileFormatException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }
}
