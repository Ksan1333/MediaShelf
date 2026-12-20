using System.Text.Json.Nodes;
using MediaShelf.Remote.Security;
using Microsoft.AspNetCore.Http;

namespace MediaShelf.Remote.Api;

/// <summary>接続の確認とペアリング（MediaRelay の api/pair.rs）。</summary>
internal static class PairApi
{
    /// <summary>鍵なしで答える。スマホが PC を見つけたとき、本当に MediaShelf かを確かめる。</summary>
    public static Task<IResult> Ping(RemoteState st, HttpContext ctx)
        => Task.FromResult(Endpoints.Json(new JsonObject
        {
            ["app"] = "MediaShelf",
            ["version"] = st.Options.Version,
            ["serverName"] = st.Settings.ServerName,
            ["paused"] = st.Paused,
            // 続きからの「どちらが新しいか」を、端末の時計のずれを直してから比べるため（設計書 4.2）
            ["now"] = Data.RemoteDb.NowMs(),
        }));

    internal static string CleanDeviceName(string name)
    {
        var s = string.Concat(name.EnumerateRunes().Where(r => !System.Text.Rune.IsControl(r)).Take(40).Select(r => r.ToString())).Trim();
        return s.Length == 0 ? "名前のない端末" : s;
    }

    /// <summary>
    /// ペアリング。家の LAN からだけ受け付ける（Tailscale のアドレスからは断る）。iPhone のブラウザーが tailscale serve の
    /// HTTPS のアドレスで開いたときは、PC の中の Tailscale から（ループバックで）届くので受け付ける。
    /// </summary>
    public static async Task<IResult> Pair(RemoteState st, HttpContext ctx)
    {
        if (st.Paused) throw ApiError.Paused();
        var ip = RemoteServer.PeerOf(st, ctx);
        if (ip is not null && PeerRules.IsTailscale(ip))
            throw new ApiError(403, "pair_lan_only", "ペアリングは家の Wi-Fi（PC と同じ LAN）でしてください。iPhone のブラウザーは、tailscale serve のアドレス（https://…ts.net）からペアリングできます");
        var req = await Req.JsonAsync(ctx);
        var check = st.Pairing.Check(Req.Str(req, "code") ?? "");
        switch (check.Kind)
        {
            case PairCheckKind.Ok:
                var token = Tokens.NewToken();
                var name = CleanDeviceName(Req.Str(req, "deviceName") ?? "");
                var id = st.Db.AddDevice(name, Tokens.Hash(token));
                ctx.Response.Headers.SetCookie = $"{RemoteState.TokenCookie}={token}; Path=/; HttpOnly; SameSite=Strict; Max-Age=157680000";
                return Endpoints.Json(new JsonObject { ["token"] = token, ["deviceId"] = id, ["deviceName"] = name, ["serverName"] = st.Settings.ServerName });
            case PairCheckKind.NoCode:
                throw new ApiError(400, "no_code", "PC の MediaShelf の設定（スマホから見る）で「端末を追加」を押して、表示された 6 桁のコードを入れてください");
            case PairCheckKind.Expired:
                throw new ApiError(400, "expired", "コードの期限が切れました。PC で「端末を追加」をもう一度押してください");
            case PairCheckKind.Wrong:
                throw new ApiError(400, "wrong_code", $"コードが違います（あと {check.Left} 回）");
            default:
                throw new ApiError(429, "locked", "間違いが多すぎたので、このコードは使えなくなりました。PC で新しいコードを出してください");
        }
    }

    /// <summary>接続を解除する：端末の登録を消し、ブラウザーの Cookie も消す。</summary>
    public static Task<IResult> Logout(RemoteState st, HttpContext ctx)
    {
        if (Endpoints.TryCaller(st, ctx) is { IsOwner: false, DeviceId: long id }) st.Db.RemoveDevice(id);
        ctx.Response.Headers.SetCookie = $"{RemoteState.TokenCookie}=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0";
        return Task.FromResult(Endpoints.Json(new JsonObject { ["ok"] = true }));
    }

    /// <summary>
    /// 自分（ペアリングした端末か、PC の持ち主か）。tailscale は PC の Tailscale の IPv4、wake は PC の LAN のアダプターの MAC アドレス。
    /// place は、この要求が家の LAN から来たか（home）、外（Tailscale）から来たか（away）。MediaShelf Go と Pocket は away のとき
    /// PC の棚を読まず、保存した作品だけを見せる（設計書 9 章）。
    /// </summary>
    public static async Task<IResult> Me(RemoteState st, HttpContext ctx)
    {
        var caller = Endpoints.Caller(st, ctx);
        var wake = new JsonArray();
        foreach (var w in st.Options.Host.WakeTargets()) wake.Add(new JsonObject { ["mac"] = w.Mac, ["wired"] = w.Wired });
        var marks = st.Options.Marks?.Invoke() ?? default;
        var off = st.Options.FeaturesOff?.Invoke() ?? [];
        return Endpoints.Json(new JsonObject
        {
            ["owner"] = caller.IsOwner,
            ["deviceName"] = caller.Name,
            ["serverName"] = st.Settings.ServerName,
            ["paused"] = st.Paused,
            ["version"] = st.Options.Version,
            ["tailscale"] = st.Options.Host.TailscaleIp(),
            ["wake"] = wake,
            ["place"] = await PlaceOfAsync(st, ctx),
            // PC のコミケモードにデータがあるか（MediaShelf Go のギャラリーに「コミケ」を出すか。2026-12-16）
            ["comike"] = !off.Contains("comike") && st.Options.Comike?.Events().Count > 0,
            // ギャラリーに「整理」を出すか（2026-12-17）
            ["desk"] = st.Options.Desk is not null,
            // 作品の★・色ラベルと、しおりを出すか（PC の設定。2026-12-19）
            ["ratings"] = marks.Ratings,
            ["bookmarks"] = marks.Bookmarks,
            // PC の設定で切ってある機能（下のメニューは場所を変えず、淡色にする。2026-12-19）
            ["off"] = new JsonArray([.. off.Select(k => JsonValue.Create(k))]),
        });
    }

    /// <summary>端末に保存した作品のうち、PC で鍵付きのコレクションに入ったもの。端末はこれを消す（2026-12-20）。</summary>
    public static async Task<IResult> CheckSaved(RemoteState st, HttpContext ctx)
    {
        Endpoints.Caller(st, ctx);
        var ids = (await Req.JsonAsync(ctx))["ids"] is JsonArray list
            ? list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var id) ? id : null).OfType<string>().Take(5_000).ToList() : [];
        var locked = ids.Count > 0 ? st.Options.LockedWorks?.Invoke(ids) ?? [] : [];
        return Endpoints.Json(new JsonObject { ["locked"] = new JsonArray([.. locked.Select(id => JsonValue.Create(id))]) });
    }

    /// <summary>
    /// 家（LAN）か外出先か（設計書 9.1）。家の LAN のアドレスから直接来たら家。Tailscale から来たら（tailscale serve を通ると
    /// PC の中からのループバックに見え、X-Forwarded-For に端末の Tailscale のアドレスが付く）、その端末への経路で決める。
    /// </summary>
    internal static async Task<string> PlaceOfAsync(RemoteState st, HttpContext ctx)
    {
        var ip = RemoteServer.PeerOf(st, ctx);
        if (ip is null) return "home";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        System.Net.IPAddress? ts = null;
        if (PeerRules.IsTailscale(ip)) ts = ip;
        else if (System.Net.IPAddress.IsLoopback(ip))
        {
            var fwd = ctx.Request.Headers["X-Forwarded-For"].ToString().Split(',')[0].Trim();
            if (System.Net.IPAddress.TryParse(fwd, out var f) && PeerRules.IsTailscale(f)) ts = f;
            else if (fwd.Length == 0 && (ctx.Request.Headers.ContainsKey("Tailscale-User-Login") || ctx.Request.Headers.ContainsKey("Tailscale-User-Name"))) return "away";
        }
        if (ts is null) return "home";
        return await st.Places.PlaceOfAsync(ts);
    }
}
