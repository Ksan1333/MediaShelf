using System.Text.Json.Nodes;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// 動画・音声の続きから（/api/playback）：端末で見た所を PC に残し、PC で見た所から始める（2027-01-02 ユーザー指摘「動画もそうですか？」。前は端末だけが覚えていた）。
/// どのファイルかは、公開フォルダーなら root と path、作品なら work（作品の ID）と path で言う。端末に保存したものも、作品の ID で言える。
/// </summary>
internal static class PlaybackApi
{
    public static void Map(WebApplication app, RemoteState st)
    {
        app.MapGet("/api/playback", (HttpContext ctx) => Read(st, ctx));
        app.MapPut("/api/playback", (Delegate)((HttpContext ctx) => Save(st, ctx)));
    }

    /// <summary>position はミリ秒（記録がなければ null）。ago は、そこまで見てから何ミリ秒たったか（端末の時計がずれていても、端末の記録と新しさを比べられる）。</summary>
    private static IResult Read(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var q = ctx.Request.Query;
        var at = Shelf(st).PlaybackOf(FileOf(st, q["work"].ToString(), long.TryParse(q["root"], out var root) ? root : null, q["path"].ToString()));
        ctx.Response.Headers.CacheControl = "private, no-store";
        return Endpoints.Json(new JsonObject { ["position"] = at?.PositionMs, ["ago"] = at is null ? null : Math.Max(0, (long)(DateTimeOffset.UtcNow - at.UpdatedAt).TotalMilliseconds) });
    }

    private static async Task<IResult> Save(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var req = await Req.JsonAsync(ctx);
        var shelf = Shelf(st);
        var file = FileOf(st, Req.Str(req, "work"), Req.Long(req, "root"), Req.Str(req, "path") ?? "");
        var position = Math.Max(0, Req.Long(req, "position") ?? throw ApiError.BadRequest("position を付けてください"));
        var at = ShelfService.ReadAt(ShelfApi.Time(req, "clientTime"), ShelfApi.Time(req, "sentAt"), DateTimeOffset.UtcNow);
        return Endpoints.Json(new JsonObject { ["known"] = shelf.SavePlayback(file, new ShelfPlayback(position, at), Req.Bool(req, "finished") == true) });
    }

    private static IShelf Shelf(RemoteState st) => st.ShelfService?.Shelf ?? throw ApiError.NotFound("MediaShelf のライブラリにつながっていません");

    private static string FileOf(RemoteState st, string? work, long? root, string path)
    {
        var file = string.IsNullOrEmpty(work) ? BrowseApi.FindRoot(st, root ?? throw ApiError.BadRequest("root か work を付けてください")).Resolve(path) : Shelf(st).FileOfWork(work, path);
        return File.Exists(file) ? file : throw ApiError.NotFound("ファイルが見つかりません");
    }
}
