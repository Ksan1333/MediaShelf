using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// 即売会（2026-12-16 にコミケモードとして作り、2026-12-23 にほかの催しも）：/api/comike/...。会場では電波が弱いので、端末は一覧・配置図・カットを保存しておき、変えたことと入れた絵だけをあとから送る。
/// - お気に入りと作者別の人（数百）は 1 回で全部渡す。すべてのサークル（約 3 万）は、作品とリンクを除いた小さな一覧で渡す
/// - 配置図・すべてのサークル・カットには版（v）を付け、変わるまで読み直させない
/// </summary>
internal static class ComikeApi
{
    /// <summary>絵を縮める大きさ（一覧と詳しい画面で同じものを使う。端末にも残すので小さくする）。</summary>
    private const int CutPx = 640, WorkPx = 480, ShotPx = 1600, FacePx = 192;

    /// <summary>端末から受け取る絵の大きさ（端末は 1 MB ほどに縮めて送る）。</summary>
    private const long MaxPicture = 20 << 20;

    public static void Map(WebApplication app, RemoteState st)
    {
        void Route(string method, string path, Func<HttpContext, IComike, string, Task<IResult>> h)
            => app.MapMethods(path, [method], async (HttpContext ctx) =>
            {
                Endpoints.Caller(st, ctx);
                var comike = st.Options.Comike ?? throw Unavailable();
                var events = comike.Events();
                if (events.Count == 0) throw Unavailable();
                var asked = Req.QueryStr(ctx, "event");
                // 知らない回の名前は、ファイルの場所に使わせない
                var name = asked.Length == 0 ? (events.FirstOrDefault(e => e.IsFirst) ?? events[0]).Id : events.FirstOrDefault(e => e.Id.Equals(asked, StringComparison.OrdinalIgnoreCase))?.Id ?? throw ApiError.NotFound("その回のデータは PC にありません");
                return await h(ctx, comike, name);
            });

        Route("GET", "/api/comike", (ctx, c, e) => Task.FromResult(Checked(ctx, Board(c, e))));
        Route("GET", "/api/comike/all", (ctx, c, e) => Task.FromResult(Kept(ctx, All(c.Rows(e)))));
        Route("GET", "/api/comike/map/{hall}", (ctx, c, e) => Task.FromResult(Kept(ctx,
            Encoding.UTF8.GetBytes((c.Map(e, (string)ctx.Request.RouteValues["hall"]!) ?? throw ApiError.NotFound("配置図がありません")).ToJsonString()))));
        Route("GET", "/api/comike/circles/{id:long}", (ctx, c, e) => Task.FromResult(Endpoints.Json(CircleJson(c.Circle(e, Id(ctx)) ?? throw NotFound()))));
        Route("PUT", "/api/comike/circles/{id:long}", Save);
        Route("POST", "/api/comike/circles/{id:long}/pictures", AddPicture);
        Route("PUT", "/api/comike/plan", async (ctx, c, e) =>
        {
            var req = await Req.JsonAsync(ctx);
            var plan = c.SavePlan(e, Req.Str(req, "key") ?? "", Req.Str(req, "value") ?? "") ?? throw ApiError.BadRequest("名前か中身が違います");
            return Endpoints.Json(new JsonObject { ["plan"] = PlanJson(plan) });
        });
        Route("GET", "/api/comike/circles/{id:long}/cut", (ctx, c, e) => Cut(st, ctx, c, e));
        foreach (var (kind, path) in new[] { (ComikeShotKind.Menu, "menus"), (ComikeShotKind.New, "new"), (ComikeShotKind.Sample, "samples") })
            Route("GET", $"/api/comike/circles/{{id:long}}/{path}/{{number:int}}", (ctx, c, e) => Shot(st, ctx, c, e, kind));
        Route("GET", "/api/comike/circles/{id:long}/works/{key}", (ctx, c, e) => Work(st, ctx, c, e));
        Route("GET", "/api/comike/faces/{id:long}", (ctx, c, _) => Face(st, ctx, c));
        Route("GET", "/api/comike/venue/{number:int}", (ctx, c, e) => Picture(st, ctx, c.VenueFile(e, Number(ctx))));
    }

    // 503 にしない：端末の画面は 503 を「PC の MediaShelf が閉じている」と読む
    private static ApiError Unavailable() => new(404, "comike_unavailable", "PC の即売会にまだデータがありません（PC の「イベント › 即売会」でお気に入りを入れてください）");

    private static ApiError NotFound() => ApiError.NotFound("サークルが見つかりません");

    private static long Id(HttpContext ctx) => long.Parse((string)ctx.Request.RouteValues["id"]!, CultureInfo.InvariantCulture);

    public static string? NameOf(ComikeMark mark) => mark switch { ComikeMark.Must => "must", ComikeMark.Want => "want", ComikeMark.Maybe => "maybe", ComikeMark.Extra => "extra", _ => null };

    private static ComikeMark MarkOf(string name) => name switch
    {
        "must" => ComikeMark.Must, "want" => ComikeMark.Want, "maybe" => ComikeMark.Maybe, "extra" => ComikeMark.Extra, "none" => ComikeMark.None,
        _ => throw ApiError.BadRequest("mark は must・want・maybe・extra・none のどれかにしてください"),
    };

    // ---- 返し方 ----

    /// <summary>毎回変わったかを聞かせる（お気に入りの一覧）。変わっていなければ 304 だけで済む。</summary>
    private static IResult Checked(HttpContext ctx, JsonNode node) => Bytes(ctx, Encoding.UTF8.GetBytes(node.ToJsonString()), "private, no-cache");

    /// <summary>版（v）が付いていれば、変わるまで読み直さない（すべてのサークル・配置図）。</summary>
    internal static IResult Kept(HttpContext ctx, byte[] json) =>
        Bytes(ctx, json, string.IsNullOrEmpty(ctx.Request.Query["v"]) ? "private, no-cache" : "private, max-age=31536000, immutable");

    internal static IResult Bytes(HttpContext ctx, byte[] json, string cache)
    {
        var etag = $"W/\"{Convert.ToHexStringLower(SHA256.HashData(json))[..24]}\"";
        if (TransferApi.EtagMatches(ctx, etag)) return TransferApi.NotModified(ctx, etag, cache);
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = cache;
        return Results.Bytes(json, "application/json");
    }

    // ---- 一覧 ----

    private static JsonObject Board(IComike comike, string eventId)
    {
        var b = comike.Board(eventId);
        var board = new JsonObject
        {
            ["event"] = b.Event,
            ["title"] = b.Title,
            ["events"] = new JsonArray([.. comike.Events().Select(e => (JsonNode)new JsonObject { ["id"] = e.Id, ["title"] = e.Title, ["days"] = e.Days, ["missing"] = e.Missing })]),
            ["days"] = new JsonArray([.. b.Days.Select(d => (JsonNode)new JsonObject { ["day"] = d.Day, ["date"] = d.Date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) })]),
            ["halls"] = new JsonArray([.. b.Halls.Select(h => (JsonNode)(h.HasMap ? new JsonObject { ["id"] = h.Id, ["name"] = h.Name } : new JsonObject { ["id"] = h.Id, ["name"] = h.Name, ["map"] = false }))]),
            ["allCount"] = b.AllCount,
            ["genres"] = b.HasGenres,
            ["plan"] = PlanJson(b.Plan),
            ["dataVersion"] = b.DataVersion,
            ["blur"] = b.Blur,
            ["circles"] = new JsonArray([.. b.Circles.Select(c => (JsonNode)CircleJson(c))]),
        };
        if (b.Venue.Count > 0)
            board["venue"] = new JsonArray([.. b.Venue.Select(v => (JsonNode)new JsonObject { ["shot"] = v.Shot, ["url"] = v.Url, ["at"] = v.At.ToUnixTimeMilliseconds() })]);
        return board;
    }

    private static JsonArray Strings(IEnumerable<string> list) => new([.. list.Select(s => (JsonNode)s)]);

    /// <summary>サークル 1 つ。ないものは書かない（数百のサークルを、外のモバイル通信でも読めるように小さくする）。</summary>
    internal static JsonObject CircleJson(ComikeBoardCircle c)
    {
        var o = new JsonObject { ["id"] = c.Id, ["day"] = c.Day, ["hall"] = c.Hall, ["place"] = c.Place, ["name"] = c.Name, ["author"] = c.Author, ["genre"] = c.Genre };
        if (c.Adult) o["adult"] = true;
        if (c.X is not null) o["x"] = c.X;
        if (c.Originals.Count > 0) o["originals"] = Strings(c.Originals);
        if (c.Links.Count > 0) o["links"] = new JsonArray([.. c.Links.Select(l => (JsonNode)new JsonObject { ["site"] = l.Site, ["name"] = l.Name, ["url"] = l.Url })]);
        if (c.Works.Count > 0)
        {
            o["works"] = new JsonArray([.. c.Works.Select(w =>
            {
                var work = new JsonObject { ["key"] = w.Key, ["site"] = w.Site, ["name"] = w.SiteName, ["url"] = w.Url };
                if (w.Adult) work["adult"] = true;
                if (w.Saved) work["saved"] = true;
                if (w.Shop) work["shop"] = true;
                return (JsonNode)work;
            })]);
        }
        if (c.Menus.Count > 0) o["menus"] = Strings(c.Menus);
        if (c.Shots.Count > 0) o["shots"] = Strings(c.Shots);
        if (c.News.Count > 0) o["news"] = Strings(c.News);
        if (c.Samples.Count > 0) o["samples"] = Strings(c.Samples);
        if (c.Cut is not null) o["cut"] = c.Cut;
        if (NameOf(c.Mark) is { } mark) o["mark"] = mark;
        if (!string.IsNullOrEmpty(c.Memo)) o["memo"] = c.Memo;
        if (!string.IsNullOrEmpty(c.Buys)) o["buys"] = c.Buys;
        if (c.Visited is { } visited) o["visited"] = visited.ToUnixTimeMilliseconds();
        if (c.Creator is not null) o["creator"] = c.Creator;
        if (c.CreatorKey is not null) o["creatorKey"] = c.CreatorKey;
        if (c.Face is not null) o["face"] = c.Face;
        if (c.Others.Count > 0) o["others"] = new JsonArray([.. c.Others.Select(p => (JsonNode)new JsonArray(p.Id, p.Day, p.Place))]);
        return o;
    }

    /// <summary>
    /// すべてのサークル：{"halls": […], "genres": […], "originals": […], "rows": [[番号, 日, ホール, 場所, サークル名, 作者, ジャンル, R-18, X, [原作, …]], …]}。
    /// ホール・ジャンル・原作は、上の一覧の何番目か。
    /// </summary>
    internal static byte[] All(IReadOnlyList<ComikeBoardRow> rows)
    {
        var (halls, genres, originals) = (new Index(), new Index(), new Index());
        using var ms = new MemoryStream(1 << 20);
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteStartArray("rows");
            foreach (var r in rows)
            {
                w.WriteStartArray();
                w.WriteNumberValue(r.Id);
                w.WriteNumberValue(r.Day);
                w.WriteNumberValue(halls.Of(r.Hall));
                w.WriteStringValue(r.Place);
                w.WriteStringValue(r.Name);
                w.WriteStringValue(r.Author);
                w.WriteNumberValue(genres.Of(r.Genre));
                w.WriteNumberValue(r.Adult ? 1 : 0);
                w.WriteStringValue(r.X ?? "");
                if (r.Originals.Count > 0)
                {
                    w.WriteStartArray();
                    foreach (var o in r.Originals) w.WriteNumberValue(originals.Of(o));
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            w.WriteEndArray();
            foreach (var (name, index) in new[] { ("halls", halls), ("genres", genres), ("originals", originals) })
            {
                w.WriteStartArray(name);
                foreach (var s in index.Names) w.WriteStringValue(s);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>出てきた順に番号を付ける。</summary>
    private sealed class Index
    {
        private readonly Dictionary<string, int> _at = new(StringComparer.Ordinal);
        public List<string> Names { get; } = [];

        public int Of(string name)
        {
            if (_at.TryGetValue(name, out var i)) return i;
            Names.Add(name);
            return _at[name] = Names.Count - 1;
        }
    }

    // ---- 印とメモ ----

    /// <summary>
    /// 印（mark：must・want・maybe・extra・none）・メモ（memo）・買えたかの記録（buys）・回った（visited）を変え、X・pixiv の URL（links）を登録する。送られたものだけを変え、変えたあとのサークルを返す。
    /// 端末が見ていたメモと記録（seenMemo・seenBuys）も送る。その間に PC で書いた分とは行ごとに合わせ、外す（none）ときは、PC のものが違えば外さない（返ってきたサークルに印が残る）。
    /// </summary>
    private static JsonObject PlanJson(IReadOnlyDictionary<string, string> plan) => new(plan.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value))));

    /// <summary>端末の時計の時刻（とんでもない値は、今として扱う）。</summary>
    private static DateTimeOffset? TimeOf(long? ms) => ms is > 0 and < 253_402_300_799_999 ? DateTimeOffset.FromUnixTimeMilliseconds(ms.Value) : null;

    private static async Task<IResult> Save(HttpContext ctx, IComike comike, string eventId)
    {
        var req = await Req.JsonAsync(ctx);
        var (mark, memo, buys, visited, links) = (Req.Str(req, "mark"), Req.Str(req, "memo"), Req.Str(req, "buys"), Req.Bool(req, "visited"), Req.Str(req, "links"));
        if (mark is null && memo is null && buys is null && visited is null && links is null) throw ApiError.BadRequest("mark・memo・buys・visited・links のどれかを付けてください");
        if (memo is { Length: > 10_000 } || buys is { Length: > 10_000 } || links is { Length: > 10_000 }) throw ApiError.BadRequest("メモ・買えたかの記録・URL のどれかが長すぎます（1 万文字まで）");
        var saved = comike.Save(eventId, Id(ctx), new ComikeChange(mark is null ? null : MarkOf(mark), memo, Req.Str(req, "seenMemo")) { Buys = buys, SeenBuys = Req.Str(req, "seenBuys"), Visited = visited, VisitedAt = TimeOf(Req.Long(req, "visitedAt")), Links = links }) ?? throw NotFound();
        return Endpoints.Json(CircleJson(saved));
    }

    /// <summary>端末で選んだ絵 1 枚（本文は画像そのもの）。?kind=cut・menu・new・sample と、端末が絵ごとに付けた ?key=。入れたあとのサークルを返す。</summary>
    private static async Task<IResult> AddPicture(HttpContext ctx, IComike comike, string eventId)
    {
        ComikeShotKind? kind = Req.QueryStr(ctx, "kind") switch
        {
            "cut" => null, "menu" => ComikeShotKind.Menu, "new" => ComikeShotKind.New, "sample" => ComikeShotKind.Sample,
            _ => throw ApiError.BadRequest("kind は cut・menu・new・sample のどれかにしてください"),
        };
        var key = Req.QueryStr(ctx, "key");
        if (key.Length is 0 or > 100) throw ApiError.BadRequest("key を付けてください");
        if (ctx.Request.ContentLength is not (> 0 and <= MaxPicture)) throw ApiError.BadRequest("画像は 1 枚 20 MB までにしてください");
        using var image = new MemoryStream((int)ctx.Request.ContentLength.Value);
        await ctx.Request.Body.CopyToAsync(image, ctx.RequestAborted);
        try { return Endpoints.Json(CircleJson(comike.AddPicture(eventId, Id(ctx), kind, key, image.ToArray()) ?? throw NotFound())); }
        catch (InvalidDataException) { throw ApiError.BadRequest("この画像は読めませんでした"); }
    }

    // ---- 絵 ----

    private static Task<IResult> Cut(RemoteState st, HttpContext ctx, IComike comike, string eventId)
    {
        var file = comike.CutFile(eventId, Id(ctx)) ?? throw ApiError.NotFound("カットがありません");
        var cache = string.IsNullOrEmpty(ctx.Request.Query["v"]) ? "private, no-cache" : "private, max-age=31536000, immutable";
        return ShelfApi.Resized(st, ctx, file, CutPx, Media.Thumbs.DefaultQuality, cache);
    }

    /// <summary>お品書きと新刊（前に「サンプル」として入れた分も）。値段などの細かい字が読めるように、カットより大きく渡す（一覧の枠に並べる分は、size で小さく）。</summary>
    private static Task<IResult> Shot(RemoteState st, HttpContext ctx, IComike comike, string eventId, ComikeShotKind kind) => Picture(st, ctx, comike.ShotFile(eventId, Id(ctx), kind, Number(ctx)));

    private static int Number(HttpContext ctx) => int.Parse((string)ctx.Request.RouteValues["number"]!, CultureInfo.InvariantCulture);

    private static Task<IResult> Picture(RemoteState st, HttpContext ctx, string? path)
    {
        var file = path ?? throw ApiError.NotFound("その絵はありません");
        var px = int.TryParse(ctx.Request.Query["size"], out var size) ? Math.Clamp(size, 64, ShotPx) : ShotPx;
        return ShelfApi.Resized(st, ctx, file, px, Media.Thumbs.DefaultQuality, string.IsNullOrEmpty(ctx.Request.Query["v"]) ? "private, no-cache" : "private, max-age=31536000, immutable");
    }

    private static async Task<IResult> Work(RemoteState st, HttpContext ctx, IComike comike, string eventId)
    {
        var file = await comike.WorkImageAsync(eventId, Id(ctx), (string)ctx.Request.RouteValues["key"]!, ctx.RequestAborted) ?? throw ApiError.NotFound("作品の絵がありません");
        return await Raw(st, ctx, file, WorkPx, "private, max-age=2592000");
    }

    /// <summary>作者のアイコン（一覧・地図・詳しい画面で同じもの）。</summary>
    private static async Task<IResult> Face(RemoteState st, HttpContext ctx, IComike comike) =>
        await Raw(st, ctx, comike.FaceFile(Id(ctx)) ?? throw ApiError.NotFound("アイコンがありません"), FacePx, string.IsNullOrEmpty(ctx.Request.Query["v"]) ? "private, no-cache" : "private, max-age=31536000, immutable");

    /// <summary>取ってきたままのファイルは名前から種類が分からない（.img）ので、中身に合う名前で置いてから縮める。</summary>
    private static async Task<IResult> Raw(RemoteState st, HttpContext ctx, string file, int px, string cache)
    {
        var src = ShelfApi.Materialize(st, $"comike|{file}|{File.GetLastWriteTimeUtc(file).Ticks}", await File.ReadAllBytesAsync(file, ctx.RequestAborted));
        return await ShelfApi.Resized(st, ctx, src, px, Media.Thumbs.DefaultQuality, cache);
    }
}
