using System.Text.Json.Nodes;
using MediaShelf.Remote.Data;
using MediaShelf.Remote.Files;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>
/// PC の持ち主だけの操作：公開フォルダー・端末・ペアリング・転送履歴・設定（MediaRelay の api/admin.rs）。
/// MediaShelf 本体の設定の「スマホから見る」が、ループバックと起動ごとの鍵で呼ぶ。
/// 更新の確認・入れ直し（MediaRelay の update/*）は、MediaShelf では KsanHub と Velopack が受け持つので持たない。
/// </summary>
internal static class AdminApi
{
    public static void Map(WebApplication app, RemoteState st)
    {
        void Route(string method, string path, Func<HttpContext, Task<IResult>> h)
            => app.MapMethods(path, [method], async (HttpContext ctx) => { Endpoints.Owner(st, ctx); return await h(ctx); });

        Route("GET", "/api/admin/state", ctx => State(st));
        Route("GET", "/api/admin/tailscale", ctx => Tailscale(st, ctx));
        Route("POST", "/api/admin/roots", ctx => AddRoot(st, ctx));
        Route("PATCH", "/api/admin/roots/{id:long}", ctx => UpdateRoot(st, ctx, Id(ctx)));
        Route("DELETE", "/api/admin/roots/{id:long}", ctx => RemoveRoot(st, Id(ctx)));
        Route("POST", "/api/admin/pick-folder", ctx => PickFolder(st));
        Route("POST", "/api/admin/pair-code", ctx => NewPairCode(st));
        Route("DELETE", "/api/admin/pair-code", ctx => { st.Pairing.Cancel(); return Ok(); });
        Route("PATCH", "/api/admin/devices/{id:long}", ctx => UpdateDevice(st, ctx, Id(ctx)));
        Route("DELETE", "/api/admin/devices/{id:long}", ctx => RemoveDevice(st, Id(ctx)));
        Route("GET", "/api/admin/history", ctx => History(st, ctx));
        Route("POST", "/api/admin/pause", ctx => Pause(st, ctx));
        Route("POST", "/api/admin/settings", ctx => Settings(st, ctx));
        Route("POST", "/api/admin/autostart", ctx => Autostart(st, ctx));
        Route("POST", "/api/admin/open", ctx => OpenOrReveal(st, ctx, reveal: false));
        Route("POST", "/api/admin/reveal", ctx => OpenOrReveal(st, ctx, reveal: true));
    }

    private static long Id(HttpContext ctx) => long.Parse((string)ctx.Request.RouteValues["id"]!, System.Globalization.CultureInfo.InvariantCulture);

    private static Task<IResult> Ok() => Task.FromResult(Endpoints.Json(new JsonObject { ["ok"] = true }));

    private static async Task<IResult> State(RemoteState st)
    {
        var s = st.Settings;
        var (ffPath, ffVersion) = await st.FfmpegInfoAsync();
        var roots = new JsonArray();
        foreach (var r in st.Db.Roots()) roots.Add(BrowseApi.RootJson(r, owner: true));
        var devices = new JsonArray();
        foreach (var d in st.Db.Devices())
            devices.Add(new JsonObject { ["id"] = d.Id, ["name"] = d.Name, ["createdAt"] = d.CreatedAt, ["lastSeen"] = d.LastSeen, ["revoked"] = d.Revoked });
        var ts = st.Options.Host.TailscaleIp();
        var pair = st.Pairing.Current() is { } p ? new JsonObject { ["code"] = p.Code, ["expiresAt"] = p.ExpiresAtMs } : null;
        return Endpoints.Json(new JsonObject
        {
            ["serverName"] = s.ServerName,
            ["port"] = s.Port,
            ["settingsPort"] = s.Port,
            ["tailscale"] = ts is null ? null : new JsonObject { ["ip"] = ts, ["address"] = $"http://{ts}:{s.Port}/" },
            ["paused"] = st.Paused,
            ["shelfHideR18"] = s.ShelfHideR18,
            ["shelf"] = st.ShelfService is not null,
            ["version"] = st.Options.Version,
            ["dataDir"] = st.Options.DataDir,
            ["ffmpeg"] = new JsonObject { ["found"] = ffPath is not null, ["path"] = ffPath, ["configured"] = s.FfmpegPath, ["version"] = ffVersion },
            ["autostart"] = st.Options.Host.Autostart(),
            ["canWriteCreated"] = FileTimes.CanWriteCreated,
            ["canPickFolder"] = st.Options.Host.CanPickFolder,
            ["devices"] = devices,
            ["roots"] = roots,
            ["pair"] = pair,
        });
    }

    /// <summary>外からつなぐときのアドレス（Tailscale の CLI に、MagicDNS の名前と tailscale serve の設定を聞く）。</summary>
    private static async Task<IResult> Tailscale(RemoteState st, HttpContext ctx)
    {
        var ip = st.Options.Host.TailscaleIp();
        var port = st.Settings.Port;
        var info = ip is null ? null : await st.Options.Host.TailscaleInfoAsync(ctx.Request.Query["fresh"] == "1");
        return Endpoints.Json(new JsonObject
        {
            ["running"] = ip is not null,
            ["ip"] = ip,
            ["address"] = ip is null ? null : $"http://{ip}:{port}/",
            ["cli"] = info?.Cli ?? false,
            ["dnsName"] = info?.DnsName,
            ["serveUrl"] = info?.ServeUrl,
            ["serveCommand"] = $"tailscale serve --bg {port}",
        });
    }

    /// <summary>C:\… の C などのドライブの文字（大文字）。ドライブの文字がない場所は null。</summary>
    internal static char? DriveLetter(string path)
    {
        var p = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
        return p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]) ? char.ToUpperInvariant(p[0]) : null;
    }

    /// <summary>ドライブ全体を公開してよいか。C ドライブと、Windows の入ったドライブ（SystemDrive）は断る。</summary>
    internal static bool DriveRootAllowed(char letter, string? systemDrive)
    {
        letter = char.ToUpperInvariant(letter);
        if (letter == 'C') return false;
        var sys = systemDrive?.Trim();
        return string.IsNullOrEmpty(sys) || char.ToUpperInvariant(sys[0]) != letter;
    }

    private static string CleanLabel(string s, int max)
        => string.Concat(s.EnumerateRunes().Where(r => !System.Text.Rune.IsControl(r)).Take(max).Select(r => r.ToString())).Trim();

    /// <summary>公開フォルダーにしてよいか確かめ、実体の場所を返す。</summary>
    private static string CheckNewRoot(RemoteState st, string input)
    {
        var raw = input.Trim();
        if (!Path.IsPathFullyQualified(raw)) throw ApiError.BadRequest("フォルダーの場所を「D:\\…」の形で入れてください");
        if (!Directory.Exists(raw)) throw ApiError.BadRequest("そのフォルダーが見つかりません");
        string canon;
        try { canon = RemotePaths.Canonical(raw).TrimEnd(Path.DirectorySeparatorChar); }
        catch (RemotePathException) { throw ApiError.BadRequest("フォルダーを開けません"); }
        if (canon.Length == 0) canon = Path.DirectorySeparatorChar.ToString();
        var isDriveRoot = Path.GetPathRoot(canon + Path.DirectorySeparatorChar)?.TrimEnd(Path.DirectorySeparatorChar) == canon || canon == "/";
        if (isDriveRoot)
        {
            // ドライブの直下（E:\ など）は公開できる。C ドライブと Windows の入ったドライブだけは断る
            if (DriveLetter(canon) is char d)
            {
                if (!DriveRootAllowed(d, Environment.GetEnvironmentVariable("SystemDrive")))
                    throw ApiError.BadRequest($"{d} ドライブ（Windows の入ったドライブ）全体は公開できません。「ピクチャ」など中のフォルダーを選んでください");
                canon += Path.DirectorySeparatorChar;
            }
            else throw ApiError.BadRequest("ドライブ全体は公開できません。中のフォルダーを選んでください");
        }
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (home.Length > 0 && string.Equals(canon.TrimEnd(Path.DirectorySeparatorChar), home.TrimEnd(Path.DirectorySeparatorChar), cmp))
            throw ApiError.BadRequest("ユーザーのフォルダー全体は公開できません。「ピクチャ」など中のフォルダーを選んでください");
        static bool Under(string a, string b, StringComparison c) => string.Equals(a, b, c) || a.StartsWith(b.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, c);
        var data = Path.GetFullPath(st.Options.DataDir).TrimEnd(Path.DirectorySeparatorChar);
        var c0 = canon.TrimEnd(Path.DirectorySeparatorChar);
        if (Under(c0, data, cmp) || Under(data, c0, cmp) || (c0.Length == 0 && data.StartsWith(Path.DirectorySeparatorChar)))
            throw ApiError.BadRequest("MediaShelf のスマホ用のデータの場所を含むフォルダーは公開できません（端末の鍵が入っています）");
        foreach (var r in st.Db.Roots())
        {
            if (string.Equals(r.Path.TrimEnd(Path.DirectorySeparatorChar), c0, cmp))
                throw ApiError.Conflict("duplicate", $"「{r.Name}」として公開済みです");
        }
        return canon;
    }

    private static async Task<IResult> AddRoot(RemoteState st, HttpContext ctx)
    {
        var req = await Req.JsonAsync(ctx);
        var path = CheckNewRoot(st, Req.Str(req, "path") ?? "");
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar);
        var defaultName = Path.GetFileName(trimmed) is { Length: > 0 } n ? n : DriveLetter(path) is char d ? $"{d} ドライブ" : "フォルダー";
        var name = Req.Str(req, "name") is { } given && CleanLabel(given, 40) is { Length: > 0 } g ? g : defaultName;
        var id = st.Db.AddRoot(name, path, Req.Bool(req, "writable") ?? false);
        return Endpoints.Json(BrowseApi.RootJson(BrowseApi.FindRoot(st, id), owner: true));
    }

    private static async Task<IResult> UpdateRoot(RemoteState st, HttpContext ctx, long id)
    {
        BrowseApi.FindRoot(st, id);
        var req = await Req.JsonAsync(ctx);
        var name = Req.Str(req, "name") is { } n ? CleanLabel(n, 40) : null;
        if (name == "") throw ApiError.BadRequest("名前を入れてください");
        st.Db.UpdateRoot(id, name, Req.Bool(req, "writable"));
        return Endpoints.Json(BrowseApi.RootJson(BrowseApi.FindRoot(st, id), owner: true));
    }

    private static Task<IResult> RemoveRoot(RemoteState st, long id)
    {
        // 受け取りかけのファイルを、フォルダーに残さない
        if (st.Db.Root(id) is { } root)
            UploadApi.DeleteParts(root.Path, st.Db.UploadsOf(id));
        if (!st.Db.RemoveRoot(id)) throw ApiError.NotFound("公開フォルダーが見つかりません");
        return Ok();
    }

    private static async Task<IResult> PickFolder(RemoteState st)
    {
        if (!st.Options.Host.CanPickFolder) throw ApiError.NotSupported();
        var p = await st.Options.Host.PickFolderAsync();
        return Endpoints.Json(new JsonObject { ["path"] = p });
    }

    private static Task<IResult> NewPairCode(RemoteState st)
    {
        var (code, expires) = st.Pairing.NewCode();
        return Task.FromResult(Endpoints.Json(new JsonObject { ["code"] = code, ["expiresAt"] = expires }));
    }

    private static async Task<IResult> UpdateDevice(RemoteState st, HttpContext ctx, long id)
    {
        var req = await Req.JsonAsync(ctx);
        if (Req.Bool(req, "revoked") is bool r && !st.Db.SetDeviceRevoked(id, r)) throw ApiError.NotFound("端末が見つかりません");
        return await Ok();
    }

    private static Task<IResult> RemoveDevice(RemoteState st, long id)
    {
        if (!st.Db.RemoveDevice(id)) throw ApiError.NotFound("端末が見つかりません");
        return Ok();
    }

    private static Task<IResult> History(RemoteState st, HttpContext ctx)
    {
        var limit = long.TryParse(ctx.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 5000) : 200;
        var items = new JsonArray();
        foreach (var h in st.Db.History(limit))
        {
            items.Add(new JsonObject
            {
                ["id"] = h.Id, ["at"] = h.At, ["deviceName"] = h.DeviceName, ["direction"] = h.Direction, ["name"] = h.Name,
                ["rel"] = h.Rel, ["rootId"] = h.RootId, ["status"] = h.Status, ["detail"] = h.Detail,
            });
        }
        return Task.FromResult(Endpoints.Json(new JsonObject { ["items"] = items }));
    }

    private static async Task<IResult> Pause(RemoteState st, HttpContext ctx)
    {
        var req = await Req.JsonAsync(ctx);
        var paused = Req.Bool(req, "paused") ?? throw ApiError.BadRequest("paused を付けてください");
        st.UpdateSettings(s => s with { Paused = paused });
        return Endpoints.Json(new JsonObject { ["paused"] = paused });
    }

    private static async Task<IResult> Settings(RemoteState st, HttpContext ctx)
    {
        var req = await Req.JsonAsync(ctx);
        var before = st.Settings.Port;
        var s = st.UpdateSettings(s =>
        {
            if (req.ContainsKey("serverName"))
            {
                var n = CleanLabel(Req.Str(req, "serverName") ?? "", 40);
                s = s with { ServerName = n.Length == 0 ? RemoteSettings.DefaultServerName() : n };
            }
            if (req.ContainsKey("ffmpegPath"))
            {
                var f = Req.Str(req, "ffmpegPath")?.Trim();
                s = s with { FfmpegPath = string.IsNullOrEmpty(f) ? null : f };
            }
            if (Req.Bool(req, "shelfHideR18") is bool hide)
                s = s with { ShelfHideR18 = hide };
            if (Req.Long(req, "port") is long port)
            {
                if (port is < 1024 or > 65535) throw ApiError.BadRequest("ポートは 1024〜65535 にしてください");
                s = s with { Port = (int)port };
            }
            return s;
        });
        return Endpoints.Json(new JsonObject { ["serverName"] = s.ServerName, ["ffmpegPath"] = s.FfmpegPath, ["port"] = s.Port, ["shelfHideR18"] = s.ShelfHideR18, ["restartNeeded"] = s.Port != before });
    }

    private static async Task<IResult> Autostart(RemoteState st, HttpContext ctx)
    {
        var req = await Req.JsonAsync(ctx);
        var on = Req.Bool(req, "enabled") ?? throw ApiError.BadRequest("enabled を付けてください");
        if (st.Options.Host.Autostart() is null) throw ApiError.NotSupported();
        if (!st.Options.Host.SetAutostart(on)) throw new ApiError(500, "internal", "Windows の起動時の起動を切り替えられませんでした");
        return Endpoints.Json(new JsonObject { ["enabled"] = on });
    }

    private static async Task<IResult> OpenOrReveal(RemoteState st, HttpContext ctx, bool reveal)
    {
        var req = await Req.JsonAsync(ctx);
        var root = BrowseApi.FindRoot(st, Req.Long(req, "root") ?? throw ApiError.BadRequest("root を付けてください"));
        var p = RemotePaths.ResolveExisting(root.Path, Req.Str(req, "path") ?? "");
        var ok = reveal ? st.Options.Host.Reveal(p) : st.Options.Host.Open(p);
        if (!ok) throw ApiError.NotSupported();
        return await Ok();
    }
}
