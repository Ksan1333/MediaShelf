using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Shelf;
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
            o["exists"] = Exists(r.Path);
        }
        return o;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Exists, long At)> Seen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>公開フォルダーがあるか。設定の画面が数秒ごとに聞くので、20 秒は前の答えを使う（眠っているディスクを起こし続けない）。</summary>
    private static bool Exists(string path)
    {
        var now = Environment.TickCount64;
        if (Seen.TryGetValue(path, out var last) && now - last.At < 20_000)
            return last.Exists;
        var exists = Directory.Exists(path);
        Seen[path] = (exists, now);
        return exists;
    }

    public static Task<IResult> Roots(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var arr = new JsonArray();
        foreach (var r in st.Db.Roots()) arr.Add(RootJson(r, caller.IsOwner));
        return Task.FromResult(Endpoints.Json(new JsonObject { ["roots"] = arr }));
    }

    public static RemoteRoot FindRoot(RemoteState st, long id)
        => st.Root(id) ?? throw ApiError.NotFound(Desk.WorkPlaces.IsWork(id) ? "この作品の場所が分からなくなりました。「整理」の一覧から開き直してください" : "公開フォルダーが見つかりません（PCで外された可能性があります）");

    /// <summary>
    /// フォルダーの中身。中身が前と同じなら（If-None-Match が ETag と合えば）、送らずに 304 を返す
    /// （外からモバイル通信で開き直したときのデータを減らす）。
    /// </summary>
    public static async Task<IResult> List(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var root = FindRoot(st, Req.QueryLong(ctx, "root"));
        var rel = Req.QueryStr(ctx, "path");
        var dir = root.Only is not null && rel.Length == 0 ? RemotePaths.ResolveExisting(root.Path, rel) : root.Resolve(rel);
        if (!Directory.Exists(dir)) throw ApiError.BadRequest("フォルダーではありません");
        var (entries, datesLeft) = await Task.Run(() => ListDir(st, root.Id, rel, dir, root.Only));
        var body = new JsonObject { ["root"] = RootJson(root, caller.IsOwner), ["path"] = rel, ["entries"] = entries };
        if (datesLeft > 0) body["datesLeft"] = datesLeft;
        var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());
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
            var dir = root.Resolve(rel);
            if (!Directory.Exists(dir)) throw ApiError.BadRequest("フォルダーではありません");
            picks.Add((root, rel, dir));
        }
        if (picks.Count == 0) throw ApiError.BadRequest("フォルダーを選んでください");
        if (picks.Count > 50) throw ApiError.BadRequest("選べるフォルダーは 50 個までです");
        var zone = st.Options.LocalZone;
        var gone = ctx.RequestAborted; // 端末が離れたら、たどるのも日時の読みもやめる
        var (items, truncated) = await Task.Run(() =>
        {
            // 同じ公開フォルダーの中で、ほかに選んだフォルダーの下にもあるものは 1 回だけ数える
            var seen = new HashSet<(long, string)>();
            var hidden = st.Hidden();
            var all = new List<(RemoteRoot Root, string Dir, FileItem File)>();
            var more = false;
            foreach (var (root, rel, dir) in picks)
            {
                var stack = new Stack<(string Rel, string Dir, int Depth)>();
                stack.Push((rel, dir, 0));
                while (stack.Count > 0 && !more)
                {
                    gone.ThrowIfCancellationRequested();
                    var (r, d, depth) = stack.Pop();
                    var subs = new List<(string Rel, string Full)>();
                    List<FileSystemInfo> infos;
                    try { infos = new DirectoryInfo(d).EnumerateFileSystemInfos().ToList(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                    foreach (var info in infos)
                    {
                        var name = info.Name;
                        if (!IsShown(info) || hidden(info.FullName)) continue;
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
                else
                {
                    f.TakenUnread = true;
                    need.Add((root.Id, f));
                }
            }
            try
            {
                Parallel.ForEach(need, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4), CancellationToken = gone }, n =>
                {
                    var t = MediaInfo.ReadTaken(n.File.Path, zone);
                    n.File.Taken = t?.AtMs;
                    n.File.TakenSrc = t?.SourceName;
                    n.File.TakenUnread = false;
                });
            }
            catch (OperationCanceledException)
            {
                need.RemoveAll(n => n.File.TakenUnread); // 読めた分だけ覚える
            }
            foreach (var g in need.GroupBy(n => n.Root)) st.Db.PutCache(g.Key, [.. g.Select(n => (n.File.Rel, new CacheRow(n.File.Size, n.File.Modified ?? 0, n.File.Taken, n.File.TakenSrc, null)))]);
            gone.ThrowIfCancellationRequested();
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
        public bool TakenUnread;
    }

    /// <summary>
    /// フォルダーの中身。写真・動画の撮影日時はキャッシュ（サイズと更新日時が同じとき）を使い、
    /// なければファイルから読んでキャッシュに入れる。待つのは少しの間だけで、まだ読んでいない数も返す（続きは裏で読む。<see cref="TakenDates"/>）。
    /// </summary>
    private static (JsonArray Entries, int DatesLeft) ListDir(RemoteState st, long rootId, string rel, string dir, IReadOnlySet<string>? only)
    {
        var dirs = new List<(string Name, long? Modified)>();
        var files = new List<FileItem>();
        var hidden = st.Hidden();
        foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos())
        {
            if (!IsShown(info) || hidden(info.FullName)) continue;
            var name = info.Name;
            if (only?.Contains(name) == false) continue;
            var t = FileTimes.Of(info);
            if (info is DirectoryInfo) dirs.Add((name, t.Modified));
            else if (info is FileInfo fi)
                files.Add(new FileItem { Name = name, Rel = RemotePaths.RelJoin(rel, name), Path = fi.FullName, Kind = MediaInfo.KindOf(name), Size = fi.Length, Modified = t.Modified, Created = t.Created });
        }

        var need = new List<FileItem>();
        foreach (var f in files)
        {
            if (f.Kind is not (MediaKind.Image or MediaKind.Video)) continue;
            var c = st.Db.Cache(rootId, f.Rel);
            if (c is not null && c.Size == f.Size && c.Mtime == f.Modified)
            {
                f.Taken = c.Taken;
                f.TakenSrc = c.TakenSrc;
            }
            else need.Add(f);
        }
        var left = 0;
        if (need.Count > 0)
        {
            // 新しいものから読む（画面の初めに並ぶものの日時を先に分かるようにする）
            var read = st.Dates.Read(rootId, rel, [.. need.OrderByDescending(f => f.Modified).Select(f => new DateRequest(f.Rel, f.Path, f.Size, f.Modified))]);
            foreach (var f in need)
            {
                f.TakenUnread = !read.TryGetValue(f.Rel, out var t);
                if (f.TakenUnread) left++;
                f.Taken = t?.AtMs;
                f.TakenSrc = t?.SourceName;
            }
        }

        var arr = new JsonArray();
        foreach (var (name, modified) in dirs.OrderBy(d => d.Name.ToLowerInvariant(), StringComparer.Ordinal))
            arr.Add(new JsonObject { ["name"] = name, ["kind"] = "dir", ["modified"] = modified });
        foreach (var f in files.OrderBy(f => f.Name.ToLowerInvariant(), StringComparer.Ordinal))
        {
            var o = new JsonObject
            {
                ["name"] = f.Name,
                ["kind"] = MediaInfo.KindName(f.Kind),
                ["size"] = f.Size,
                ["modified"] = f.Modified,
                ["created"] = f.Created,
                ["taken"] = f.Taken,
                ["takenSource"] = f.TakenSrc,
                ["mime"] = MediaInfo.MimeOf(f.Name),
            };
            if (f.TakenUnread) o["takenUnread"] = true;
            if (OpenAs(f.Name, st.Options.Books) is { } open) o["open"] = open;
            arr.Add(o);
        }
        return (arr, left);
    }

    /// <summary>一覧に出すもの（このアプリの道で表せない名前・リンク・隠しファイルは出さない）。</summary>
    public static bool IsShown(FileSystemInfo info) => RemotePaths.IsValidSegment(info.Name) && !FileTimes.IsHidden(info.Name, info) && !RemotePaths.IsLink(info);

    /// <summary>写真・動画のほかに、画面で開けるもの（audio・text・book）。</summary>
    private static string? OpenAs(string name, IBookFiles? books) => MediaInfo.OpenAs(name) ?? (books?.CanOpen(name) == true ? "book" : null);

    /// <summary>見つけたもの 1 つ（<see cref="FolderApi.Find"/>）。撮影日時は、ファイルを開いて読むのに時間がかかるので付けない。</summary>
    public static JsonObject EntryJson(FileSystemInfo info, IBookFiles? books)
    {
        var o = new JsonObject { ["name"] = info.Name, ["kind"] = info is DirectoryInfo ? "dir" : MediaInfo.KindName(MediaInfo.KindOf(info.Name)), ["modified"] = FileTimes.Of(info).Modified };
        if (info is not FileInfo file) return o;
        o["size"] = file.Length;
        o["mime"] = MediaInfo.MimeOf(file.Name);
        if (OpenAs(file.Name, books) is { } open) o["open"] = open;
        return o;
    }
}
