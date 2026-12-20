using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace MediaShelf.App.Services;

/// <summary>
/// 地図の絵（OpenStreetMap のタイル）。https://operations.osmfoundation.org/policies/tiles/ の決まりに合わせる:
/// 見えている所だけを取る・先に取っておかない・アプリの名前を名乗る・取ったものは言われた期限まで手元のものを使う。
/// 送るのはタイルの番号だけで、写真の場所は送らない。
/// </summary>
public sealed class MapTiles(string folder, HttpMessageHandler? handler = null, Func<DateTimeOffset>? now = null) : IDisposable
{
    /// <summary>手元に置く上限と、超えたときに減らす量。</summary>
    internal const long MaxBytes = 500L << 20, TrimTo = 400L << 20;

    /// <summary>期限が書いてなければ、この間は取り直さない。</summary>
    private static readonly TimeSpan DefaultAge = TimeSpan.FromDays(7);

    private readonly Func<DateTimeOffset> _now = now ?? (static () => DateTimeOffset.UtcNow);
    private readonly HttpClient _http = CreateClient(handler);
    private readonly SemaphoreSlim _turn = new(4, 4);
    private DateTimeOffset _restUntil = DateTimeOffset.MinValue;

    /// <summary>ふだんの置き場所（%LOCALAPPDATA%\MediaShelf-cache\tiles）。</summary>
    public static string DefaultFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelf-cache", "tiles");

    /// <summary>取れなくて休んでいる（つながらない・断られた）。</summary>
    public bool IsResting => _restUntil > _now();

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        var http = new HttpClient(handler ?? new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        {
            Timeout = TimeSpan.FromSeconds(20),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"MediaShelf/{typeof(MapTiles).Assembly.GetName().Version?.ToString(3) ?? "0"} (personal photo library; interactive map)");
        return http;
    }

    /// <summary>1 枚の絵（PNG）。手元にあればそれを、期限が切れていれば確かめ直して返す。取れなければ、古いものか null。</summary>
    /// <param name="wanted">順番を待っている間に画面から出たら、取りに行かない。</param>
    public async Task<byte[]?> GetAsync(int zoom, int x, int y, Func<bool> wanted)
    {
        var path = Path.Combine(folder, zoom.ToString(CultureInfo.InvariantCulture), x.ToString(CultureInfo.InvariantCulture), $"{y}.png");
        var kept = await Task.Run(() => Read(path)).ConfigureAwait(false);
        if (kept is { } fresh && fresh.Until > _now() || IsResting)
            return kept?.Image;
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!wanted() || IsResting)
                return kept?.Image;
            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://tile.openstreetmap.org/{zoom}/{x}/{y}.png");
            if (kept is { Tag: { } known } && EntityTagHeaderValue.TryParse(known, out var tag))
                request.Headers.IfNoneMatch.Add(tag);
            using var response = await _http.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && kept is { } same)
            {
                Write(path, same with { Until = UntilOf(response), Tag = response.Headers.ETag?.ToString() ?? same.Tag });
                return same.Image;
            }
            if (!response.IsSuccessStatusCode)
            {
                // 断られた・混んでいる: 言われた時間（なければ 5 分）休む。ない絵（404）は、次のものへ
                if (response.StatusCode != HttpStatusCode.NotFound)
                    _restUntil = _now() + (response.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(5));
                return kept?.Image;
            }
            var image = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (response.Headers.CacheControl?.NoStore != true)
                Write(path, new(image, UntilOf(response), response.Headers.ETag?.ToString()));
            return image;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            _restUntil = _now() + TimeSpan.FromSeconds(30); // つながっていない: 1 枚ずつ待たずに、少し置いてから
            return kept?.Image;
        }
        finally
        {
            _turn.Release();
        }
    }

    private DateTimeOffset UntilOf(HttpResponseMessage response) =>
        response.Headers.CacheControl?.MaxAge is { } age ? _now() + age - (response.Headers.Age ?? TimeSpan.Zero) : response.Content.Headers.Expires ?? _now() + DefaultAge;

    private sealed record Kept(byte[] Image, DateTimeOffset Until, string? Tag);

    /// <summary>絵の隣に、期限と印を 1 行ずつ書いておく（y.txt）。</summary>
    private static string NoteOf(string path) => Path.ChangeExtension(path, ".txt");

    private static Kept? Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;
            var note = File.Exists(NoteOf(path)) ? File.ReadAllLines(NoteOf(path)) : [];
            var until = note.Length > 0 && DateTimeOffset.TryParse(note[0], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : DateTimeOffset.MinValue;
            return new(File.ReadAllBytes(path), until, note.Length > 1 && note[1].Length > 0 ? note[1] : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void Write(string path, Kept tile)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, tile.Image);
            File.WriteAllLines(NoteOf(path), [tile.Until.ToString("O", CultureInfo.InvariantCulture), tile.Tag ?? ""]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 置けなくても、絵は出せる
        }
    }

    /// <summary>上限を超えていたら、古いものから消す（地図を開いたときに裏で 1 回）。</summary>
    internal void Trim(long most = MaxBytes, long to = TrimTo)
    {
        try
        {
            if (!Directory.Exists(folder))
                return;
            var files = new DirectoryInfo(folder).EnumerateFiles("*.png", SearchOption.AllDirectories).Select(f => (f.FullName, f.Length, f.LastWriteTimeUtc)).ToList();
            var total = files.Sum(f => f.Length);
            if (total <= most)
                return;
            foreach (var (name, length, _) in files.OrderBy(f => f.LastWriteTimeUtc))
            {
                if (total <= to)
                    break;
                File.Delete(name);
                File.Delete(NoteOf(name));
                total -= length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 次に開いたときに、もう一度
        }
    }

    public void Dispose() => _http.Dispose();
}
