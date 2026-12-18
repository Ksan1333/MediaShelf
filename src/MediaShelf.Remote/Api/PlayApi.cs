using System.Globalization;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// Go の中でゲームを遊ぶ（ADR 0022）：/api/play/frame は窓の絵（JPEG）、/api/play/input はキーとマウス。
/// 絵は端末が 1 枚ずつ取りに来る（前の絵を出し終えてから次を頼むので、遅い回線でも遅れがたまらない）。変わらなければ少し待って 204 を返す。
/// </summary>
internal static class PlayApi
{
    public static void Map(WebApplication app, RemoteState st)
    {
        app.MapGet("/api/play/frame", async (HttpContext ctx) =>
        {
            Endpoints.Caller(st, ctx);
            var play = Play(st);
            var id = Id(Req.QueryStr(ctx, "id"));
            var after = long.TryParse(Req.QueryStr(ctx, "after"), NumberStyles.None, CultureInfo.InvariantCulture, out var a) ? a : 0;
            var side = int.TryParse(Req.QueryStr(ctx, "side"), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 160, 1920) : 960;
            var frame = await play.FrameAsync(id, after, side, ctx.RequestAborted) ?? throw ApiError.Conflict("no_window", "PC にゲームの窓がありません");
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers["X-Frame"] = frame.Seq.ToString(CultureInfo.InvariantCulture);
            return frame.Jpeg is { } jpeg ? Results.Bytes(jpeg, "image/jpeg") : Results.NoContent();
        });
        app.MapPost("/api/play/input", async (HttpContext ctx) =>
        {
            Endpoints.Caller(st, ctx);
            var play = Play(st);
            var body = await Req.JsonAsync(ctx);
            var id = Id(body["id"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : "");
            var input = Parse(body);
            if (!await play.InputAsync(id, input, ctx.RequestAborted))
                throw ApiError.Conflict("no_window", "PC にゲームの窓がありません");
            return Endpoints.Json(new JsonObject { ["ok"] = true });
        });
    }

    /// <summary>キーとマウスを読む（知らないキー・範囲の外は断る）。</summary>
    internal static PlayInput Parse(JsonObject body)
    {
        var keys = new List<PlayKey>();
        if (body["keys"] is JsonArray list)
        {
            if (list.Count > 16) throw ApiError.BadRequest("キーが多すぎます");
            foreach (var item in list)
            {
                if (item is not JsonObject k || k["key"] is not JsonValue kv || !kv.TryGetValue<string>(out var key) || !PlayKeys.All.Contains(key)
                    || k["down"] is not JsonValue dv || !dv.TryGetValue<bool>(out var down))
                    throw ApiError.BadRequest("そのキーは押せません");
                keys.Add(new PlayKey(key, down));
            }
        }
        PlayPointer? pointer = null;
        if (body["pointer"] is JsonObject p)
        {
            if (p["act"] is not JsonValue av || !av.TryGetValue<string>(out var act) || !PlayKeys.PointerActs.Contains(act)
                || !Number(p["x"], out var x) || !Number(p["y"], out var y))
                throw ApiError.BadRequest("マウスの操作が正しくありません");
            pointer = new PlayPointer(act, x, y);
        }
        return new PlayInput(keys, pointer);

        static bool Number(JsonNode? node, out double value)
        {
            value = 0;
            return node is JsonValue n && n.TryGetValue(out value) && value is >= 0 and <= 1;
        }
    }

    private static IGamePlay Play(RemoteState st) => st.Options.Play ?? throw new ApiError(404, "play_unavailable", "この PC では使えません");

    private static string Id(string id) => id is { Length: > 0 and <= 64 } ? id : throw ApiError.BadRequest("作品を指定してください");
}
