using System.Text.Json.Nodes;
using MediaShelf.Remote.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace MediaShelf.Remote.Api;

/// <summary>道の一覧（MediaRelay の api/mod.rs と同じ道。棚の /api/shelf を足した）。</summary>
internal static class Endpoints
{
    public static void Map(WebApplication app, RemoteState st)
    {
        RouteHandlerBuilder Get(string p, Func<HttpContext, Task<IResult>> h) => app.MapGet(p, h);
        RouteHandlerBuilder Post(string p, Func<HttpContext, Task<IResult>> h) => app.MapPost(p, h);

        // ペアリングと接続の確認
        Get("/api/ping", ctx => PairApi.Ping(st, ctx));
        Post("/api/pair", ctx => PairApi.Pair(st, ctx));
        Post("/api/logout", ctx => PairApi.Logout(st, ctx));
        Get("/api/me", ctx => PairApi.Me(st, ctx));
        Post("/api/saved/check", ctx => PairApi.CheckSaved(st, ctx));
        // 閲覧
        Get("/api/roots", ctx => BrowseApi.Roots(st, ctx));
        Get("/api/list", ctx => BrowseApi.List(st, ctx));
        Get("/api/videos", ctx => BrowseApi.Videos(st, ctx));
        Get("/api/find", ctx => FolderApi.Find(st, ctx));
        Get("/api/text", ctx => FolderApi.Text(st, ctx));
        Get("/api/book", ctx => FolderApi.Book(st, ctx));
        Get("/api/thumb", ctx => TransferApi.Thumb(st, ctx));
        Get("/api/preview", ctx => TransferApi.Preview(st, ctx));
        Get("/api/file", ctx => TransferApi.File(st, ctx));
        Post("/api/zip", ctx => TransferApi.Zip(st, ctx));
        Get("/api/lite", ctx => TransferApi.LiteFile(st, ctx));
        Get("/api/subtitles", ctx => TransferApi.Subtitles(st, ctx));
        Post("/api/lite", ctx => TransferApi.LiteStart(st, ctx));
        // スマホからの受信
        Post("/api/folder", ctx => UploadApi.CreateFolder(st, ctx));
        Post("/api/upload/init", ctx => UploadApi.Init(st, ctx));
        app.MapMethods("/api/upload/{id}", ["PATCH"], (HttpContext ctx, string id) => UploadApi.Chunk(st, ctx, id));
        app.MapDelete("/api/upload/{id}", (HttpContext ctx, string id) => UploadApi.Cancel(st, ctx, id));
        app.MapPost("/api/upload/{id}/complete", (HttpContext ctx, string id) => UploadApi.Complete(st, ctx, id));
        // 棚（MediaShelf の作品）
        ShelfApi.Map(app, st);
        // コミケモード
        ComikeApi.Map(app, st);
        GuideApi.Map(app, st);
        AudioApi.Map(app, st);
        PlaybackApi.Map(app, st);
        // 整理と集める（MediaShelf 本体に頼む）
        DeskApi.Map(app, st);
        PlayApi.Map(app, st);
        // PC の持ち主だけ（MediaShelf 本体の設定の「スマホから見る」）
        AdminApi.Map(app, st);
        app.Map("/api/{**rest}", (RequestDelegate)(_ => Task.FromException(ApiError.NotFound("その API はありません"))));
    }

    // ---- 誰からの要求か（MediaRelay の api/auth.rs） ----

    private static string? Cookie(HttpContext ctx, string name) => ctx.Request.Cookies.TryGetValue(name, out var v) ? v : null;

    private static string? Bearer(HttpContext ctx)
    {
        var v = ctx.Request.Headers.Authorization.ToString();
        return v.StartsWith("Bearer ", StringComparison.Ordinal) ? v[7..].Trim() : null;
    }

    public static bool IsOwnerRequest(RemoteState st, HttpContext ctx)
    {
        if (st.Options.OwnerKey is not { } key) return false;
        var ip = RemoteServer.PeerOf(st, ctx);
        if (ip is null || !System.Net.IPAddress.IsLoopback(ip)) return false;
        return Cookie(ctx, RemoteState.OwnerCookie) is { } v && Tokens.FixedTimeEquals(v, key);
    }

    /// <summary>PC の持ち主か、ペアリングした端末。どちらでもなければ 401、一時停止中なら 503。</summary>
    public static Caller Caller(RemoteState st, HttpContext ctx)
    {
        if (IsOwnerRequest(st, ctx)) return Remote.Caller.Owner;
        var token = Bearer(ctx) ?? Cookie(ctx, RemoteState.TokenCookie) ?? throw ApiError.Unauthorized();
        var device = st.Db.DeviceByToken(Tokens.Hash(token)) ?? throw ApiError.Unauthorized();
        if (st.Paused) throw ApiError.Paused();
        st.Db.TouchDevice(device.Id);
        return new Caller(false, device.Id, device.Name);
    }

    public static Caller? TryCaller(RemoteState st, HttpContext ctx)
    {
        try { return Caller(st, ctx); }
        catch (ApiError) { return null; }
    }

    public static void Owner(RemoteState st, HttpContext ctx)
    {
        if (!IsOwnerRequest(st, ctx)) throw ApiError.Forbidden("PC の MediaShelf からだけ使える操作です");
    }

    public static IResult Json(JsonNode node, int status = 200) => Results.Content(node.ToJsonString(), "application/json; charset=utf-8", null, status);
}
