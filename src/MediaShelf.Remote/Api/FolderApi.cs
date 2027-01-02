using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Shelf;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// PC のフォルダーを見る（2026-12-16 ユーザー希望「PCデータを閲覧したい」）：名前で探す・文字のファイルを読む・書庫と PDF を本として開く。
/// 写真・動画・音声は /api/file・/api/preview をそのまま使う。
/// </summary>
internal static class FolderApi
{
    /// <summary>見つけるのは、ここまで（たいていは言葉が短すぎるとき）。</summary>
    public const int MaxFound = 500;

    /// <summary>
    /// 開いているフォルダーの下を、名前で探す。大きなドライブを全部たどると何分もかかるので、近いフォルダーから順に調べ、見つけるたびに 1 行の JSON を返す。
    /// 途中の {"seen": 調べたフォルダーの数}、最後の {"end": true, "more": まだあるか} もまざる。端末がやめれば（つながりを切れば）止まる。
    /// 空白で区切った言葉の全部が、そこまでのフォルダーと自分の名前のどこかにあり、1 つは自分の名前にあるものを見つける。
    /// </summary>
    public static Task<IResult> Find(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var root = BrowseApi.FindRoot(st, Req.QueryLong(ctx, "root"));
        var rel = Req.QueryStr(ctx, "path");
        var dir = root.Resolve(rel);
        if (!Directory.Exists(dir)) throw ApiError.BadRequest("フォルダーではありません");
        var words = Key(Req.QueryStr(ctx, "q")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) throw ApiError.BadRequest("探す名前を入れてください");
        ctx.Response.Headers.CacheControl = "no-store";
        return Task.FromResult(Results.Stream(async stream =>
        {
            try { await WalkAsync(st, stream, rel, dir, words, ctx.RequestAborted); }
            catch (OperationCanceledException) { } // 端末がやめた
        }, "application/x-ndjson"));
    }

    private static async Task WalkAsync(RemoteState st, Stream stream, string rel, string dir, string[] words, CancellationToken ct)
    {
        var lines = new StringBuilder();
        async Task Send()
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(lines.ToString()), ct);
            await stream.FlushAsync(ct);
            lines.Clear();
        }
        var queue = new Queue<(string Rel, string Full, string Key)>([(rel, dir, "")]);
        var (seen, found, since, hidden) = (0, 0, Stopwatch.StartNew(), st.Hidden());
        while (queue.Count > 0 && found < MaxFound)
        {
            ct.ThrowIfCancellationRequested();
            var at = queue.Dequeue();
            List<FileSystemInfo> infos;
            try { infos = [.. new DirectoryInfo(at.Full).EnumerateFileSystemInfos()]; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { infos = []; }
            seen++;
            foreach (var info in infos.OrderBy(i => i is not DirectoryInfo).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (!BrowseApi.IsShown(info) || hidden(info.FullName)) continue;
                var key = Key(info.Name);
                if (info is DirectoryInfo) queue.Enqueue((RemotePaths.RelJoin(at.Rel, info.Name), info.FullName, $"{at.Key} {key}"));
                if (found >= MaxFound || !words.Any(w => key.Contains(w, StringComparison.Ordinal))
                    || !words.All(w => key.Contains(w, StringComparison.Ordinal) || at.Key.Contains(w, StringComparison.Ordinal))) continue;
                var entry = BrowseApi.EntryJson(info, st.Options.Books);
                entry["dir"] = at.Rel;
                lines.Append(entry.ToJsonString()).Append('\n');
                found++;
            }
            if (since.ElapsedMilliseconds < 250) continue;
            lines.Append(new JsonObject { ["seen"] = seen }.ToJsonString()).Append('\n');
            await Send();
            since.Restart();
        }
        lines.Append(new JsonObject { ["seen"] = seen }.ToJsonString()).Append('\n');
        // 文字に起こした動画・音声は、起こした文（セリフ）でも探す（2026-12-21）。押すとその所から再生する
        foreach (var hit in st.ShelfService?.Shelf.FindSpoken(dir, words, MaxSpoken) ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var file = new FileInfo(hit.Path);
            if (!file.Exists || hidden(file.FullName) || Path.GetRelativePath(dir, file.DirectoryName!) is var sub && (sub.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(sub)))
                continue;
            var entry = BrowseApi.EntryJson(file, st.Options.Books);
            entry["dir"] = sub == "." ? rel : RemotePaths.RelJoin(rel, sub.Replace('\\', '/'));
            entry["at"] = hit.StartMs / 1000.0;
            entry["said"] = hit.Text;
            lines.Append(entry.ToJsonString()).Append('\n');
        }
        lines.Append(new JsonObject { ["end"] = true, ["more"] = found >= MaxFound }.ToJsonString()).Append('\n');
        await Send();
    }

    /// <summary>起こした文で見つける行の数。</summary>
    private const int MaxSpoken = 50;

    /// <summary>比べる形（全角・半角と、大文字・小文字を区別しない）。</summary>
    private static string Key(string s) => Shelf.SeriesGrouper.Nfkc(s).ToLowerInvariant();

    /// <summary>文字のファイルの中身（長いものは初めの 1 MB だけ）。</summary>
    public static Task<IResult> Text(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var (path, name) = TransferApi.ExistingFile(st, ctx);
        var (text, cut) = TextFile.Read(path) ?? throw new ApiError(422, "not_text", "文字のファイルではないので、ここでは表示できません");
        ctx.Response.Headers.CacheControl = "private, no-cache";
        return Task.FromResult(Endpoints.Json(new JsonObject { ["name"] = name, ["text"] = text, ["cut"] = cut }));
    }

    /// <summary>
    /// 書庫・PDF を本として開く。返す id は、棚の作品と同じように /api/shelf/works/{id} で読める。
    /// volume=1 なら、巻ごとの書庫を入れた作品の中の巻は、その作品（1 冊）として開けるように id と始めのページ（page）を返す（続きからが PC と合う）。
    /// </summary>
    public static Task<IResult> Book(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var root = BrowseApi.FindRoot(st, Req.QueryLong(ctx, "root"));
        var (path, name) = TransferApi.ExistingFile(st, ctx);
        if (st.Options.Books is not { } books || !books.CanOpen(name)) throw ApiError.BadRequest("本として開けない種類のファイルです");
        if (ctx.Request.Query["volume"] == "1" && books.VolumeOf(path) is { } volume)
            return Task.FromResult(Endpoints.Json(new JsonObject { ["id"] = volume.WorkId, ["page"] = volume.Page }));
        var id = books.WorkOf(path) ?? FileBooks.IdOf(root.Id, Req.QueryStr(ctx, "path"), path);
        return Task.FromResult(Endpoints.Json(new JsonObject { ["id"] = id }));
    }
}
