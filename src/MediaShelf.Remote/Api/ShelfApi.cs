using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Media;
using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// 棚（設計書 4.2〜4.4）：/api/shelf/...。中身は IShelf（MediaShelf の library.db）から読み、見せ方は ShelfService が決める。
/// ページと表紙は、w・size が付いていれば縮めた JPEG（作ったものはキャッシュに覚える）、なければ元のまま。
/// </summary>
internal static class ShelfApi
{
    public static void Map(WebApplication app, RemoteState st)
    {
        void Route(string method, string path, Func<HttpContext, ShelfService, Task<IResult>> h)
            => app.MapMethods(path, [method], async (HttpContext ctx) =>
            {
                Endpoints.Caller(st, ctx);
                var svc = st.ShelfService ?? throw new ApiError(503, "shelf_unavailable", "PC の MediaShelf の棚を開けません（MediaShelf を一度開いてください）");
                return await h(ctx, svc);
            });

        Route("GET", "/api/shelf/media", (_, s) => Task.FromResult(Endpoints.Json(s.Media())));
        Route("GET", "/api/shelf/media/{id}/thumb", async (ctx, s) =>
        {
            var bytes = await s.Shelf.MediaCoverAsync(Id(ctx), ctx.RequestAborted) ?? throw ApiError.NotFound("絵がありません");
            ctx.Response.Headers.CacheControl = "private, max-age=600"; // 新しい作品が入ると変わる
            return Results.Bytes(bytes, DeskApi.TypeOf(bytes));
        });
        Route("GET", "/api/shelf/memories", async (ctx, s) => await Task.Run(s.Shelf.Memories, ctx.RequestAborted) is { } m ? Endpoints.Json(Memories(st, m)) : Results.Content("null", "application/json"));
        Route("GET", "/api/shelf/memories/{id}/thumb", async (ctx, s) =>
        {
            var id = Id(ctx);
            var bytes = await Task.Run(() => s.Shelf.MemoryCover(id), ctx.RequestAborted) ?? throw ApiError.NotFound("絵がありません");
            ctx.Response.Headers.CacheControl = "private, max-age=86400"; // 道に版（v）が付いている
            return Results.Bytes(bytes, DeskApi.TypeOf(bytes));
        });
        Route("GET", "/api/shelf/works", (ctx, s) => List(ctx, s));
        Route("GET", "/api/shelf/folders", (ctx, s) => Task.FromResult(Endpoints.Json(s.Folders(ctx.Request.Query["parent"].ToString()))));
        Route("GET", "/api/shelf/recent", (_, s) => Task.FromResult(s.Recent() is { } r ? Endpoints.Json(r) : Results.Content("null", "application/json")));
        Route("GET", "/api/shelf/series/{id}", (ctx, s) => Task.FromResult(Endpoints.Json(s.Series(Id(ctx)) ?? throw ApiError.NotFound("シリーズが見つかりません"))));
        Route("POST", "/api/shelf/series/edit", (ctx, s) => Edit(ctx, s));
        Route("GET", "/api/shelf/works/{id}", (ctx, s) => Task.FromResult(Endpoints.Json(FileOf(st, ctx) is var (work, _, path)
            ? FileBooks.Detail(st, work, path) : s.WorkDetail(Id(ctx)) ?? throw NotFound())));
        Route("GET", "/api/shelf/works/{id}/thumb", (ctx, s) => Thumb(st, ctx, s));
        Route("GET", "/api/shelf/works/{id}/pages", (ctx, s) => Task.FromResult(Endpoints.Json(FileOf(st, ctx) is var (work, book, _)
            ? FileBooks.Pages(work, book) : s.Pages(WorkOf(ctx, s)))));
        Route("GET", "/api/shelf/works/{id}/pages/{n:int}", (ctx, s) => Page(st, ctx, s));
        Route("GET", "/api/shelf/works/{id}/package", (ctx, s) => Task.FromResult(Endpoints.Json(s.Package(WorkOf(ctx, s), ctx.Request.Query["profile"].ToString()))));
        Route("PUT", "/api/shelf/works/{id}/progress", (ctx, s) => Progress(ctx, s));
        Route("POST", "/api/shelf/works/{id}/bookmarks/{n:int}", (ctx, s) => Bookmark(ctx, s, true));
        Route("DELETE", "/api/shelf/works/{id}/bookmarks/{n:int}", (ctx, s) => Bookmark(ctx, s, false));
    }

    /// <summary>整理の作品と同じ形（端末は同じ開き方をする）。実際の場所は、仮の公開フォルダーの番号に替える。</summary>
    private static JsonObject Memories(RemoteState st, ShelfMemories memories)
    {
        var json = new JsonObject
        {
            ["title"] = memories.Title,
            ["items"] = new JsonArray([.. memories.Items.Select(m => (JsonNode)new JsonObject
            {
                ["id"] = m.Id, ["title"] = m.Title, ["kind"] = m.IsVideo ? "video" : "image", ["single"] = true, ["place"] = m.Path, ["size"] = m.Size,
                ["added"] = m.AddedAt.UtcDateTime.ToString("O"),
                ["taken"] = m.TakenAt.ToString("s", System.Globalization.CultureInfo.InvariantCulture), ["year"] = m.TakenAt.Year, ["v"] = m.Version,
            })]),
        };
        st.Works.Attach(json, st.Options.Books);
        return json;
    }

    private static ApiError NotFound() => ApiError.NotFound("作品が見つかりません");

    private static string Id(HttpContext ctx) => (string)ctx.Request.RouteValues["id"]!;

    private static int N(HttpContext ctx) => int.Parse((string)ctx.Request.RouteValues["n"]!, System.Globalization.CultureInfo.InvariantCulture);

    private static ShelfWork WorkOf(HttpContext ctx, ShelfService s) => s.Work(Id(ctx)) ?? throw NotFound();

    /// <summary>フォルダーから開いた本（FileBooks。棚にない書庫・PDF）なら、その本。棚の作品の ID なら null。</summary>
    private static (ShelfWork Work, FileBook Book, string Path)? FileOf(RemoteState st, HttpContext ctx)
        => FileBooks.IsFile(Id(ctx)) ? FileBooks.Find(st, Id(ctx)) ?? throw ApiError.NotFound("この本は開けません（読めるページがないか、ファイルがなくなっています）") : null;

    private static Task<IResult> List(HttpContext ctx, ShelfService s)
    {
        var q = ctx.Request.Query;
        var offset = int.TryParse(q["cursor"], out var o) ? Math.Max(0, o) : 0;
        var limit = int.TryParse(q["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 200;
        var body = s.List(q["q"], q["sort"], q["group"], q["filter"], offset, limit, q["folder"].Where(f => !string.IsNullOrEmpty(f)).Select(f => f!).ToList(), q["exact"] == "1").ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(body);
        var etag = $"W/\"{Convert.ToHexStringLower(SHA256.HashData(bytes))[..24]}\"";
        const string Cache = "private, no-cache";
        if (TransferApi.EtagMatches(ctx, etag)) return Task.FromResult(TransferApi.NotModified(ctx, etag, Cache));
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = Cache;
        return Task.FromResult(Results.Bytes(bytes, "application/json"));
    }

    private static async Task<IResult> Edit(HttpContext ctx, ShelfService s)
    {
        var req = await Req.JsonAsync(ctx);
        var ids = req["workIds"] is JsonArray a ? a.Select(x => x?.GetValue<string>()).OfType<string>().ToList() : [];
        var volume = req["volume"] is JsonValue v && v.TryGetValue<double>(out var d) ? d : (double?)null;
        try { s.Edit(Req.Str(req, "action") ?? "", ids, Req.Str(req, "title"), volume); }
        catch (ArgumentException e) { throw ApiError.BadRequest(e.Message); }
        return Endpoints.Json(new JsonObject { ["ok"] = true });
    }

    private static async Task<IResult> Progress(HttpContext ctx, ShelfService s)
    {
        var w = WorkOf(ctx, s);
        var req = await Req.JsonAsync(ctx);
        static DateTimeOffset? Time(JsonObject o, string k)
        {
            if (Req.Long(o, k) is long ms) return DateTimeOffset.FromUnixTimeMilliseconds(ms);
            return Req.Str(o, k) is { } str && DateTimeOffset.TryParse(str, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        }
        var page = (int)(Req.Long(req, "page") ?? throw ApiError.BadRequest("page を付けてください"));
        var p = s.SaveProgress(w, page, Req.Bool(req, "finished"), Time(req, "clientTime"), Time(req, "sentAt"), DateTimeOffset.UtcNow);
        return Endpoints.Json(ShelfService.ProgressJson(p)!);
    }

    private static Task<IResult> Bookmark(HttpContext ctx, ShelfService s, bool on)
    {
        var w = WorkOf(ctx, s);
        var n = N(ctx);
        if (n < 0 || n >= w.Pages) throw ApiError.NotFound("ページがありません");
        s.Shelf.SetBookmark(w.Id, n, on);
        return Task.FromResult(Endpoints.Json(new JsonArray([.. s.Shelf.Bookmarks(w.Id).Order().Select(b => (JsonNode)b)])));
    }

    internal static string MimeOf(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8) return "image/jpeg";
        if (b.Length >= 8 && b[0] == 0x89 && b[1] == 'P' && b[2] == 'N' && b[3] == 'G') return "image/png";
        if (b.Length >= 4 && b[0] == 'G' && b[1] == 'I' && b[2] == 'F') return "image/gif";
        if (b.Length >= 12 && b.AsSpan(0, 4).SequenceEqual("RIFF"u8) && b.AsSpan(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        if (b.Length >= 2 && b[0] == 'B' && b[1] == 'M') return "image/bmp";
        if (b.Length >= 12 && b.AsSpan(4, 4).SequenceEqual("ftyp"u8))
            return b.AsSpan(8, 4).SequenceEqual("avif"u8) ? "image/avif" : "image/heic";
        return "application/octet-stream";
    }

    private static string ExtOf(string mime) => mime switch
    {
        "image/jpeg" => ".jpg", "image/png" => ".png", "image/gif" => ".gif", "image/webp" => ".webp",
        "image/bmp" => ".bmp", "image/avif" => ".avif", "image/heic" => ".heic", _ => ".bin",
    };

    /// <summary>縮める前のページの置き場所（<see cref="Maintenance.TrimCaches"/> で上限の中に収める）。</summary>
    internal static string PageSourceDir(RemoteState st) => Path.Combine(st.Options.CacheDir, "pagesrc");

    /// <summary>縮めるために、元の画像をキャッシュのファイルに置く（同じ作品の版・ページなら置き直さない）。</summary>
    internal static string Materialize(RemoteState st, string key, byte[] bytes)
    {
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..32];
        var path = Path.Combine(PageSourceDir(st), name[..2], name + ExtOf(MimeOf(bytes)));
        if (File.Exists(path)) Thumbs.TouchIfOld(path);
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = $"{path}.{Guid.NewGuid():N}.part";
            File.WriteAllBytes(tmp, bytes);
            Thumbs.Place(tmp, path);
        }
        return path;
    }

    internal static async Task<IResult> Resized(RemoteState st, HttpContext ctx, string src, int px, int q, string cache)
    {
        try { return await TransferApi.JpegReply(ctx, await st.Thumbs.GetAsync(src, px, q, st.Ffmpeg(), ctx.RequestAborted), cache); }
        catch (ThumbnailException e) { throw new ApiError(422, "no_preview", $"この画像は縮められません: {e.Message}"); }
    }

    private static int Quality(HttpContext ctx, int def) => int.TryParse(ctx.Request.Query["q"], out var q) ? Math.Clamp(q, 30, 95) : def;

    /// <summary>1 ページの画像。w があれば長い辺を w px までに縮めた JPEG、なければ元のまま（ブラウザーが出せない形式は JPEG にする）。</summary>
    private static async Task<IResult> Page(RemoteState st, HttpContext ctx, ShelfService s)
    {
        var file = FileOf(st, ctx);
        var w = file?.Work ?? WorkOf(ctx, s);
        var n = N(ctx);
        if (n < 0 || n >= w.Pages) throw ApiError.NotFound("ページがありません");
        var bytes = await (file is var (_, _, path) ? st.Options.Books!.PageAsync(path, n, ctx.RequestAborted) : s.Shelf.PageAsync(w.Id, n, ctx.RequestAborted))
            ?? throw ApiError.NotFound("ページを読めません");
        const string Cache = "private, max-age=31536000, immutable";
        var mime = MimeOf(bytes);
        var browserOk = mime is "image/jpeg" or "image/png" or "image/gif" or "image/webp";
        if (int.TryParse(ctx.Request.Query["w"], out var width) || !browserOk)
        {
            var src = Materialize(st, $"{w.Id}|{w.Version}|{n}", bytes);
            return await Resized(st, ctx, src, width > 0 ? Math.Clamp(width, 256, 4096) : 2400, Quality(ctx, 85), Cache);
        }
        var etag = $"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{w.Id}|{w.Version}|{n}")))[..24]}\"";
        if (TransferApi.EtagMatches(ctx, etag)) return TransferApi.NotModified(ctx, etag, Cache);
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = Cache;
        return Results.Bytes(bytes, mime);
    }

    /// <summary>表紙。外の Wi-Fi の画面は size=240&amp;q=70、家は 320&amp;q=82。</summary>
    private static async Task<IResult> Thumb(RemoteState st, HttpContext ctx, ShelfService s)
    {
        var file = FileOf(st, ctx);
        var w = file?.Work ?? WorkOf(ctx, s);
        var bytes = await (file is var (_, _, path) ? st.Options.Books!.PageAsync(path, 0, ctx.RequestAborted) : s.Shelf.CoverAsync(w.Id, ctx.RequestAborted))
            ?? throw ApiError.NotFound("表紙がありません");
        var src = Materialize(st, $"{w.Id}|{w.Version}|cover", bytes);
        var size = int.TryParse(ctx.Request.Query["size"], out var sz) ? Math.Clamp(sz, 64, 1024) : 320;
        // 版（v）が付いていれば、変わるまで同じ中身（2026-12-01）
        var cache = string.IsNullOrEmpty(ctx.Request.Query["v"]) ? "private, max-age=86400" : "private, max-age=31536000, immutable";
        return await Resized(st, ctx, src, size, Quality(ctx, Thumbs.DefaultQuality), cache);
    }
}
