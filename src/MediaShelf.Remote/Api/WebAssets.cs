using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    /// 画面のファイル全部から作った版の印。sw.js が読むもののアドレス（?v=）に入れる。端末は起動のときに画面のファイルを 1 つずつ確かめず、sw.js が変わったときだけまとめて新しくする（2026-12-29）。
    /// </summary>
    private static readonly Lazy<string> Version = new(() =>
    {
        using var all = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (name, res) in Names.Value.OrderBy(n => n.Key, StringComparer.Ordinal))
        {
            all.AppendData(Encoding.UTF8.GetBytes(name));
            all.AppendData(Read(res));
        }
        return Convert.ToHexStringLower(all.GetHashAndReset())[..16];
    });

    private static readonly Lazy<byte[]> Worker = new(() => Encoding.UTF8.GetBytes(TextOf(Names.Value["sw.js"]).Replace("?v=dev", $"?v={Version.Value}", StringComparison.Ordinal)));

    /// <summary>
    /// 画面のファイル（文字のもの）を 1 つにまとめた shell.js。端末の sw.js が読み、起動のたびにメモリから返す（2026-12-31）。
    /// 端末の保存場所（Cache Storage）に置くと、iPhone では、保存した漫画のページが多いほど起動が何秒も遅れる。わけは web/js/box.js。
    /// </summary>
    private static readonly Lazy<byte[]> Shell = new(() =>
    {
        var files = new JsonObject();
        foreach (var (name, res) in Names.Value.OrderBy(n => n.Key, StringComparer.Ordinal))
        {
            if (name == "sw.js" || MimeOf(name) is "image/png" or "image/x-icon") continue;
            // PC から直に返すときと同じヘッダー（RemoteServer.SecurityHeaders も）
            var head = new JsonObject { ["Content-Type"] = MimeOf(name), ["X-Content-Type-Options"] = "nosniff", ["Referrer-Policy"] = "no-referrer", ["X-Frame-Options"] = "DENY" };
            if (name.EndsWith(".html", StringComparison.Ordinal)) head["Content-Security-Policy"] = Csp;
            files[name] = new JsonObject { ["head"] = head, ["text"] = TextOf(res) };
        }
        return Encoding.UTF8.GetBytes($"self.msgoShell = {files.ToJsonString(AsIs)};\n");
    });
    private static readonly JsonSerializerOptions AsIs = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };   // 日本語を \u にすると、2 倍の大きさになる

    private static string TextOf(string res) => Encoding.UTF8.GetString(Read(res)).TrimStart('\uFEFF');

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
        var made = path switch { "sw.js" => Worker.Value, "shell.js" => Shell.Value, _ => null };
        var res = path;
        if (made is null && !names.TryGetValue(path, out res))
        {
            // 拡張子のない道は画面の中の移動とみなし、index.html を返す
            if (Path.GetExtension(path).Length == 0 && names.TryGetValue("index.html", out var index)) (path, res) = ("index.html", index);
            else
            {
                ctx.Response.StatusCode = 404;
                return;
            }
        }
        await using Stream s = made is not null ? new MemoryStream(made, writable: false) : Assembly.GetExecutingAssembly().GetManifestResourceStream(res)!;
        // 変わっていなければ中身（全部で約 700 KB）を送らない（2026-12-26）
        var etag = Marks.GetOrAdd(res, _ => $"W/\"{Convert.ToHexStringLower(SHA256.HashData(s))[..24]}\"");
        s.Position = 0;
        ctx.Response.Headers.ETag = etag;
        // 版の印の付いたアドレスは、中身が変わると印も変わる
        ctx.Response.Headers.CacheControl = ctx.Request.Query["v"] == Version.Value ? "max-age=31536000, immutable" : "no-cache";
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
