using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// 画面（MediaShelf Go。src/MediaShelf.Server/web/）を exe に埋め込んで返す。iPhone・別の PC のブラウザーで同じ画面を使う。
/// 鍵なしで返す（中で /api/me を見て、ペアリングの画面を出す）。
/// </summary>
internal static class WebAssets
{
    private const string Csp = "default-src 'self'; img-src 'self' blob: data:; media-src 'self' blob:; style-src 'self' 'unsafe-inline'; script-src 'self'; connect-src 'self'; worker-src 'self'; manifest-src 'self'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    private static readonly Lazy<Dictionary<string, string>> Names = new(() =>
    {
        // 埋め込みの名前は Windows では web/js\main.js のように \ が混ざるので、/ にそろえる
        var asm = typeof(WebAssets).Assembly;
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in asm.GetManifestResourceNames())
        {
            var key = n.Replace('\\', '/');
            if (key.StartsWith("web/", StringComparison.Ordinal)) map[key[4..]] = n;
        }
        return map;
    });

    public static bool Has(string path) => Names.Value.ContainsKey(path);

    /// <summary>
    /// sw.js に、画面のファイル全部から作った版の印を入れる。端末は起動のときに画面のファイルを 1 つずつ確かめず、sw.js が変わったときだけまとめて入れ直す（2026-12-29）。
    /// </summary>
    private static readonly Lazy<byte[]> Worker = new(() =>
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, res) in Names.Value.OrderBy(n => n.Key, StringComparer.Ordinal))
        {
            all.AppendData(Encoding.UTF8.GetBytes(name));
            all.AppendData(Read(res));
        }
        return Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Read(Names.Value["sw.js"])).Replace("msgo-shell-dev", $"msgo-shell-{Convert.ToHexStringLower(all.GetHashAndReset())[..16]}", StringComparison.Ordinal));
    });

    private static byte[] Read(string res)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(res)!;
        var bytes = new byte[s.Length];
        s.ReadExactly(bytes);
        return bytes;
    }

    private static readonly ConcurrentDictionary<string, string> Marks = new(StringComparer.Ordinal);

    private static string MimeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".webmanifest" => "application/manifest+json",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream",
    };

    public static async Task Serve(HttpContext ctx)
    {
        var path = (ctx.Request.Path.Value ?? "/").TrimStart('/');
        if (path.Length == 0) path = "index.html";
        var names = Names.Value;
        if (!names.TryGetValue(path, out var res))
        {
            // 拡張子のない道は画面の中の移動とみなし、index.html を返す
            if (Path.GetExtension(path).Length == 0 && names.TryGetValue("index.html", out var index)) (path, res) = ("index.html", index);
            else
            {
                ctx.Response.StatusCode = 404;
                return;
            }
        }
        await using var s = path == "sw.js" ? new MemoryStream(Worker.Value, writable: false) : Assembly.GetExecutingAssembly().GetManifestResourceStream(res)!;
        // 変わっていなければ中身（全部で約 700 KB）を送らない（2026-12-26）
        var etag = Marks.GetOrAdd(res, _ => $"W/\"{Convert.ToHexStringLower(SHA256.HashData(s))[..24]}\"");
        s.Position = 0;
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = "no-cache";
        if (TransferApi.EtagMatches(ctx, etag))
        {
            ctx.Response.StatusCode = 304;
            return;
        }
        ctx.Response.ContentType = MimeOf(path);
        if (path.EndsWith(".html", StringComparison.Ordinal)) ctx.Response.Headers.ContentSecurityPolicy = Csp;
        if (path == "sw.js") ctx.Response.Headers["Service-Worker-Allowed"] = "/";
        ctx.Response.ContentLength = s.Length;
        await s.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }
}
