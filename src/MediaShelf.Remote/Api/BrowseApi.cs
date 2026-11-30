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

    /// <summary>[Videos] で返す動画の数の上限（それを超えたら truncated）。</summary>
    public const int MaxVideos = 5000;

    /// <summary>
    /// 選んだフォルダー（`f=<公開フォルダーの id>:<相対パス>`、いくつでも）と、その下のフォルダーの動画（2026-12-01 ユーザー
    /// 「動画はどのフォルダを読むか選べるようにしたい」）。MediaShelf Pocket の「動画」の「PC」が使う。
    /// 隠しファイル・リンク・受信途中のフォルダーは辿らない。並びは公開フォルダー、フォルダー、名前の順。
    /// </summary>
    public static async Task<IResult> Videos(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var picks = new List<(RemoteRoot Root, string Rel, string Dir)>();
        foreach (var f in ctx.Request.Query["f"])
        {
            if (string.IsNullOrEmpty(f)) continue;
            var colon = f.IndexOf(':');
            if (colon <= 0 || !long.TryParse(f.AsSpan(0, colon), out var id)) throw ApiError.BadRequest("フォルダーの指定が正しくありません");
            var root = FindRoot(st, id);
            var rel = f[(colon + 1)..];
            var dir = RemotePaths.ResolveExisting(root.Path, rel);
            if (!Directory.Exists(dir)) throw ApiError.BadRequest("フォルダーではありません");
            picks.Add((root, rel, dir));
        }
        if (picks.Count == 0) throw ApiError.BadRequest("フォルダーを選んでください");
        if (picks.Count > 50) throw ApiError.BadRequest("選べるフォルダーは 50 個までです");
        var zone = st.Options.LocalZone;
        var (items, truncated) = await Task.Run(() =>
        {
            // 同じ公開フォルダーの中で、ほかに選んだフォルダーの下にもあるものは 1 回だけ数える
            var seen = new HashSet<(long, string)>();
            var all = new List<(RemoteRoot Root, string Dir, FileItem File)>();
            var more = false;
            foreach (var (root, rel, dir) in picks)
            {
                var stack = new Stack<(string Rel, string Dir, int Depth)>();
                stack.Push((rel, dir, 0));
                while (stack.Count > 0 && !more)
                {
                    var (r, d, depth) = stack.Pop();
                    var subs = new List<(string Rel, string Full)>();
                    List<FileSystemInfo> infos;
                    try { infos = new DirectoryInfo(d).EnumerateFileSystemInfos().ToList(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    foreach (var info in infos)
                    {
                        var name = info.Name;
                        if (!RemotePaths.IsValidSegment(name) || info.LinkTarget is not null || FileTimes.IsHidden(name, info)) continue;
                        if (info is DirectoryInfo di)
                        {
                            if (depth < 32) subs.Add((RemotePaths.RelJoin(r, name), di.FullName));
                            continue;
                        }
                        if (info is not FileInfo fi || MediaInfo.KindOf(name) != MediaKind.Video) continue;
                        var fr = RemotePaths.RelJoin(r, name);
                        if (!seen.Add((root.Id, fr.ToLowerInvariant()))) continue;
                        if (all.Count >= MaxVideos) { more = true; break; }
                        var t = FileTimes.Of(info);
                        all.Add((root, r, new FileItem { Name = name, Rel = fr, Path = fi.FullName, Kind = MediaKind.Video, Size = fi.Length, Modified = t.Modified, Created = t.Created }));
                    }
                    foreach (var sd in subs) stack.Push((sd.Rel, sd.Full, depth + 1));
                }
            }
            var need = new List<(long Root, FileItem File)>();
            foreach (var (root, _, f) in all)
            {
                var c = st.Db.Cache(root.Id, f.Rel);
                if (c is not null && c.Size == f.Size && c.Mtime == f.Modified)
                {
                    f.Taken = c.Taken;
                    f.TakenSrc = c.TakenSrc;
                }
                else need.Add((root.Id, f));
            }
            Parallel.ForEach(need, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4) }, n =>
            {
                var t = MediaInfo.ReadTaken(n.File.Path, zone);
                n.File.Taken = t?.AtMs;
                n.File.TakenSrc = t?.SourceName;
            });
            foreach (var (rid, f) in need) st.Db.PutCache(rid, f.Rel, new CacheRow(f.Size, f.Modified ?? 0, f.Taken, f.TakenSrc, null));
            var arr = new JsonArray();
            foreach (var (root, d, f) in all.OrderBy(x => x.Root.Id).ThenBy(x => x.Dir.ToLowerInvariant(), StringComparer.Ordinal).ThenBy(x => x.File.Name.ToLowerInvariant(), StringComparer.Ordinal))
            {
                arr.Add(new JsonObject
                {
                    ["root"] = root.Id,
                    ["rootName"] = root.Name,
                    ["dir"] = d,
                    ["name"] = f.Name,
                    ["kind"] = "video",
                    ["size"] = f.Size,
                    ["modified"] = f.Modified,
                    ["created"] = f.Created,
                    ["taken"] = f.Taken,
                    ["takenSource"] = f.TakenSrc,
                    ["mime"] = MediaInfo.MimeOf(f.Name),
                });
            }
            return (arr, more);
        });
        return Endpoints.Json(new JsonObject { ["items"] = items, ["truncated"] = truncated });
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
