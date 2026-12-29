using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace MediaShelf.Remote.Security;

/// <summary>
/// 端末が家にいるか外出先かを決める（設計書 9.1）。iPhone はいつも ts.net（tailscale serve）で開くので、アドレスだけでは分からない。
/// tailscale serve が付ける送り元のアドレス（X-Forwarded-For。端末の Tailscale のアドレス）で端末を特定し、
/// tailscale status --json でその端末への経路が家の LAN の直接の経路（192.168.x など）なら「家」、それ以外（中継・外の回線）は「外出先」。
/// 聞いた答えは 30 秒覚える。ただし「外出先」は 2 秒だけ：家にいても、つなぎ始めは中継を通り、直接の経路が決まるまで外出先に見えることがある（2026-12-29）。
/// </summary>
public sealed class TailscalePlaces(Func<Task<string?>>? statusJson = null, Func<DateTime>? now = null)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30), AwayTtl = TimeSpan.FromSeconds(2);
    private readonly Func<Task<string?>> _statusJson = statusJson ?? RunStatusAsync;
    private readonly Func<DateTime> _now = now ?? (() => DateTime.UtcNow);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime At, Dictionary<string, string?> Routes)? _cache;

    /// <summary>"home"・"away"。</summary>
    public async Task<string> PlaceOfAsync(IPAddress tailscaleIp)
    {
        var ip = Normalize(tailscaleIp);
        return IsHome(await RoutesAsync(Ttl), ip) || IsHome(await RoutesAsync(AwayTtl), ip) ? "home" : "away";
    }

    private static bool IsHome(Dictionary<string, string?>? routes, string ip) => routes is not null && routes.TryGetValue(ip, out var cur) && cur is not null && IsLanEndpoint(cur);

    private static string Normalize(IPAddress ip) => (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();

    private async Task<Dictionary<string, string?>?> RoutesAsync(TimeSpan ttl)
    {
        if (_cache is { } c && _now() - c.At < ttl) return c.Routes;
        await _gate.WaitAsync();
        try
        {
            if (_cache is { } c2 && _now() - c2.At < ttl) return c2.Routes;
            var json = await _statusJson();
            var routes = json is null ? null : ParseRoutes(json);
            if (routes is not null) _cache = (_now(), routes);
            return routes;
        }
        finally { _gate.Release(); }
    }

    /// <summary>tailscale status --json の Peer から、端末の Tailscale のアドレス → 今の直接の経路（CurAddr。中継なら null）。</summary>
    internal static Dictionary<string, string?> ParseRoutes(string json)
    {
        var map = new Dictionary<string, string?>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("Peer", out var peers) || peers.ValueKind != JsonValueKind.Object) return map;
            foreach (var p in peers.EnumerateObject())
            {
                var cur = p.Value.TryGetProperty("CurAddr", out var ca) && ca.ValueKind == JsonValueKind.String ? ca.GetString() : null;
                if (string.IsNullOrEmpty(cur)) cur = null;
                if (!p.Value.TryGetProperty("TailscaleIPs", out var ips) || ips.ValueKind != JsonValueKind.Array) continue;
                foreach (var ip in ips.EnumerateArray())
                {
                    if (ip.GetString() is { } s && IPAddress.TryParse(s, out var a)) map[Normalize(a)] = cur;
                }
            }
        }
        catch (JsonException) { }
        return map;
    }

    /// <summary>192.168.1.23:41641・[fe80::1]:41641 などが家の LAN か（Tailscale のアドレスは含めない）。</summary>
    internal static bool IsLanEndpoint(string endpoint)
    {
        var host = endpoint;
        if (host.StartsWith('['))
        {
            var close = host.IndexOf(']');
            host = close > 0 ? host[1..close] : host;
        }
        else if (host.Count(c => c == ':') == 1) host = host[..host.IndexOf(':')];
        return IPAddress.TryParse(host, out var ip) && !IPAddress.IsLoopback(ip) && PeerRules.IsLan(ip);
    }

    internal static string? CliPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var p = Path.Combine(pf, "Tailscale", "tailscale.exe");
            if (File.Exists(p)) return p;
            return Media.Ffmpeg.FindInPath("tailscale.exe");
        }
        return Media.Ffmpeg.FindInPath("tailscale");
    }

    private static Task<string?> RunStatusAsync() => RunCliAsync("status", "--json");

    /// <summary>Tailscale の CLI を動かして標準出力を返す（CLI がない・失敗・5 秒で終わらなければ null）。</summary>
    internal static async Task<string?> RunCliAsync(params string[] args)
    {
        var cli = CliPath();
        if (cli is null) return null;
        try
        {
            using var p = Process.Start(Media.Ffmpeg.Command(cli, args));
            if (p is null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                var text = await p.StandardOutput.ReadToEndAsync(cts.Token);
                await p.WaitForExitAsync(cts.Token);
                return p.ExitCode == 0 ? text : null;
            }
            catch (OperationCanceledException)
            {
                await Media.Ffmpeg.KillAsync(p); // 応えない CLI を残さない
                return null;
            }
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }
}
