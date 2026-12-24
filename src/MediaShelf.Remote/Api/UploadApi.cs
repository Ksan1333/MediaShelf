using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Security;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// スマホ（ブラウザー）→ PC：分けて送り、途中から続けられる受信（MediaRelay の api/upload.rs）。
/// 1. POST /api/upload/init：名前・サイズ・SHA-256・元の更新日時・撮影日時を送る。保存先に同じ中身があれば exists、
///    途中まで受け取っていれば resume（続きの位置）、なければ new。
/// 2. PATCH /api/upload/{id}（Content-Range: bytes 開始-終わり/全体）：中身を 8 MiB ずつ送る。
/// 3. POST /api/upload/{id}/complete：SHA-256 を確かめ、保存先へ移し、日時を戻す。
/// 受信途中のファイルは公開フォルダーの直下の隠しフォルダー（.mediashelf-uploads）に置く（最後は名前を変えるだけで移せる）。
/// 日時：更新日時＝元のファイルの更新日時、作成日時＝撮影日時（ファイルの中の EXIF など → スマホが送った撮影日時 → 元の更新日時の順）。
/// </summary>
internal static class UploadApi
{
    /// <summary>1 回に送る大きさの目安。</summary>
    public const long ChunkSize = 8 * 1024 * 1024;
    /// <summary>1 回に受け取る大きさの上限。</summary>
    private const long MaxChunk = 64 * 1024 * 1024;
    /// <summary>受け取りの途中で、これだけ何も届かなければ切れたとみなす。</summary>
    private static readonly TimeSpan ChunkIdleTimeout = TimeSpan.FromSeconds(60);

    /// <summary>今書いている受信（同じ受信に同時に書かないため）。</summary>
    private static readonly ConcurrentDictionary<string, byte> Busy = new();

    private sealed class BusyGuard : IDisposable
    {
        private readonly string _id;
        public BusyGuard(string id)
        {
            if (!Busy.TryAdd(id, 0)) throw ApiError.Conflict("busy", "このファイルは別の通信で受け取り中です。少し待ってからやり直してください");
            _id = id;
        }
        public void Dispose() => Busy.TryRemove(_id, out _);
    }

    private static string UploadDir(string root) => Path.Combine(root, RemotePaths.UploadDir);

    public static string PartPath(string root, string id) => Path.Combine(UploadDir(root), id + ".part");

    /// <summary>受け取りかけのファイルと、空になった隠しフォルダーを消す（公開をやめたとき）。消せないものは残す。</summary>
    public static void DeleteParts(string root, IReadOnlyList<UploadRow> uploads)
    {
        if (uploads.Count == 0) return;
        try
        {
            foreach (var u in uploads) File.Delete(PartPath(root, u.Id));
            if (!Directory.EnumerateFileSystemEntries(UploadDir(root)).Any()) Directory.Delete(UploadDir(root));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static string Sha256File(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1024 * 1024);
        return Convert.ToHexStringLower(SHA256.HashData(f));
    }

    /// <summary>
    /// 保存先のフォルダーに、want（送られてきた名前）と同じ名前（または名前がぶつかって付けた「名前 (2)」など）で、
    /// 同じ中身（サイズと SHA-256 が同じ）のファイルがあれば、その名前。名前が違えば、中身が同じでも別のファイルとして保存する。
    /// SHA-256 は日時のキャッシュと一緒に覚えておき、ファイルが変わるまで使い回す。
    /// </summary>
    internal static string? FindSame(RemoteDb db, long rootId, string dirRel, string dir, string want, long size, string sha256, TimeZoneInfo zone)
    {
        if (!Directory.Exists(dir)) return null;
        foreach (var fi in new DirectoryInfo(dir).EnumerateFiles())
        {
            if (fi.Length != size || RemotePaths.IsLink(fi)) continue;
            var name = fi.Name;
            if (!RemotePaths.IsValidSegment(name) || !RemotePaths.IsSameOrNumbered(name, want)) continue;
            var rel = RemotePaths.RelJoin(dirRel, name);
            var mtime = FileTimes.ToMs(fi.LastWriteTimeUtc);
            var cached = db.Cache(rootId, rel);
            if (cached is not null && (cached.Size != size || cached.Mtime != mtime)) cached = null;
            var hash = cached?.Sha256;
            if (hash is null)
            {
                hash = Sha256File(fi.FullName);
                long? taken; string? src;
                if (cached is not null) (taken, src) = (cached.Taken, cached.TakenSrc);
                else
                {
                    var t = MediaInfo.ReadTaken(fi.FullName, zone);
                    (taken, src) = (t?.AtMs, t?.SourceName);
                }
                db.PutCache(rootId, rel, new CacheRow(size, mtime, taken, src, hash));
            }
            if (hash.Equals(sha256, StringComparison.OrdinalIgnoreCase)) return name;
        }
        return null;
    }

    private static void History(RemoteState st, Caller caller, string name, string? rel, long rootId, string status, string? detail)
    {
        try { st.Db.AddHistory(new NewHistory(caller.DeviceId, caller.Name, "up", name, rel, rootId, status, detail)); }
        catch (SqliteError) { }
    }

    private static RemoteRoot WritableRoot(RemoteState st, long id, string what)
    {
        var root = BrowseApi.FindRoot(st, id);
        if (!root.Writable) throw ApiError.Forbidden($"この公開フォルダーには{what}（PCで「スマホから保存できる」をオンにしてください）");
        if (!Directory.Exists(root.Path)) throw ApiError.Conflict("root_missing", "公開フォルダーが見つかりません（ドライブが外れていないか確かめてください）");
        return root;
    }

    /// <summary>POST /api/folder：保存できる公開フォルダーの中にフォルダーを作る。もうあれば作らずに exists を返す。</summary>
    public static async Task<IResult> CreateFolder(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var req = await Req.JsonAsync(ctx);
        var root = WritableRoot(st, Req.Long(req, "root") ?? throw ApiError.BadRequest("root を付けてください"), "作れません");
        var name = (Req.Str(req, "name") ?? "").Trim();
        var dir = Req.Str(req, "dir") ?? "";
        if (name.StartsWith('.') || !RemotePaths.IsValidSegment(name))
            throw ApiError.BadRequest($"「{name}」はフォルダーの名前に使えません（\\ / : * ? \" < > | や、. で始まる名前・末尾の . や空白は使えません）");
        var parent = root.Resolve(dir);
        if (!Directory.Exists(parent)) throw ApiError.BadRequest("作る場所がフォルダーではありません");
        var rel = RemotePaths.RelJoin(dir, name);
        var target = Path.Combine(parent, name);
        if (Directory.Exists(target)) return Endpoints.Json(new JsonObject { ["status"] = "exists", ["name"] = name, ["path"] = rel });
        if (File.Exists(target)) throw ApiError.Conflict("file_exists", $"同じ名前のファイル「{name}」があります");
        Directory.CreateDirectory(target);
        return Endpoints.Json(new JsonObject { ["status"] = "created", ["name"] = name, ["path"] = rel });
    }

    public static async Task<IResult> Init(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var req = await Req.JsonAsync(ctx);
        var rootId = Req.Long(req, "root") ?? throw ApiError.BadRequest("root を付けてください");
        var root = WritableRoot(st, rootId, "保存できません");
        var dir = Req.Str(req, "dir") ?? "";
        RemotePaths.Segments(dir);
        var sha = (Req.Str(req, "sha256") ?? "").ToLowerInvariant();
        if (sha.Length != 64 || !sha.All(char.IsAsciiHexDigit)) throw ApiError.BadRequest("sha256 は 64 文字の 16 進数にしてください");
        var size = Req.Long(req, "size") ?? throw ApiError.BadRequest("size を付けてください");
        if (size < 0) throw ApiError.BadRequest("size が負です");
        var modified = Req.Long(req, "modified") ?? throw ApiError.BadRequest("modified を付けてください");
        var taken = Req.Long(req, "taken");
        var name = RemotePaths.SanitizeName(Req.Str(req, "name") ?? "");
        var destDir = RemotePaths.Join(root.Path, dir);
        if (Directory.Exists(destDir)) root.Resolve(dir);

        // 同じ中身がもうある
        var same = await Task.Run(() => FindSame(st.Db, root.Id, dir, destDir, name, size, sha, st.Options.LocalZone));
        if (same is not null)
        {
            var rel = RemotePaths.RelJoin(dir, same);
            History(st, caller, name, rel, rootId, "exists", null);
            return Endpoints.Json(new JsonObject { ["status"] = "exists", ["name"] = same, ["path"] = rel });
        }

        var deviceId = caller.DeviceId ?? 0;
        // 途中まで受け取っている
        if (st.Db.FindUpload(deviceId, rootId, dir, name, sha) is { } u)
        {
            var part = PartPath(root.Path, u.Id);
            long offset;
            if (File.Exists(part)) offset = new FileInfo(part).Length;
            else
            {
                PreparePart(root.Path, part);
                offset = 0;
            }
            return Endpoints.Json(new JsonObject { ["status"] = "resume", ["id"] = u.Id, ["offset"] = offset, ["chunkSize"] = ChunkSize });
        }

        var id = Tokens.NewId(16);
        PreparePart(root.Path, PartPath(root.Path, id));
        st.Db.AddUpload(new UploadRow(id, deviceId, rootId, dir, name, size, sha, modified, taken, RemoteDb.NowMs()));
        return Endpoints.Json(new JsonObject { ["status"] = "new", ["id"] = id, ["offset"] = 0, ["chunkSize"] = ChunkSize });
    }

    private static void PreparePart(string root, string part)
    {
        var dir = UploadDir(root);
        if (!Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            try { FileTimes.SetHidden(dir); } catch (IOException) { }
        }
        File.Create(part).Dispose();
    }

    /// <summary>自分（同じ端末）の受信を探す。</summary>
    private static (UploadRow U, string RootPath) OwnUpload(RemoteState st, Caller caller, string id)
    {
        var u = st.Db.Upload(id);
        if (u is null || u.DeviceId != (caller.DeviceId ?? 0)) throw ApiError.NotFound("受信が見つかりません。最初から送り直してください");
        return (u, BrowseApi.FindRoot(st, u.RootId).Path);
    }

    /// <summary>bytes 0-8388607/20000000 → (0, 8388607, 20000000)</summary>
    internal static (long Start, long End, long Total)? ParseContentRange(string? v)
    {
        v = v?.Trim();
        if (v is null || !v.StartsWith("bytes ", StringComparison.Ordinal)) return null;
        var parts = v[6..].Split('/');
        if (parts.Length != 2) return null;
        var se = parts[0].Split('-');
        if (se.Length != 2) return null;
        if (!long.TryParse(se[0].Trim(), out var s) || !long.TryParse(se[1].Trim(), out var e) || !long.TryParse(parts[1].Trim(), out var t)) return null;
        return s <= e && e < t ? (s, e, t) : null;
    }

    public static async Task<IResult> Chunk(RemoteState st, HttpContext ctx, string id)
    {
        var caller = Endpoints.Caller(st, ctx);
        using var busy = new BusyGuard(id);
        var (u, rootPath) = OwnUpload(st, caller, id);
        var part = PartPath(rootPath, id);
        if (!File.Exists(part)) throw ApiError.NotFound("受信途中のファイルが見つかりません。最初から送り直してください");
        var current = new FileInfo(part).Length;
        var range = ParseContentRange(ctx.Request.Headers.ContentRange.ToString()) ?? throw ApiError.BadRequest("Content-Range（bytes 開始-終わり/全体）を付けてください");
        if (range.Total != u.Size) throw ApiError.BadRequest("全体の大きさが最初に伝えたものと違います");
        if (range.Start != current) throw ApiError.Conflict("offset_mismatch", $"{current} バイト目から送ってください").With("offset", current);
        var expected = range.End - range.Start + 1;
        if (expected > MaxChunk) throw ApiError.BadRequest($"1 回に送れるのは {MaxChunk / 1024 / 1024} MiB までです");

        long written = 0;
        ApiError? failure = null;
        await using (var f = new FileStream(part, FileMode.Open, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true))
        {
            f.Seek(range.Start, SeekOrigin.Begin);
            var buf = new byte[256 * 1024];
            while (true)
            {
                // スマホの Wi-Fi が切れると、通信が閉じられないまま止まることがある。しばらく何も来なければ打ち切る
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                idle.CancelAfter(ChunkIdleTimeout);
                int n;
                try { n = await ctx.Request.Body.ReadAsync(buf, idle.Token); }
                catch (OperationCanceledException) { failure = new ApiError(400, "interrupted", "スマホから届かなくなりました"); break; }
                catch (Exception e) when (e is IOException or BadHttpRequestException) { failure = new ApiError(400, "interrupted", $"通信が途切れました: {e.Message}"); break; }
                if (n == 0) break;
                if (written + n > expected) { failure = ApiError.BadRequest("Content-Range より多く送られました"); break; }
                await f.WriteAsync(buf.AsMemory(0, n));
                written += n;
            }
            if (failure is null && written != expected) failure = new ApiError(400, "interrupted", "送られた量が Content-Range と合いません");
            await f.FlushAsync();
            if (failure is not null)
            {
                // 途中までの分を捨てて、この回の前に戻す（続きはこの位置から送り直してもらう）
                f.SetLength(range.Start);
            }
        }
        if (failure is not null) throw failure.With("offset", range.Start);
        return Endpoints.Json(new JsonObject { ["offset"] = range.Start + written });
    }

    public static async Task<IResult> Complete(RemoteState st, HttpContext ctx, string id)
    {
        var caller = Endpoints.Caller(st, ctx);
        using var busy = new BusyGuard(id);
        var (u, rootPath) = OwnUpload(st, caller, id);
        var part = PartPath(rootPath, id);
        var len = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (len != u.Size) throw ApiError.Conflict("incomplete", "まだ全部受け取っていません").With("offset", len);
        var actual = await Task.Run(() => Sha256File(part));
        if (!actual.Equals(u.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(part); } catch (IOException) { }
            st.Db.RemoveUpload(id);
            History(st, caller, u.Name, null, u.RootId, "failed", "SHA-256 が合いません");
            throw new ApiError(422, "hash_mismatch", "途中でデータが壊れました。もう一度送ってください");
        }

        var result = await Task.Run(() => Finish(st, u, rootPath, part));
        st.Db.RemoveUpload(id);
        if (result.Exists)
        {
            History(st, caller, u.Name, result.Rel, u.RootId, "exists", null);
            return Endpoints.Json(new JsonObject { ["status"] = "exists", ["name"] = result.Name, ["path"] = result.Rel });
        }
        History(st, caller, result.Name, result.Rel, u.RootId, "saved", result.TimeError);
        return Endpoints.Json(new JsonObject
        {
            ["status"] = "saved",
            ["name"] = result.Name,
            ["path"] = result.Rel,
            ["created"] = result.Created,
            ["modified"] = result.Modified,
            ["taken"] = result.Taken,
            ["createdWritten"] = FileTimes.CanWriteCreated && result.TimeError is null,
        });
    }

    private sealed record Finished(bool Exists, string Name, string Rel, long? Created = null, long? Modified = null, long? Taken = null, string? TimeError = null);

    private static Finished Finish(RemoteState st, UploadRow u, string rootPath, string part)
    {
        var destDir = RemotePaths.EnsureDir(rootPath, u.Dir);
        // 受け取っている間に、別の端末が同じものを保存したかもしれない
        if (FindSame(st.Db, u.RootId, u.Dir, destDir, u.Name, u.Size, u.Sha256, st.Options.LocalZone) is { } existing)
        {
            try { File.Delete(part); } catch (IOException) { }
            return new Finished(true, existing, RemotePaths.RelJoin(u.Dir, existing));
        }
        var dest = RemotePaths.UniquePath(destDir, u.Name);
        File.Move(part, dest);
        var name = Path.GetFileName(dest);
        var rel = RemotePaths.RelJoin(u.Dir, name);

        // 撮影日時：ファイルの中の EXIF など（いちばん確か）→ スマホが送った撮影日時 → 元の更新日時
        var fromFile = MediaInfo.ReadTaken(dest, st.Options.LocalZone);
        var taken = fromFile?.AtMs ?? u.Taken;
        var created = taken ?? u.Modified;
        string? timeError = null;
        try { FileTimes.Write(dest, created, u.Modified); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { timeError = $"日時を戻せませんでした: {e.Message}"; }

        var t = FileTimes.Read(dest);
        st.Db.PutCache(u.RootId, rel, new CacheRow(u.Size, t.Modified ?? 0, fromFile?.AtMs, fromFile?.SourceName, u.Sha256));
        return new Finished(false, name, rel, t.Created, t.Modified, taken, timeError);
    }

    public static Task<IResult> Cancel(RemoteState st, HttpContext ctx, string id)
    {
        var caller = Endpoints.Caller(st, ctx);
        using var busy = new BusyGuard(id);
        var (_, rootPath) = OwnUpload(st, caller, id);
        try { File.Delete(PartPath(rootPath, id)); } catch (IOException) { }
        st.Db.RemoveUpload(id);
        return Task.FromResult(Endpoints.Json(new JsonObject { ["ok"] = true }));
    }
}
