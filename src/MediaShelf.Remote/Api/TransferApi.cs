using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using MediaShelf.Remote.Media;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// PC → スマホ・ブラウザー：サムネイル・表示用の画像・ファイル・ZIP・動画の低画質版（MediaRelay の api/transfer.rs）。
/// ファイルは中身を変えずにそのまま送る（Range に対応。途中から続けられる）。
/// 日時は見出し X-MediaRelay-Modified・X-MediaRelay-Created・X-MediaRelay-Taken（エポックミリ秒）でも返す
/// （名前は MediaRelay のまま。Android のアプリがこの名前で読む）。保存（dl=1）と ZIP は、日時と中身を守るため元のまま。
/// </summary>
internal static class TransferApi
{
    /// <summary>縮めた画像を、元の画像の代わりに返さない（そのまま送る）大きさ。</summary>
    private const long SmallEnoughBytes = 400 * 1024;
    /// <summary>動く GIF は縮めると止まるので、この大きさまではそのまま送る。</summary>
    private const long GifAsIsBytes = 2 * 1024 * 1024;
    /// <summary>ZIP に入れられる数の上限（間違えて大きなフォルダーを選んだときに止める）。</summary>
    private const int ZipMaxFiles = 20_000;

    private static int Quality(HttpContext ctx)
        => int.TryParse(ctx.Request.Query["q"], out var q) ? Math.Clamp(q, 30, 95) : Thumbs.DefaultQuality;

    /// <summary>縮めた画像の Cache-Control。版（v）が付いていれば 1 年（URL が変わるまで同じ中身）。</summary>
    private static string ImageCache(HttpContext ctx, int shortSecs)
        => string.IsNullOrEmpty(ctx.Request.Query["v"]) ? $"private, max-age={shortSecs}" : "private, max-age=31536000, immutable";

    /// <summary>公開フォルダーの中の、実在するファイル。</summary>
    public static (string Path, string Name) ExistingFile(RemoteState st, HttpContext ctx)
    {
        st.Dates.GiveWay();
        var root = BrowseApi.FindRoot(st, Req.QueryLong(ctx, "root"));
        var p = root.Resolve(Req.QueryStr(ctx, "path"));
        if (!System.IO.File.Exists(p)) throw ApiError.BadRequest("ファイルではありません");
        return (p, System.IO.Path.GetFileName(p));
    }

    /// <summary>If-None-Match に etag があるか（W/ の弱い印は見ない。* は何にでも合う）。</summary>
    public static bool EtagMatches(HttpContext ctx, string etag)
    {
        var want = etag.StartsWith("W/", StringComparison.Ordinal) ? etag[2..] : etag;
        foreach (var v in ctx.Request.Headers.IfNoneMatch)
        {
            foreach (var t in (v ?? "").Split(','))
            {
                var x = t.Trim();
                if (x == "*" || (x.StartsWith("W/", StringComparison.Ordinal) ? x[2..] : x) == want) return true;
            }
        }
        return false;
    }

    /// <summary>中身を送らずに「変わっていない」（304）と返す。</summary>
    public static IResult NotModified(HttpContext ctx, string etag, string cache)
    {
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = cache;
        return Results.StatusCode(304);
    }

    /// <summary>作った JPEG を返す。ETag はファイル名（元の場所・サイズ・更新日時・大きさ・品質から決まる）。</summary>
    public static async Task<IResult> JpegReply(HttpContext ctx, string outPath, string cache)
    {
        var etag = $"\"{System.IO.Path.GetFileNameWithoutExtension(outPath)}\"";
        if (EtagMatches(ctx, etag)) return NotModified(ctx, etag, cache);
        ctx.Response.Headers.ETag = etag;
        ctx.Response.Headers.CacheControl = cache;
        return Results.Bytes(await System.IO.File.ReadAllBytesAsync(outPath, ctx.RequestAborted), "image/jpeg");
    }

    public static async Task<IResult> Thumb(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var (p, _) = ExistingFile(st, ctx);
        var size = int.TryParse(ctx.Request.Query["size"], out var s) ? Math.Clamp(s, 64, 1024) : 320;
        string outPath;
        try { outPath = await st.Thumbs.GetAsync(p, size, Quality(ctx), st.Ffmpeg(), ctx.RequestAborted); }
        catch (ThumbnailException e) { throw new ApiError(422, "no_thumbnail", e.Message); }
        return await JpegReply(ctx, outPath, ImageCache(ctx, 86_400));
    }

    /// <summary>
    /// 画面に出すための画像・動画。HEIC など、ブラウザーがそのまま出せない画像は JPEG にして返す（元のファイルは変えない）。
    /// size が付いていれば（外出先）、画像は長い辺を size px までに縮めた JPEG にする（小さいファイルと動く GIF はそのまま）。
    /// </summary>
    public static async Task<IResult> Preview(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var (p, name) = ExistingFile(st, ctx);
        async Task<IResult> Make(int px, int q, string cache)
        {
            try { return await JpegReply(ctx, await st.Thumbs.GetAsync(p, px, q, st.Ffmpeg(), ctx.RequestAborted), cache); }
            catch (ThumbnailException e) { throw new ApiError(422, "no_preview", $"この画像は表示できません: {e.Message}"); }
        }
        if (int.TryParse(ctx.Request.Query["size"], out var size) && MediaInfo.KindOf(name) == MediaKind.Image)
        {
            var len = new FileInfo(p).Length;
            var gif = name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);
            var asIs = !MediaInfo.NeedsConversion(name) && (len <= SmallEnoughBytes || (gif && len <= GifAsIsBytes));
            if (!asIs) return await Make(Math.Clamp(size, 256, 4096), Quality(ctx), ImageCache(ctx, 86_400));
            return Serve(ctx, p, name, download: false);
        }
        if (MediaInfo.NeedsConversion(name)) return await Make(2048, Thumbs.DefaultQuality, ImageCache(ctx, 3600));
        _ = caller;
        return Serve(ctx, p, name, download: false);
    }

    private static JsonObject LiteJson(LiteStatus s) => s switch
    {
        LiteStatus.Ready r => new JsonObject { ["status"] = "ready", ["progress"] = 1.0, ["size"] = r.Size },
        LiteStatus.Working w => new JsonObject { ["status"] = "working", ["progress"] = w.Progress },
        LiteStatus.Failed f => new JsonObject { ["status"] = "failed", ["message"] = f.Message },
        _ => new JsonObject { ["status"] = "failed", ["message"] = "?" },
    };

    /// <summary>動画の低画質版か、wav・flac の曲の軽い版を作り始める（できていれば ready）。画面は 1〜2 秒ごとに呼んで、進み具合（0〜1）を見る。</summary>
    public static async Task<IResult> LiteStart(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var req = await Req.JsonAsync(ctx);
        var root = BrowseApi.FindRoot(st, Req.Long(req, "root") ?? throw ApiError.BadRequest("root を付けてください"));
        var p = root.Resolve(Req.Str(req, "path") ?? "");
        if (!System.IO.File.Exists(p)) throw ApiError.BadRequest("ファイルではありません");
        if (LiteSounds.IsFor(p)) return Endpoints.Json(LiteJson(st.LiteSounds.StartOrStatus(p, st.Ffmpeg())));
        if (MediaInfo.KindOf(p) != MediaKind.Video) throw ApiError.BadRequest("動画か、wav・flac の曲ではありません");
        return Endpoints.Json(LiteJson(st.Lite.StartOrStatus(p, st.Ffmpeg())));
    }

    /// <summary>
    /// PC で文字に起こした文を WebVTT で返す（動画の字幕。2026-12-21）。ファイルを見られる人だけ（/api/file と同じ確かめ方）。
    /// 起こしていなければ 404。起こし直すと変わるので、長くは覚えさせない。
    /// </summary>
    public static Task<IResult> Subtitles(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var (p, _) = ExistingFile(st, ctx);
        var lines = st.ShelfService?.Shelf.Transcript(p) ?? [];
        if (lines.Count == 0)
            throw new ApiError(404, "no_subtitles", "文字に起こしていません");
        ctx.Response.Headers.CacheControl = "private, max-age=60";
        return Task.FromResult(Results.Text(WebVtt(lines), "text/vtt; charset=utf-8"));
    }

    /// <summary>
    /// WebVTT にする（区切りの行「-->」は文に入れない。長さ 0 の行は 1 秒見せる）。
    /// 「&lt;」「&amp;」は印と読まれて、その後ろの文が消えるので、決まりの書き方に替える。
    /// </summary>
    public static string WebVtt(IReadOnlyList<Shelf.ShelfSpokenLine> lines)
    {
        var text = new System.Text.StringBuilder("WEBVTT\n\n");
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            // 短すぎる文は 1 秒は出す。ただし伸ばすのは次の文が始まるまで（2 行が重なって出ないように）
            var end = Math.Max(line.EndMs, line.StartMs + 1000);
            if (i + 1 < lines.Count && lines[i + 1].StartMs > line.StartMs)
                end = Math.Min(end, Math.Max(line.EndMs, lines[i + 1].StartMs));
            text.Append(Time(line.StartMs)).Append(" --> ").Append(Time(end)).Append('\n')
                .Append(line.Text.Replace("-->", "→", StringComparison.Ordinal).Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
                    .ReplaceLineEndings(" ").Trim()).Append("\n\n");
        }
        return text.ToString();

        static string Time(int ms) => TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss\.fff", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>できた低画質版の MP4 か、曲の軽い版の M4A（Range に対応）。まだなければ 404（not_ready）。</summary>
    public static Task<IResult> LiteFile(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var (p, name) = ExistingFile(st, ctx);
        var sound = LiteSounds.IsFor(p);
        var outPath = (sound ? st.LiteSounds.ReadyPath(p) : st.Lite.ReadyPath(p)) ?? throw new ApiError(404, "not_ready", "低画質版はまだできていません");
        ctx.Response.Headers.CacheControl = ImageCache(ctx, 86_400);
        ctx.Response.Headers.ContentDisposition = ContentDisposition("inline", System.IO.Path.GetFileNameWithoutExtension(name) + (sound ? ".m4a" : "（低画質）.mp4"));
        TellSent(st, ctx, p);
        return Task.FromResult(Results.File(outPath, sound ? "audio/mp4" : "video/mp4", enableRangeProcessing: true));
    }

    /// <summary>再生の部品は範囲を付けて少しずつ取りに来る。端末への保存（X-MediaShelf-Save）は、見たことにしない。</summary>
    private static void TellSent(RemoteState st, HttpContext ctx, string path)
    {
        if (st.Options.MediaSent is not { } sent || ctx.Request.Headers.Range.Count == 0 || ctx.Request.Headers.ContainsKey("X-MediaShelf-Save"))
            return;
        sent(path);
        ctx.Response.OnCompleted(() =>
        {
            sent(path);
            return Task.CompletedTask;
        });
    }

    public static Task<IResult> File(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var (p, name) = ExistingFile(st, ctx);
        var download = ctx.Request.Query["dl"] == "1";
        // 保存（ダウンロード）の始まりだけを履歴に残す（続きの Range では残さない）
        var range = ctx.Request.Headers.Range.ToString().Trim();
        var first = range.Length == 0 || range.StartsWith("bytes=0-", StringComparison.Ordinal);
        if (download && first && !caller.IsOwner)
            st.Db.AddHistory(new NewHistory(caller.DeviceId, caller.Name, "down", name, Req.QueryStr(ctx, "path"), Req.QueryLong(ctx, "root"), "sent", null));
        if (!download && !caller.IsOwner && MediaInfo.KindOf(name) != MediaKind.Image)
            TellSent(st, ctx, p);
        return Task.FromResult(Serve(ctx, p, name, download));
    }

    /// <summary>RFC 6266 / 5987：日本語のファイル名も崩れないように filename* を付ける。</summary>
    public static string ContentDisposition(string kind, string name)
    {
        var ascii = new string(name.Select(c => c < 0x80 && !char.IsControl(c) && c != '"' && c != '\\' ? c : '_').ToArray());
        var enc = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(name))
        {
            if (char.IsAsciiLetterOrDigit((char)b) || "!#$&+-.^_`|~".Contains((char)b)) enc.Append((char)b);
            else enc.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return $"{kind}; filename=\"{ascii}\"; filename*=UTF-8''{enc}";
    }

    private static IResult Serve(HttpContext ctx, string path, string name, bool download)
    {
        var h = ctx.Response.Headers;
        h.CacheControl = "private, no-cache";
        h.ContentDisposition = ContentDisposition(download ? "attachment" : "inline", name);
        try
        {
            var t = FileTimes.Read(path);
            if (t.Modified is long m) h["X-MediaRelay-Modified"] = m.ToString(CultureInfo.InvariantCulture);
            if (t.Created is long c) h["X-MediaRelay-Created"] = c.ToString(CultureInfo.InvariantCulture);
            // 再生の部品は範囲を変えて何度も取りに来るので、撮影日時を読むのは頭からのときだけ
            var range = ctx.Request.Headers.Range.ToString();
            if ((range.Length == 0 || range.StartsWith("bytes=0-", StringComparison.Ordinal)) && MediaInfo.ReadTaken(path, TimeZoneInfo.Local) is { } taken) h["X-MediaRelay-Taken"] = taken.AtMs.ToString(CultureInfo.InvariantCulture);
        }
        catch (IOException) { }
        return Results.File(path, MediaInfo.MimeOf(name), enableRangeProcessing: true);
    }

    private static void Collect(string dir, string prefix, List<ZipItem> items, Func<string, bool> hidden)
    {
        foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos().OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            var name = info.Name;
            if (!BrowseApi.IsShown(info) || hidden(info.FullName)) continue;
            var zname = prefix + name;
            if (info is DirectoryInfo) Collect(info.FullName, zname + "/", items, hidden);
            else if (info is FileInfo)
            {
                if (items.Count >= ZipMaxFiles) throw ApiError.BadRequest($"ファイルが多すぎます（{ZipMaxFiles} 個まで）。フォルダーを分けてください");
                var t = FileTimes.Of(info);
                items.Add(new ZipItem(info.FullName, zname, t.Modified, t.Created));
            }
        }
    }

    /// <summary>
    /// 選んだファイル・フォルダーを 1 つの ZIP にして返す（ブラウザー用。日時は ZIP の中に入れる）。
    /// フォームの送信（POST）で受けるので、ブラウザーがそのままダウンロードとして扱う。
    /// </summary>
    public static async Task<IResult> Zip(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        if (!long.TryParse(form["root"], out var rootId)) throw ApiError.BadRequest("root を数で付けてください");
        var root = BrowseApi.FindRoot(st, rootId);
        List<string>? rels;
        try { rels = JsonSerializer.Deserialize<List<string>>(form["paths"].ToString()); }
        catch (JsonException) { rels = null; }
        if (rels is null) throw ApiError.BadRequest("paths は文字列の配列にしてください");
        if (rels.Count == 0) throw ApiError.BadRequest("ファイルを選んでください");
        var items = await Task.Run(() =>
        {
            var list = new List<ZipItem>();
            var hidden = st.Hidden();
            foreach (var rel in rels)
            {
                var p = root.Resolve(rel);
                var name = System.IO.Path.GetFileName(p);
                if (Directory.Exists(p)) Collect(p, name + "/", list, hidden);
                else
                {
                    var t = FileTimes.Read(p);
                    list.Add(new ZipItem(p, name, t.Modified, t.Created));
                }
                if (list.Count > ZipMaxFiles) throw ApiError.BadRequest($"ファイルが多すぎます（{ZipMaxFiles} 個まで）");
            }
            return list;
        });
        if (items.Count == 0) throw ApiError.BadRequest("ZIP に入れるファイルがありません");

        var zipName = $"MediaShelf-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
        ctx.Response.ContentType = "application/zip";
        ctx.Response.Headers.ContentDisposition = ContentDisposition("attachment", zipName);
        ctx.Response.Headers.CacheControl = "no-store";
        string status;
        try
        {
            await ZipStreamWriter.WriteAsync(items, ctx.Response.Body, ctx.RequestAborted);
            status = "sent";
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            status = "failed";
            ctx.Abort(); // 途中までの ZIP を、端末に「できあがり」と思わせない
        }
        if (!caller.IsOwner)
            st.Db.AddHistory(new NewHistory(caller.DeviceId, caller.Name, "down", "ZIP", null, root.Id, status, $"{items.Count} 個"));
        return Results.Empty;
    }
}
