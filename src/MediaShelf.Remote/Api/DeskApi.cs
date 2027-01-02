using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// 整理と集める（2026-12-17）：/api/desk/{op}。中身は MediaShelf 本体がする（<see cref="IDesk"/>）。ここは、誰からの要求かと、頼めることだけを確かめる。
/// - 本体が閉じていれば、窓を出さずに起こす。起きるまでは 409 desk_starting を返し、端末が少し待ってもう一度頼む
///   （503 にしない：端末の画面は 503 を「PC の MediaShelf が閉じている」と読む）
/// - 操作は POST だけ（Cookie は SameSite=Strict なので、ほかのサイトからは動かせない）。絵だけ GET
/// </summary>
internal static class DeskApi
{
    /// <summary>頼めること。ここにないものは本体に渡さない。</summary>
    internal static readonly HashSet<string> Ops = new(StringComparer.Ordinal)
    {
        "status", "works", "places", "authors",
        "move", "delete", "reviewed", "unreview", "favorite", "rating", "color", "age", "tags", "rename", "undo", "collections", "collect", "uncollect", "play", "play-state", "play-setup", "play-keys", "play-stop", "play-restart",
        "sites", "site-open", "site-more", "site-seen", "save", "jobs", "retry", "retry-all", "cancel", "pause", "forget",
        "create", "create-start", "create-stop", "create-results", "create-judge", "create-fit", "create-recipes", "create-keep",
    };

    /// <summary>作品を変える操作（漫画の棚にも関わるもの）。</summary>
    private static readonly HashSet<string> Changes = new(StringComparer.Ordinal) { "move", "delete", "reviewed", "unreview", "rename", "tags", "age", "undo", "collect", "uncollect" };

    /// <summary>中身を開ける作品の一覧（返事の実際の場所を、仮の公開フォルダーの番号に替える）。</summary>
    private static readonly HashSet<string> Listings = new(StringComparer.Ordinal) { "works", "create-results" };

    /// <summary>絵（作品のサムネイル・届いたもの・サイトの一覧の絵）。</summary>
    private static readonly HashSet<string> Pictures = new(StringComparer.Ordinal) { "thumb", "pic" };

    public static void Map(WebApplication app, RemoteState st)
    {
        app.MapPost("/api/desk/{op}", async (HttpContext ctx, string op) =>
        {
            Endpoints.Caller(st, ctx);
            if (!Ops.Contains(op)) throw ApiError.NotFound("その操作はありません");
            var reply = await AskAsync(st, op, await Req.JsonAsync(ctx), ctx.RequestAborted);
            if (Listings.Contains(op)) st.Works.Attach(reply.Json, st.Options.Books);
            // 作品を変え終わったら（長い操作は、終わったと分かったときに）、漫画の棚もすぐ読み直す
            if (Changes.Contains(op) || reply.Json["done"] is JsonValue done && done.TryGetValue<bool>(out var over) && over) st.Options.Shelf?.Refresh();
            return Endpoints.Json(reply.Json);
        });
        app.MapGet("/api/desk/{op}", async (HttpContext ctx, string op) =>
        {
            Endpoints.Caller(st, ctx);
            if (!Pictures.Contains(op)) throw ApiError.NotFound("その絵はありません");
            var args = new JsonObject();
            foreach (var key in new[] { "id", "source", "big" })
                if (Req.QueryStr(ctx, key) is { Length: > 0 } v) args[key] = v;
            var reply = await AskAsync(st, op, args, ctx.RequestAborted);
            if (reply.Data is not { Length: > 0 } data) throw ApiError.NotFound("絵がありません");
            ctx.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.Bytes(data, TypeOf(data));
        });
    }

    internal static async Task<DeskReply> AskAsync(RemoteState st, string op, JsonObject args, CancellationToken ct)
    {
        var desk = st.Options.Desk ?? throw new ApiError(404, "desk_unavailable", "この PC では使えません");
        var reply = await desk.CallAsync(new DeskRequest(op, args, st.Settings.ShelfHideR18), ct)
            ?? throw ApiError.Conflict("desk_starting", "PC の MediaShelf を起こしています");
        if (reply.Status == 200) return reply;
        throw new ApiError(reply.Status is >= 400 and < 500 ? reply.Status : 409, "desk_refused",
            reply.Json["message"]?.GetValue<string>() ?? "PC でできませんでした");
    }

    /// <summary>絵の種類（中身の初めで見分ける。分からなければ JPEG とする。ブラウザーには種類を当てさせない）。</summary>
    internal static string TypeOf(byte[] d) =>
        d is [0x89, 0x50, 0x4E, 0x47, ..] ? "image/png"
        : d is [0x47, 0x49, 0x46, ..] ? "image/gif"
        : d.Length > 12 && d[0] == 'R' && d[1] == 'I' && d[8] == 'W' && d[9] == 'E' ? "image/webp"
        : d.Length > 12 && d[4] == 'f' && d[5] == 't' && d[6] == 'y' && d[7] == 'p' && d[8] == 'a' ? "image/avif"
        : "image/jpeg";
}
