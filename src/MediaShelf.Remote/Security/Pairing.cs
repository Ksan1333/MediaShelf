using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace MediaShelf.Remote.Security;

public enum PairCheckKind { Ok, NoCode, Expired, Wrong, Locked }

public readonly record struct PairCheck(PairCheckKind Kind, int Left = 0);

/// <summary>
/// ペアリング（MediaRelay の設計書 8 章）。PC で「端末を追加」を押すと 6 桁のコードを出す。
/// コードは 5 分で無効になり、5 回間違えると使えなくなる。合っていれば端末ごとのトークンを渡す。DB にはトークンのハッシュだけを置く。
/// </summary>
public sealed class Pairing(TimeProvider? clock = null)
{
    public static readonly TimeSpan CodeTtl = TimeSpan.FromMinutes(5);
    public const int MaxAttempts = 5;

    private sealed class Code
    {
        public required string Value;
        public required DateTimeOffset Expires;
        public int AttemptsLeft = MaxAttempts;
    }

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private Code? _code;

    /// <summary>新しいコードを出す（前のコードは使えなくなる）。戻り値は（コード, 期限のエポックミリ秒）。</summary>
    public (string Code, long ExpiresAtMs) NewCode()
    {
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var expires = _clock.GetUtcNow() + CodeTtl;
        lock (_lock) _code = new Code { Value = code, Expires = expires };
        return (code, expires.ToUnixTimeMilliseconds());
    }

    public void Cancel()
    {
        lock (_lock) _code = null;
    }

    /// <summary>今のコード（期限内で、使い切っていないもの）。</summary>
    public (string Code, long ExpiresAtMs)? Current()
    {
        lock (_lock)
        {
            if (_code is { } c && c.Expires > _clock.GetUtcNow() && c.AttemptsLeft > 0) return (c.Value, c.Expires.ToUnixTimeMilliseconds());
            return null;
        }
    }

    /// <summary>入力を確かめる。合っていればコードは消える（1 回だけ使える）。</summary>
    public PairCheck Check(string input)
    {
        var digits = new string(input.Where(char.IsAsciiDigit).ToArray());
        lock (_lock)
        {
            if (_code is not { } c) return new(PairCheckKind.NoCode);
            if (c.Expires <= _clock.GetUtcNow())
            {
                _code = null;
                return new(PairCheckKind.Expired);
            }
            if (c.AttemptsLeft == 0) return new(PairCheckKind.Locked);
            if (Tokens.FixedTimeEquals(digits, c.Value))
            {
                _code = null;
                return new(PairCheckKind.Ok);
            }
            c.AttemptsLeft--;
            return c.AttemptsLeft == 0 ? new(PairCheckKind.Locked) : new(PairCheckKind.Wrong, c.AttemptsLeft);
        }
    }
}

public static class Tokens
{
    /// <summary>端末に渡すトークン（32 バイトの乱数。URL で使える Base64、43 文字）。</summary>
    public static string NewToken() => Base64Url(RandomNumberGenerator.GetBytes(32));

    /// <summary>秘密の値を、そのままではなく 16 進のハッシュにする（DB に置く形）。</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>ランダムな 16 進の識別子。</summary>
    public static string NewId(int bytes) => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>長さ以外で時間差の出ない比較。</summary>
    public static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>つないでよい相手か（MediaRelay の設計書 1 章：インターネットには公開しない）。</summary>
public static class PeerRules
{
    /// <summary>自宅 LAN（ループバック・プライベート・リンクローカル・IPv6 の ULA とリンクローカル）と Tailscale だけを通す。</summary>
    public static bool IsAllowed(IPAddress ip) => IsLan(ip) || IsTailscale(ip);

    /// <summary>自宅 LAN の中か（Tailscale は含めない）。ペアリングはここからだけ受け付ける。</summary>
    public static bool IsLan(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 127 || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return false;
        if (IsTailscale(ip)) return false;
        var s = ip.GetAddressBytes();
        var first = (s[0] << 8) | s[1];
        return IPAddress.IsLoopback(ip) || (first & 0xfe00) == 0xfc00 || (first & 0xffc0) == 0xfe80;
    }

    /// <summary>Tailscale のアドレスか（IPv4 は 100.64.0.0/10、IPv6 は fd7a:115c:a1e0::/48）。</summary>
    public static bool IsTailscale(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork) return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        return ip.AddressFamily == AddressFamily.InterNetworkV6 && b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
    }
}
