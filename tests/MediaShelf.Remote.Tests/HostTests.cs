using System.Net;

namespace MediaShelf.Remote.Tests;

/// <summary>NetworkHost（MediaRelay の net.rs・wake.rs・tailscale.rs のテストを写したもの）と、持ち主の管理 API のクライアント。</summary>
internal static class HostTests
{
    private static NetAdapter A(string name, string desc, string mac, NetAdapterKind kind, bool up, params string[] ips) =>
        new(name, desc, Convert.FromHexString(mac.Replace(":", "")), kind, up, ips.Select(IPAddress.Parse).ToList());

    [Test]
    public static void PicksTailscaleAddress()
    {
        var list = new[]
        {
            A("イーサネット", "Intel", "001122334455", NetAdapterKind.Wired, true, "192.168.1.10"),
            A("イーサネット 3", "Other", "001122334466", NetAdapterKind.Wired, true, "100.70.0.9"),
            A("Tailscale", "Tailscale Tunnel", "", NetAdapterKind.Other, true, "fd7a:115c:a1e0::1", "100.101.102.103"),
        };
        Check.Eq(NetworkHost.PickTailscale(list)?.ToString(), "100.101.102.103");
        Check.Eq(NetworkHost.PickTailscale(list[..2])?.ToString(), "100.70.0.9", "名前が違っても 100.64.0.0/10 なら使う");
        Check.Eq(NetworkHost.PickTailscale(list[..1]), null);
        Check.Eq(NetworkHost.PickTailscale([A("Tailscale", "t", "", NetAdapterKind.Other, false, "100.101.102.103")]), null, "止まっているアダプターは見ない");
    }

    [Test]
    public static void PicksWakeTargets()
    {
        var list = new[]
        {
            A("Wi-Fi", "Intel Wireless", "AABBCCDDEEFF", NetAdapterKind.Wireless, true, "192.168.1.20"),
            A("イーサネット", "Realtek", "001122334455", NetAdapterKind.Wired, true, "192.168.1.10"),
            A("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", "00155D000001", NetAdapterKind.Wired, true, "172.20.0.1"),
            A("イーサネット 2", "Realtek", "001122334477", NetAdapterKind.Wired, false, "192.168.1.11"),
            A("イーサネット 4", "Realtek", "001122334488", NetAdapterKind.Wired, true, "8.8.8.8"),
            A("Bluetooth", "Bluetooth Device (PAN)", "001122334499", NetAdapterKind.Wired, true, "192.168.44.1"),
        };
        var t = NetworkHost.PickWakeTargets(list, null);
        Check.Seq(t.Select(x => x.Mac), ["00:11:22:33:44:55", "AA:BB:CC:DD:EE:FF"], "有線を先に。仮想・止まっている・LAN の外・Bluetooth は入れない");
        Check.True(t[0].Wired);
        Check.False(t[1].Wired);
        Check.Seq(NetworkHost.LanAddresses(list).Select(ip => ip.ToString()), ["192.168.1.10", "192.168.1.20"], "LAN のアドレス（有線を先に）");
        var t2 = NetworkHost.PickWakeTargets(list, IPAddress.Parse("192.168.1.20"));
        Check.Eq(t2[0].Mac, "AA:BB:CC:DD:EE:FF", "スマホがつなぐ IP を持つものを先に");
    }

    [Test]
    public static void ReadsTailscaleCliAnswers()
    {
        Check.Eq(NetworkHost.DnsNameFromStatus("""{"BackendState":"Running","Self":{"DNSName":"pc-name.tail1234.ts.net.","TailscaleIPs":["100.101.102.103"]}}"""), "pc-name.tail1234.ts.net");
        Check.Eq(NetworkHost.DnsNameFromStatus("""{"Self":{"DNSName":""}}"""), null);
        Check.Eq(NetworkHost.DnsNameFromStatus("not json"), null);
        var serve = """{"TCP":{"443":{"HTTPS":true}},"Web":{"pc-name.tail1234.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:8766"}}}}}""";
        Check.Eq(NetworkHost.ServeUrlFor(serve, 8766), "https://pc-name.tail1234.ts.net/");
        Check.Eq(NetworkHost.ServeUrlFor(serve, 8765), null, "ほかのポートを出しているなら違う");
        var other = """{"Web":{"pc-name.tail1234.ts.net:8443":{"Handlers":{"/":{"Proxy":"http://localhost:8766/"}}}}}""";
        Check.Eq(NetworkHost.ServeUrlFor(other, 8766), "https://pc-name.tail1234.ts.net:8443/");
    }

    [Test]
    public static async Task AsksTailscaleCliOnceIn30Seconds()
    {
        var calls = 0;
        var host = new NetworkHost(() => 8766, () => [], args =>
        {
            calls++;
            return Task.FromResult<string?>(args[0] == "status"
                ? """{"Self":{"DNSName":"pc-name.tail1234.ts.net."}}"""
                : """{"Web":{"pc-name.tail1234.ts.net:443":{"Handlers":{"/":{"Proxy":"http://127.0.0.1:8766"}}}}}""");
        });
        var info = await host.TailscaleInfoAsync(false);
        Check.Eq(info, new TailscaleInfo(true, "pc-name.tail1234.ts.net", "https://pc-name.tail1234.ts.net/"));
        await host.TailscaleInfoAsync(false);
        Check.Eq(calls, 2, "2 回目は覚えた答え");
        await host.TailscaleInfoAsync(true);
        Check.Eq(calls, 4, "fresh なら聞き直す");
    }

    [Test]
    public static async Task AdminClientUsesOwnerCookieOverLoopback()
    {
        // 本物のループバック（127.0.0.1）からつなぐ（X-Test-Peer の差し替えは使わない）
        await using var env = await Env.StartAsync((_, o) => new RemoteOptions
        {
            DataDir = o.DataDir, CacheDir = o.CacheDir, OwnerKey = o.OwnerKey, Port = 0, LoopbackOnly = true, Version = o.Version,
            TailscaleStatus = o.TailscaleStatus,
        });
        using var admin = new RemoteAdminClient(env.Server.Port, Env.OwnerKey);
        var state = await admin.StateAsync();
        Check.Eq(state["version"]!.GetValue<string>(), "9.9.9-test");
        Check.False(state["shelf"]!.GetValue<bool>(), "棚を渡していない");
        var code = await admin.NewPairCodeAsync();
        Check.Eq(code["code"]!.GetValue<string>().Length, 6);
        var root = await admin.AddRootAsync(env.Root.Path, "写真", writable: true);
        var id = root["id"]!.GetValue<long>();
        var dup = await CheckAsync.Throws<RemoteAdminException>(() => admin.AddRootAsync(env.Root.Path, null, false));
        Check.Eq(dup.Code, "duplicate");
        Check.True(dup.Message.Contains("公開済み"), dup.Message);
        await admin.UpdateRootAsync(id, "写真2", null);
        await admin.SettingsAsync(new System.Text.Json.Nodes.JsonObject { ["shelfHideR18"] = true });
        state = await admin.StateAsync();
        Check.True(state["shelfHideR18"]!.GetValue<bool>());
        Check.Eq(state["roots"]![0]!["name"]!.GetValue<string>(), "写真2");
        await admin.RemoveRootAsync(id);

        using var stranger = new RemoteAdminClient(env.Server.Port, "wrong-key");
        var denied = await CheckAsync.Throws<RemoteAdminException>(() => stranger.StateAsync());
        Check.Eq(denied.Status, 403);
    }
}

/// <summary>mDNS の応答器（問い合わせを読む・答えを作る）。</summary>
internal static class MdnsTests
{
    private static byte[] Query(params (string Name, int Type)[] qs)
    {
        var p = new List<byte> { 0, 0, 0, 0, 0, (byte)qs.Length, 0, 0, 0, 0, 0, 0 };
        foreach (var (name, type) in qs)
        {
            p.AddRange(MdnsRecords.Name(name));
            p.AddRange(new byte[] { (byte)(type >> 8), (byte)type, 0, 1 });
        }
        return [.. p];
    }

    [Test]
    public static void AnswersServiceQueries()
    {
        var r = MdnsRecords.Create("[端末名]-PC", 8766, [IPAddress.Parse("192.168.1.10")]);
        Check.Eq(r.Host, "mediashelf-pc.local", "英数字以外はハイフン。前後のハイフンは外す");
        Check.Eq(r.Instance, "[端末名]-PC._mediashelf._tcp.local");
        var q = MdnsRecords.ParseQuestions(Query(("_mediashelf._tcp.local", 12)))!;
        Check.Eq(r.Matching(q), MdnsRecords.AllTypes);
        Check.Eq(r.Matching(MdnsRecords.ParseQuestions(Query(("_mediarelay._tcp.local", 12)))!), 0, "ほかのサービスには答えない");
        Check.Eq(r.Matching(MdnsRecords.ParseQuestions(Query(("mediashelf-pc.local", 1)))!), MdnsRecords.A);
        Check.Eq(r.Matching(MdnsRecords.ParseQuestions(Query((r.Instance, 33)))!), MdnsRecords.Srv | MdnsRecords.A);
        Check.Eq(MdnsRecords.ParseQuestions(r.Response(MdnsRecords.AllTypes, 120)), null, "答えのパケットには答えない");
    }

    [Test]
    public static void BuildsReadableResponse()
    {
        var r = MdnsRecords.Create("PC", 8766, [IPAddress.Parse("192.168.1.10")]);
        var p = r.Response(MdnsRecords.AllTypes, 120);
        Check.Eq(p[2], (byte)0x84);
        Check.Eq((p[6] << 8) | p[7], 4, "PTR・SRV・TXT・A");
        var pos = 12;
        Check.Eq(MdnsRecords.ReadName(p, ref pos), "_mediashelf._tcp.local");
        pos += 8; // 種類・クラス・TTL
        var len = (p[pos] << 8) | p[pos + 1];
        pos += 2;
        var at = pos;
        Check.Eq(MdnsRecords.ReadName(p, ref at), "PC._mediashelf._tcp.local", "PTR の指す先");
        Check.Eq(pos + len, at);
    }

    [Test]
    public static void ReadsCompressedNames()
    {
        // 12 番目から「_mediashelf._tcp.local」、そのあとに縮めた名前（「x」＋ 12 番目を指す）
        var head = new byte[12];
        byte[] full = [.. head, .. MdnsRecords.Name("_mediashelf._tcp.local"), 1, (byte)'x', 0xC0, 12];
        var pos = 12;
        Check.Eq(MdnsRecords.ReadName(full, ref pos), "_mediashelf._tcp.local");
        Check.Eq(MdnsRecords.ReadName(full, ref pos), "x._mediashelf._tcp.local");
        Check.Eq(pos, full.Length);
        byte[] loop = [.. head, 0xC0, 12];
        pos = 12;
        Check.Eq(MdnsRecords.ReadName(loop, ref pos), null, "輪になった指し先は読まない");
    }
}
