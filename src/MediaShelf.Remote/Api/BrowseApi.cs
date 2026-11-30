using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>公開フォルダーとフォルダーの中身（MediaRelay の api/browse.rs）。</summary>
internal static class BrowseApi
{
    public static JsonObject RootJson(RemoteRoot r, bool owner)
    {
        var o = new JsonObject { ["id"] = r.Id, ["name"] = r.Name, ["writable"] = r.Writable };
        if (owner)
        {
            o["path"] = r.Path;
            o["exists"] = Directory.Exists(r.Path);
        }
        return o;
    }

    public static Task<IResult> Roots(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var arr = new JsonArray();
        foreach (var r in st.Db.Roots()) arr.Add(RootJson(r, caller.IsOwner));
        return Task.FromResult(Endpoints.Json(new JsonObject { ["roots"] = arr }));
    }

    public static RemoteRoot FindRoot(RemoteState st, long id)
        => st.Db.Root(id) ?? throw ApiError.NotFound("公開フォルダーが見つかりません（PCで外された可能性があります）");

    /// <summary>
    /// フォルダーの中身。中身が前と同じなら（If-None-Match が ETag と合えば）、送らずに 304 を返す
    /// （外からモバイル通信で開き直したときのデータを減らす）。
    /// </summary>
    public static async Task<IResult> List(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var root = FindRoot(st, Req.QueryLong(ctx, "root"));
        var rel = Req.QueryStr(ctx, "path");
        var dir = RemotePaths.ResolveExisting(root.Path, rel);
        if (!Directory.Exists(dir)) throw ApiError.BadRequest("フォルダーではありません");
        var entries = await Task.Run(() => ListDir(st.Db, root.Id, rel, dir, st.Options.LocalZone));
        var body = new JsonObject { ["root"] = RootJson(root, caller.IsOwner), ["path"] = rel, ["entries"] = entries }.ToJsonString();
        var bytes = Encoding.UTF8.GetBytes(body);
        var etag = $"W/\"{Convert.ToHexStringLower(SHA256.HashData(bytes))[..24]}\"";
        const string Cache = "private, no-cache";
        if (TransferApi.EtagMatches(ctx, etag)) return TransferApi.NotModified(ctx, etag, Cache);
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = Cache;
        return Results.Bytes(bytes, "application/json");
    }

    private sealed class FileItem
    {
        public required string Name, Rel, Path;
        public MediaKind Kind;
        public long Size;
        public long? Modified, Created, Taken;
        public string? TakenSrc;
    }

    /// <summary>
    /// フォルダーの中身。写真・動画の撮影日時はキャッシュ（サイズと更新日時が同じとき）を使い、
    /// なければファイルから読んでキャッシュに入れる（何スレッドかで並べて読む）。
    /// </summary>
    public static JsonArray ListDir(RemoteDb db, long rootId, string rel, string dir, TimeZoneInfo zone)
    {
        var dirs = new List<(string Name, long? Modified)>();
        var files = new List<FileItem>();
        foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            var name = info.Name;
            if (!RemotePaths.IsValidSegment(name)) continue; // 開けない名前（このアプリのパスで表せない）は出さない
            if (info.LinkTarget is not null) continue;       // シンボリックリンク・ジャンクションは辿らない
            if (FileTimes.IsHidden(name, info)) continue;
            var t = FileTimes.Of(info);
            if (info is DirectoryInfo) dirs.Add((name, t.Modified));
            else if (info is FileInfo fi)
                files.Add(new FileItem { Name = name, Rel = RemotePaths.RelJoin(rel, name), Path = fi.FullName, Kind = MediaInfo.KindOf(name), Size = fi.Length, Modified = t.Modified, Created = t.Created });
        }

        var need = new List<FileItem>();
        foreach (var f in files)
        {
            if (f.Kind is not (MediaKind.Image or MediaKind.Video)) continue;
            var c = db.Cache(rootId, f.Rel);
            if (c is not null && c.Size == f.Size && c.Mtime == f.Modified)
            {
                f.Taken = c.Taken;
                f.TakenSrc = c.TakenSrc;
            }
            else need.Add(f);
        }
        if (need.Count > 0)
        {
            Parallel.ForEach(need, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) }, f =>
            {
                var t = MediaInfo.ReadTaken(f.Path, zone);
                f.Taken = t?.AtMs;
                f.TakenSrc = t?.SourceName;
            });
            foreach (var f in need) db.PutCache(rootId, f.Rel, new CacheRow(f.Size, f.Modified ?? 0, f.Taken, f.TakenSrc, null));
        }

        var arr = new JsonArray();
        foreach (var (name, modified) in dirs.OrderBy(d => d.Name.ToLowerInvariant(), StringComparer.Ordinal))
            arr.Add(new JsonObject { ["name"] = name, ["kind"] = "dir", ["modified"] = modified });
        foreach (var f in files.OrderBy(f => f.Name.ToLowerInvariant(), StringComparer.Ordinal))
        {
            arr.Add(new JsonObject
            {
                ["name"] = f.Name,
                ["kind"] = MediaInfo.KindName(f.Kind),
                ["size"] = f.Size,
                ["modified"] = f.Modified,
                ["created"] = f.Created,
                ["taken"] = f.Taken,
                ["takenSource"] = f.TakenSrc,
                ["mime"] = MediaInfo.MimeOf(f.Name),
            });
        }
        return arr;
    }
}
