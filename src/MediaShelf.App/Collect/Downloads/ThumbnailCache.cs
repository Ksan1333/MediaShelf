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
    const long MaxBytes = 5 << 20;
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

    /// <summary>before より前に取った絵を消す。</summary>
    internal static void Prune(string folder, DateTime before)
    {
        try
        {
            if (!Directory.Exists(folder))
                return;
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.img"))
            {
                if (file.LastWriteTimeUtc < before)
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
        await FetchAsync(source, id, imageUrl, referer) is { } path ? Load(path) : null;

    /// <summary>未取得なら取得して保存し、その場所を返す（画像は開かない。スマホから見る画面には、ファイルのまま渡す）。取得できなければ null。</summary>
    public async Task<string?> FetchAsync(string source, string id, string? imageUrl, string? referer)
    {
        if (id.Length == 0) return null;
        var path = PathFor(source, id);
        if (File.Exists(path)) return path;
        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) return null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            if (Uri.TryCreate(referer, UriKind.Absolute, out var r)) request.Headers.Referrer = r;
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode) return null;
            if (response.Content.Headers.ContentType?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) != true) return null;
            if (response.Content.Headers.ContentLength > MaxBytes) return null;
            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > MaxBytes) return null;
            Directory.CreateDirectory(folder);
            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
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
