using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// 音声の画面（/api/audio...）：台本を再生に合わせて送る・片側からしか出ていない音を見つけて直す。
/// 台本と言葉の照らし合わせと、音の大きさを測るのは PC で行い、端末は結果だけを受け取る。直すのは端末の再生のときだけで、ファイルは変えない。
/// </summary>
internal static class AudioApi
{
    private const int MostScripts = 40, DeepestFolder = 4;

    private static readonly string[] ScriptTypes = [".txt", ".md", ".lrc", ".srt", ".vtt", ".ass", ".ssa"];

    /// <summary>音を測るのは 1 曲ずつ（曲を全部読むので）。</summary>
    private static readonly SemaphoreSlim Measuring = new(1, 1);

    public static void Map(WebApplication app, RemoteState st)
    {
        app.MapGet("/api/audio", (HttpContext ctx) => About(st, ctx));
        app.MapGet("/api/audio/script", (Delegate)((HttpContext ctx) => Script(st, ctx)));
        app.MapGet("/api/audio/side", (Delegate)((HttpContext ctx) => Side(st, ctx)));
        app.MapPost("/api/audio/side", (Delegate)((HttpContext ctx) => SetSide(st, ctx)));
        app.MapPost("/api/audio/hear", (Delegate)((HttpContext ctx) => Hear(st, ctx)));
    }

    private static (RemoteRoot Root, string Rel, string Path) Track(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var root = BrowseApi.FindRoot(st, Req.QueryLong(ctx, "root"));
        return (root, Req.QueryStr(ctx, "path"), TransferApi.ExistingFile(st, ctx).Path);
    }

    /// <summary>曲と一緒に見られる台本・両方から出す作品か・字幕の元。</summary>
    private static IResult About(RemoteState st, HttpContext ctx)
    {
        var (root, _, track) = Track(st, ctx);
        ctx.Response.Headers.CacheControl = "private, no-cache";
        return Endpoints.Json(new JsonObject
        {
            ["scripts"] = new JsonArray([.. Scripts(root, track, st.ShelfService?.Shelf.AlbumFolder(track)).Select(s => (JsonNode)new JsonObject { ["path"] = s, ["name"] = Path.GetFileName(s) })]),
            ["both"] = st.ShelfService?.Shelf.BothSides(track) ?? false,
            ["words"] = st.ShelfService?.Shelf.WordsOf(track) ?? ShelfWords.None,
        });
    }

    /// <summary>作品のフォルダー（分からなければ、曲と同じフォルダー）の中の文字のファイル。近いフォルダーのものから。</summary>
    internal static IReadOnlyList<string> Scripts(RemoteRoot root, string track, string? album)
    {
        if (root.Only is not null)
            return []; // ファイルの束の作品は、決めたファイルしか見せない
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path));
        var beside = Path.GetDirectoryName(track)!;
        var from = album is not null && (IsUnder(album, top) || IsUnder(top, album)) ? album.Length > top.Length ? album : top : beside;
        var found = new List<string>();
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = DeepestFolder, IgnoreInaccessible = true };
        foreach (var file in Directory.EnumerateFiles(from, "*", options).Where(f => ScriptTypes.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)).Take(MostScripts * 4))
        {
            var rel = Path.GetRelativePath(top, file).Replace('\\', '/');
            try
            {
                root.Resolve(rel); // 見せないもの（鍵付きのコレクションの作品）は出さない
                found.Add(rel);
            }
            catch (RemotePathException)
            {
            }
        }
        var here = Path.GetRelativePath(top, beside).Replace('\\', '/');
        return [.. found.OrderBy(f => (Path.GetDirectoryName(f)?.Replace('\\', '/') is { Length: > 0 } folder ? folder : ".") == here ? 0 : 1)
            .ThenBy(f => f, StringComparer.CurrentCultureIgnoreCase).Take(MostScripts)];
    }

    private static bool IsUnder(string path, string folder) =>
        path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 台本の行と、その行を読み始める時刻（秒。合わなかった行は null）。why は、再生に合わせられないわけ（<see cref="ShelfScript"/>）。
    /// </summary>
    private static async Task<IResult> Script(RemoteState st, HttpContext ctx)
    {
        var (root, _, track) = Track(st, ctx);
        var file = root.Resolve(Req.QueryStr(ctx, "script"));
        if (!File.Exists(file)) throw ApiError.BadRequest("ファイルではありません");
        var (text, cut) = TextFile.Read(file) ?? throw new ApiError(422, "not_text", "文字のファイルではないので、ここでは表示できません");
        var script = st.ShelfService?.Shelf is { } shelf ? await Task.Run(() => shelf.FollowScript(track, file, text), ctx.RequestAborted) : null;
        var lines = script?.Lines ?? text.ReplaceLineEndings("\n").Split('\n');
        ctx.Response.Headers.CacheControl = "private, no-cache";
        return Endpoints.Json(new JsonObject
        {
            ["lines"] = new JsonArray([.. lines.Select(l => (JsonNode)JsonValue.Create(l))]),
            ["starts"] = script?.Starts is { } starts ? new JsonArray([.. starts.Select(s => s is { } ms ? (JsonNode)JsonValue.Create(ms / 1000.0) : null)]) : null,
            ["why"] = script?.Why,
            ["cut"] = cut,
        });
    }

    /// <summary>片側からしか音が出ていなければ、その側（left・right）。初めての曲は、全部を読むので数秒かかる。</summary>
    private static async Task<IResult> Side(RemoteState st, HttpContext ctx)
    {
        var (_, _, track) = Track(st, ctx);
        string? side = null;
        if (st.ShelfService?.Shelf is { } shelf)
        {
            await Measuring.WaitAsync(ctx.RequestAborted);
            try
            {
                side = await Task.Run(() => shelf.OnlySide(track, ctx.RequestAborted), ctx.RequestAborted);
            }
            finally
            {
                Measuring.Release();
            }
        }
        ctx.Response.Headers.CacheControl = "private, no-cache";
        return Endpoints.Json(new JsonObject { ["side"] = side });
    }

    /// <summary>
    /// 曲の聞き取りを PC の MediaShelf に頼む（start）・様子を聞く。端末が送るのは公開フォルダーの中の場所だけで、PC の中の場所にするのはここ。
    /// 返事の hearing が false になったら、終わった（字幕を取り直せばよい）。
    /// </summary>
    private static async Task<IResult> Hear(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var req = await Req.JsonAsync(ctx);
        var root = BrowseApi.FindRoot(st, Req.Long(req, "root") ?? throw ApiError.BadRequest("root を付けてください"));
        var track = root.Resolve(Req.Str(req, "path") ?? "");
        if (!File.Exists(track)) throw ApiError.BadRequest("ファイルではありません");
        var reply = await DeskApi.AskAsync(st, "hear", new JsonObject { ["path"] = track, ["start"] = Req.Bool(req, "start") ?? false }, ctx.RequestAborted);
        return Endpoints.Json(reply.Json);
    }

    /// <summary>「両方から出す」を作品ごとに覚える（PC の音声の画面と同じもの）。</summary>
    private static async Task<IResult> SetSide(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var req = await Req.JsonAsync(ctx);
        var root = BrowseApi.FindRoot(st, Req.Long(req, "root") ?? throw ApiError.BadRequest("root を付けてください"));
        var track = root.Resolve(Req.Str(req, "path") ?? "");
        if (!File.Exists(track)) throw ApiError.BadRequest("ファイルではありません");
        var both = Req.Bool(req, "both") ?? throw ApiError.BadRequest("both を付けてください");
        return Endpoints.Json(new JsonObject { ["saved"] = st.ShelfService?.Shelf.SetBothSides(track, both) ?? false });
    }
}
