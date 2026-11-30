using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using MediaShelf.Remote.Security;

namespace MediaShelf.Remote;

/// <summary>OS から読んだネットワークのアダプター（選ぶ前）。</summary>
public sealed record NetAdapter(string Name, string Description, byte[] Mac, NetAdapterKind Kind, bool Up, IReadOnlyList<IPAddress> Addresses);

public enum NetAdapterKind { Wired, Wireless, Other }

/// <summary>
/// どの OS でも動く部分の IRemoteHost（MediaRelay の net.rs・wake.rs・tailscale.rs）。Tailscale のアドレス、Wake-on-LAN の MAC アドレス、
/// Tailscale の CLI に聞く名前（MagicDNS）と tailscale serve のアドレス。Windows だけの操作（起動時の起動・フォルダーを選ぶ窓・エクスプローラー）は
/// MediaShelf 本体の WindowsRemoteHost が足す。
/// </summary>
public class NetworkHost : IRemoteHost
{
    private readonly Func<int> _port;
    private readonly Func<IReadOnlyList<NetAdapter>> _adapters;
    private readonly Func<string[], Task<string?>> _cli;
    private readonly bool _realCli;
    private readonly Lock _lock = new();
    private (DateTime At, TailscaleInfo Info)? _info;

    /// <param name="port">いま待ち受けているポート（tailscale serve がこのポートを出しているかを見る）。</param>
    public NetworkHost(Func<int> port, Func<IReadOnlyList<NetAdapter>>? adapters = null, Func<string[], Task<string?>>? cli = null)
    {
        _port = port;
        _adapters = adapters ?? ReadAdapters;
        _realCli = cli is null;
        _cli = cli ?? (args => TailscalePlaces.RunCliAsync(args));
    }

    public virtual string? TailscaleIp() => PickTailscale(_adapters())?.ToString();

    public virtual IReadOnlyList<WakeTarget> WakeTargets() => PickWakeTargets(_adapters(), null);

    public virtual async Task<TailscaleInfo?> TailscaleInfoAsync(bool fresh)
    {
        lock (_lock)
        {
            if (!fresh && _info is { } c && DateTime.UtcNow - c.At < TimeSpan.FromSeconds(30)) return c.Info;
        }
        TailscaleInfo info;
        if (_realCli && TailscalePlaces.CliPath() is null)
            info = new TailscaleInfo(false, null, null);
        else
        {
            var status = await _cli(["status", "--json"]);
            var serve = await _cli(["serve", "status", "--json"]);
            info = new TailscaleInfo(status is not null || serve is not null, DnsNameFromStatus(status), ServeUrlFor(serve, _port()));
        }
        lock (_lock) _info = (DateTime.UtcNow, info);
        return info;
    }

    // ---- アダプターを読む ----

    public static IReadOnlyList<NetAdapter> ReadAdapters()
    {
        var list = new List<NetAdapter>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                IReadOnlyList<IPAddress> addrs;
                try { addrs = ni.GetIPProperties().UnicastAddresses.Select(u => u.Address).ToList(); }
                catch (NetworkInformationException) { addrs = []; }
                var kind = ni.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
                        or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit => NetAdapterKind.Wired,
                    NetworkInterfaceType.Wireless80211 => NetAdapterKind.Wireless,
                    _ => NetAdapterKind.Other,
                };
                byte[] mac;
                try { mac = ni.GetPhysicalAddress().GetAddressBytes(); }
                catch (NetworkInformationException) { mac = []; }
                list.Add(new NetAdapter(ni.Name, ni.Description, mac, kind, ni.OperationalStatus == OperationalStatus.Up, addrs));
            }
        }
        catch (NetworkInformationException) { }
        return list;
    }

    // ---- 選ぶ（テストする部分） ----

    /// <summary>この PC の Tailscale の IPv4。名前が「Tailscale」のアダプターを先に見て、なければ 100.64.0.0/10 のアドレスを探す。</summary>
    public static IPAddress? PickTailscale(IReadOnlyList<NetAdapter> adapters)
    {
        static IPAddress? V4(NetAdapter a) => a.Addresses.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork && PeerRules.IsTailscale(ip));
        foreach (var a in adapters.Where(a => a.Up && a.Name.Contains("tailscale", StringComparison.OrdinalIgnoreCase)))
            if (V4(a) is { } ip) return ip;
        foreach (var a in adapters.Where(a => a.Up))
            if (V4(a) is { } ip) return ip;
        return null;
    }

    /// <summary>
    /// スマホから起こす（Wake-on-LAN）先。動いている有線・Wi-Fi のアダプターで、LAN の IPv4 を持ち、仮想でないもの。
    /// <paramref name="lanIp"/> を持つものを先に、次に有線を先に並べる。
    /// </summary>
    public static IReadOnlyList<WakeTarget> PickWakeTargets(IReadOnlyList<NetAdapter> adapters, IPAddress? lanIp)
    {
        var found = adapters.Where(IsWakeCandidate)
            .OrderBy(a => lanIp is not null && a.Addresses.Contains(lanIp) ? 0 : 1)
            .ThenBy(a => a.Kind == NetAdapterKind.Wired ? 0 : 1);
        var list = new List<WakeTarget>();
        foreach (var a in found)
        {
            var t = new WakeTarget(FormatMac(a.Mac), a.Kind == NetAdapterKind.Wired);
            if (!list.Any(x => x.Mac == t.Mac)) list.Add(t);
        }
        return list;
    }

    /// <summary>家の LAN でスマホがつなぐ IPv4（動いている有線・Wi-Fi の、仮想でないアダプターの 10/8・172.16/12・192.168/16）。</summary>
    public static IReadOnlyList<IPAddress> LanAddresses(IReadOnlyList<NetAdapter> adapters) =>
        adapters.Where(a => a.Up && a.Kind != NetAdapterKind.Other && !IsVirtual(a.Name, a.Description))
            .OrderBy(a => a.Kind == NetAdapterKind.Wired ? 0 : 1)
            .SelectMany(a => a.Addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateV4(ip)))
            .Distinct()
            .ToList();

    private static bool IsWakeCandidate(NetAdapter a) =>
        a.Up && a.Kind != NetAdapterKind.Other && a.Mac.Length == 6 && a.Mac.Any(b => b != 0) && (a.Mac[0] & 1) == 0
        && a.Addresses.Any(ip => ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateV4(ip))
        && !IsVirtual(a.Name, a.Description);

    private static bool IsPrivateV4(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
    }

    /// <summary>仮想のアダプター（WSL・Hyper-V・VirtualBox・VMware・VPN）か Bluetooth。起こしても意味がない。</summary>
    internal static bool IsVirtual(string name, string description)
    {
        var n = name.ToLowerInvariant();
        var d = description.ToLowerInvariant();
        return n.StartsWith("vethernet", StringComparison.Ordinal) || n.StartsWith("tailscale", StringComparison.Ordinal)
            || new[] { "hyper-v", "virtual", "vmware", "virtualbox", "tap-windows", "wintun", "tailscale", "wireguard", "vpn", "bluetooth" }.Any(d.Contains);
    }

    internal static string FormatMac(byte[] mac) => string.Join(':', mac.Select(b => b.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>tailscale status --json の Self.DNSName（末尾の . を取る）。</summary>
    internal static string? DnsNameFromStatus(string? json)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("Self", out var self) && self.TryGetProperty("DNSName", out var n) && n.ValueKind == JsonValueKind.String)
            {
                var name = n.GetString()!.Trim().TrimEnd('.');
                return name.Length == 0 ? null : name;
            }
        }
        catch (JsonException) { }
        return null;
    }

    /// <summary>tailscale serve status --json の中から、127.0.0.1:port（または localhost:port）を出している HTTPS のアドレス。</summary>
    internal static string? ServeUrlFor(string? json, int port)
    {
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Web", out var web) || web.ValueKind != JsonValueKind.Object) return null;
            string[] targets = [$"127.0.0.1:{port}", $"localhost:{port}"];
            foreach (var site in web.EnumerateObject())
            {
                if (!site.Value.TryGetProperty("Handlers", out var handlers) || handlers.ValueKind != JsonValueKind.Object) continue;
                var ours = handlers.EnumerateObject().Any(h => h.Name == "/"
                    && h.Value.TryGetProperty("Proxy", out var proxy) && proxy.ValueKind == JsonValueKind.String
                    && targets.Any(t => proxy.GetString()!.TrimEnd('/').EndsWith(t, StringComparison.Ordinal)));
                if (!ours) continue;
                var hp = site.Name;
                var colon = hp.LastIndexOf(':');
                var (host, p) = colon > 0 ? (hp[..colon], hp[(colon + 1)..]) : (hp, "443");
                return p == "443" ? $"https://{host}/" : $"https://{host}:{p}/";
            }
        }
        catch (JsonException) { }
        return null;
    }
}
