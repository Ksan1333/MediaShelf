namespace MediaShelf.Remote;

/// <summary>スマホから PC を起こす（Wake-on-LAN）ための、LAN のアダプターの MAC アドレス。</summary>
public sealed record WakeTarget(string Mac, bool Wired);

/// <summary>Tailscale の CLI に聞いた答え（外からつなぐときのアドレス）。</summary>
public sealed record TailscaleInfo(bool Cli, string? DnsName, string? ServeUrl);

/// <summary>
/// Windows に頼る操作。MediaShelf.Server（net10.0-windows）が差し込む。差し込まれていなければ、その操作は 501（not_supported）か「なし」。
/// </summary>
public interface IRemoteHost
{
    /// <summary>この PC の Tailscale の IPv4（動いていなければ null）。</summary>
    string? TailscaleIp() => null;
    IReadOnlyList<WakeTarget> WakeTargets() => [];
    Task<TailscaleInfo?> TailscaleInfoAsync(bool fresh) => Task.FromResult<TailscaleInfo?>(null);
    /// <summary>Windows の起動時に起動するか（分からなければ null）。</summary>
    bool? Autostart() => null;
    bool SetAutostart(bool enabled) => false;
    /// <summary>フォルダーを選ぶ窓を出す（選ばなければ null）。</summary>
    Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
    bool CanPickFolder => false;
    /// <summary>エクスプローラーで開く・表示する。</summary>
    bool Open(string path) => false;
    bool Reveal(string path) => false;
}

internal sealed class NoHost : IRemoteHost;
