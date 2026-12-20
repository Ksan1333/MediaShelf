using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace MediaShelf.Remote;

/// <summary>
/// mDNS で <c>_mediashelf._tcp.local.</c> を名乗る（MediaRelay の mdns.rs。設計書 7 章）。MediaShelf Pocket はこれで家の PC を見つける
/// （PC の IP が変わっても設定し直さなくてよい）。NuGet を使わないので、問い合わせに答えるだけの小さな応答器を自分で持つ。
/// 家の LAN の IPv4 のアダプターだけで名乗る（Tailscale はマルチキャストを通さない。スマホは Tailscale のアドレスを /api/me で受け取る）。
/// </summary>
public sealed class MdnsAdvertiser : IDisposable
{
    public const string ServiceType = "_mediashelf._tcp.local";
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;
    private const uint Ttl = 120;

    private readonly MdnsRecords _records;
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    private MdnsAdvertiser(MdnsRecords records, UdpClient udp)
    {
        _records = records;
        _udp = udp;
        _loop = Task.Run(ReceiveLoopAsync);
        _ = AnnounceAsync();
    }

    /// <summary>名乗り始める。5353 番を開けなければ null（Pocket は IP を手で入れればつながる）。</summary>
    public static MdnsAdvertiser? Start(string serverName, int port, IReadOnlyList<IPAddress> lanAddresses)
    {
        if (lanAddresses.Count == 0) return null;
        UdpClient? udp = null;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
            var joined = 0;
            foreach (var ip in lanAddresses)
            {
                try
                {
                    udp.JoinMulticastGroup(Group, ip);
                    joined++;
                }
                catch (SocketException) { }
            }
            if (joined == 0)
            {
                udp.Dispose();
                return null;
            }
            udp.MulticastLoopback = false;
            return new MdnsAdvertiser(MdnsRecords.Create(serverName, port, lanAddresses), udp);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or NetworkInformationException)
        {
            udp?.Dispose();
            return null;
        }
    }

    private async Task AnnounceAsync()
    {
        try
        {
            // 名乗り始めは 2 回知らせる（RFC 6762 の 8.3）
            for (var i = 0; i < 2 && !_stop.IsCancellationRequested; i++)
            {
                await SendAsync(_records.Response(MdnsRecords.AllTypes, Ttl));
                await Task.Delay(1000, _stop.Token);
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ReceiveLoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            UdpReceiveResult got;
            try { got = await _udp.ReceiveAsync(_stop.Token); }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { return; }
            catch (SocketException)
            {
                // つながりが切れている間は続けて失敗する。空回りしない
                try { await Task.Delay(1000, _stop.Token); }
                catch (OperationCanceledException) { return; }
                continue;
            }
            var wanted = MdnsRecords.ParseQuestions(got.Buffer);
            if (wanted is null) continue;
            var types = _records.Matching(wanted);
            if (types == 0) continue;
            try { await SendAsync(_records.Response(types, Ttl)); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }
    }

    private Task SendAsync(byte[] packet) => _udp.SendAsync(packet, packet.Length, new IPEndPoint(Group, MdnsPort));

    public void Dispose()
    {
        try
        {
            // 「もういない」（TTL 0）を知らせてから閉じる
            var bye = _records.Response(MdnsRecords.AllTypes, 0);
            _udp.Send(bye, bye.Length, new IPEndPoint(Group, MdnsPort));
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        _stop.Cancel();
        _udp.Dispose();
        try { _loop.Wait(TimeSpan.FromSeconds(1)); }
        catch (AggregateException) { }
    }
}

/// <summary>名乗る中身（PTR・SRV・TXT・A）と、問い合わせの読み方（テストする部分）。</summary>
internal sealed class MdnsRecords
{
    public const int Ptr = 1, Srv = 2, Txt = 4, A = 8, Meta = 16;
    public const int AllTypes = Ptr | Srv | Txt | A;

    public string Instance { get; }
    public string Host { get; }
    public int Port { get; }
    public IReadOnlyList<IPAddress> Addresses { get; }

    private MdnsRecords(string instance, string host, int port, IReadOnlyList<IPAddress> addresses)
    {
        Instance = instance;
        Host = host;
        Port = port;
        Addresses = addresses;
    }

    public static MdnsRecords Create(string serverName, int port, IReadOnlyList<IPAddress> addresses)
    {
        // インスタンス名は表示用（日本語も可、63 バイトまで）。ホスト名は英数字とハイフンにし、Windows 自身の「PC名.local」とぶつからないよう前に付ける
        var label = TrimUtf8(string.IsNullOrWhiteSpace(serverName) ? "MediaShelf" : serverName.Trim().Replace('.', ' '), 63);
        var host = new string(serverName.Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
        if (host.Length > 40) host = host[..40].Trim('-');
        host = host.Length == 0 ? "mediashelf" : "mediashelf-" + host;
        return new MdnsRecords($"{label}.{MdnsAdvertiser.ServiceType}", $"{host}.local", port, addresses);
    }

    private static string TrimUtf8(string s, int maxBytes)
    {
        while (Encoding.UTF8.GetByteCount(s) > maxBytes) s = s[..^1];
        return s;
    }

    /// <summary>問い合わせのうち、こちらが答えるもの（なければ 0）。</summary>
    public int Matching(IReadOnlyList<(string Name, int Type)> questions)
    {
        var types = 0;
        foreach (var (name, type) in questions)
        {
            var any = type == 255;
            if (Same(name, MdnsAdvertiser.ServiceType) && (type == 12 || any)) types |= AllTypes;
            else if (Same(name, "_services._dns-sd._udp.local") && (type == 12 || any)) types |= Meta;
            else if (Same(name, Instance))
            {
                if (type == 33 || any) types |= Srv | A;
                if (type == 16 || any) types |= Txt;
            }
            else if (Same(name, Host) && (type == 1 || any)) types |= A;
        }
        return types;
    }

    private static bool Same(string a, string b) => string.Equals(a.TrimEnd('.'), b.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);

    /// <summary>答えのパケット（名前は縮めない）。</summary>
    public byte[] Response(int types, uint ttl)
    {
        var answers = new List<byte[]>();
        if ((types & Meta) != 0) answers.Add(Record("_services._dns-sd._udp.local", 12, false, ttl, Name(MdnsAdvertiser.ServiceType)));
        if ((types & Ptr) != 0) answers.Add(Record(MdnsAdvertiser.ServiceType, 12, false, ttl, Name(Instance)));
        if ((types & Srv) != 0)
        {
            var target = Name(Host);
            var data = new byte[6 + target.Length];
            // 優先度 0・重み 0・ポート
            data[4] = (byte)(Port >> 8);
            data[5] = (byte)Port;
            target.CopyTo(data, 6);
            answers.Add(Record(Instance, 33, true, ttl, data));
        }
        if ((types & Txt) != 0)
        {
            var kv = Encoding.UTF8.GetBytes("app=MediaShelf");
            answers.Add(Record(Instance, 16, true, ttl, [(byte)kv.Length, .. kv]));
        }
        if ((types & A) != 0)
            foreach (var ip in Addresses.Where(a => a.AddressFamily == AddressFamily.InterNetwork))
                answers.Add(Record(Host, 1, true, ttl, ip.GetAddressBytes()));
        var head = new byte[12];
        head[2] = 0x84; // 答え・権威あり
        head[6] = (byte)(answers.Count >> 8);
        head[7] = (byte)answers.Count;
        return [.. head, .. answers.SelectMany(a => a)];
    }

    private static byte[] Record(string name, int type, bool unique, uint ttl, byte[] data)
    {
        var n = Name(name);
        var r = new byte[n.Length + 10 + data.Length];
        n.CopyTo(r, 0);
        var i = n.Length;
        r[i] = (byte)(type >> 8);
        r[i + 1] = (byte)type;
        r[i + 2] = (byte)(unique ? 0x80 : 0x00); // cache-flush の印（自分だけが持つ記録）
        r[i + 3] = 0x01; // IN
        r[i + 4] = (byte)(ttl >> 24);
        r[i + 5] = (byte)(ttl >> 16);
        r[i + 6] = (byte)(ttl >> 8);
        r[i + 7] = (byte)ttl;
        r[i + 8] = (byte)(data.Length >> 8);
        r[i + 9] = (byte)data.Length;
        data.CopyTo(r, i + 10);
        return r;
    }

    /// <summary>名前を「長さ＋ラベル」の並びにする。インスタンス名（最初のラベル）だけは「.」を区切りにしない。</summary>
    internal static byte[] Name(string name)
    {
        var labels = new List<string>();
        var rest = name.TrimEnd('.');
        var service = "." + MdnsAdvertiser.ServiceType;
        if (rest.EndsWith(service, StringComparison.OrdinalIgnoreCase) && rest.Length > service.Length)
        {
            labels.Add(rest[..^service.Length]);
            rest = MdnsAdvertiser.ServiceType;
        }
        labels.AddRange(rest.Split('.', StringSplitOptions.RemoveEmptyEntries));
        var bytes = new List<byte>();
        foreach (var l in labels)
        {
            var b = Encoding.UTF8.GetBytes(l);
            bytes.Add((byte)Math.Min(63, b.Length));
            bytes.AddRange(b.Take(63));
        }
        bytes.Add(0);
        return [.. bytes];
    }

    /// <summary>問い合わせのパケットの質問（名前と種類）。答えのパケット・壊れたパケットは null。</summary>
    public static IReadOnlyList<(string Name, int Type)>? ParseQuestions(byte[] p)
    {
        if (p.Length < 12 || (p[2] & 0x80) != 0) return null;
        var count = (p[4] << 8) | p[5];
        var list = new List<(string, int)>();
        var pos = 12;
        for (var q = 0; q < count; q++)
        {
            if (ReadName(p, ref pos) is not { } name || pos + 4 > p.Length) return null;
            var type = (p[pos] << 8) | p[pos + 1];
            pos += 4;
            list.Add((name, type));
        }
        return list;
    }

    /// <summary>名前を読む（縮めた名前の指し先もたどる。輪にならないよう 20 回まで）。</summary>
    internal static string? ReadName(byte[] p, ref int pos)
    {
        var labels = new List<string>();
        var at = pos;
        var jumped = false;
        for (var guard = 0; guard < 128; guard++)
        {
            if (at >= p.Length) return null;
            var len = p[at];
            if (len == 0)
            {
                if (!jumped) pos = at + 1;
                return string.Join('.', labels);
            }
            if ((len & 0xC0) == 0xC0)
            {
                if (at + 1 >= p.Length || guard > 20) return null;
                var target = ((len & 0x3F) << 8) | p[at + 1];
                if (!jumped) pos = at + 2;
                jumped = true;
                at = target;
                continue;
            }
            if (at + 1 + len > p.Length) return null;
            labels.Add(Encoding.UTF8.GetString(p, at + 1, len));
            at += 1 + len;
        }
        return null;
    }
}
