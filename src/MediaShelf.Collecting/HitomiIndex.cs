using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MediaShelf.Collecting;

/// <summary>
/// hitomi.la の題名の索引を読む（サイトの検索欄と同じ決まり。2027-01-01 に search.js で確認）。言葉はサイトへ送らない：
/// 言葉の SHA-256 の頭 4 バイトを鍵に、索引（節が 464 バイトの木）の要る節だけを取り、作品の番号の一覧を読む。
/// </summary>
/// <param name="read">ファイルの一部を取る（範囲がなければ全部）。つながらなければ <see cref="HttpRequestException"/>。</param>
public sealed class HitomiIndex(Func<string, (long From, long To)?, CancellationToken, Task<byte[]>> read, Func<DateTimeOffset>? now = null)
{
    public const string Origin = "https://ltn.gold-usergeneratedcontent.net";

    private const int NodeSize = 464, Branches = 17, KeySize = 4, Deepest = 12;

    /// <summary>覚えておく節の深さ（上の 3 段で約 300。下の段は数が多く、同じ所をもう一度読むことも少ない）。</summary>
    private const int KeptDepth = 3;

    /// <summary>索引は日に何度か作り直され、前の版は消える。</summary>
    private static readonly TimeSpan VersionAge = TimeSpan.FromHours(1);

    /// <summary>これより多くの作品にある言葉は、絞り込みに使えないので一覧を取らない。</summary>
    public const int MostIds = 20_000;

    private sealed record Node(List<byte[]> Keys, List<(long At, int Length)> Data, long[] Children);

    private readonly Dictionary<long, Node> _nodes = [];
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private string? _version;
    private DateTimeOffset _versionAt;

    /// <summary>その言葉のある作品の番号。1 つもなければ空、多すぎれば null。</summary>
    /// <exception cref="HttpRequestException">つながらない・断られた。</exception>
    /// <exception cref="FormatException">索引の形が変わった。</exception>
    public async Task<IReadOnlySet<int>?> FindAsync(string word, CancellationToken ct = default)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(word.ToLowerInvariant()))[..KeySize];
        if (_version is null || _now() - _versionAt >= VersionAge)
        {
            var version = Encoding.ASCII.GetString(await read($"{Origin}/galleriesindex/version", null, ct)).Trim();
            if (version.Length is 0 or > 20 || !version.All(char.IsAsciiDigit))
                throw new FormatException("hitomi.la の索引の版を読めませんでした。");
            if (version != _version)
                _nodes.Clear();
            (_version, _versionAt) = (version, _now());
        }
        var at = 0L;
        for (var depth = 0; depth < Deepest; depth++)
        {
            var node = await NodeAsync(at, depth, ct);
            var i = node.Keys.FindIndex(k => key.AsSpan().SequenceCompareTo(k) <= 0);
            if (i >= 0 && key.AsSpan().SequenceEqual(node.Keys[i]))
                return await IdsAsync(node.Data[i], ct);
            at = node.Children[i < 0 ? node.Keys.Count : i];
            if (at == 0)
                return new HashSet<int>();
        }
        throw new FormatException("hitomi.la の索引を読めませんでした。");
    }

    private async Task<Node> NodeAsync(long at, int depth, CancellationToken ct)
    {
        if (_nodes.TryGetValue(at, out var known))
            return known;
        var node = Parse(await read($"{Origin}/galleriesindex/galleries.{_version}.index", (at, at + NodeSize - 1), ct));
        if (depth < KeptDepth)
            _nodes[at] = node;
        return node;
    }

    private static Node Parse(byte[] bytes)
    {
        try
        {
            var at = 0;
            int Int() => BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan((at += 4) - 4, 4));
            long Long() => BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan((at += 8) - 8, 8));
            var keys = new List<byte[]>();
            for (var count = Int(); count > 0; count--)
            {
                var size = Int();
                keys.Add(bytes[at..(at += size)]);
            }
            var data = new List<(long, int)>();
            for (var count = Int(); count > 0; count--)
                data.Add((Long(), Int()));
            var children = new long[Branches];
            for (var i = 0; i < Branches; i++)
                children[i] = Long();
            return keys.Count == data.Count && keys.Count < Branches ? new(keys, data, children) : throw new FormatException("hitomi.la の索引の形が変わりました。");
        }
        catch (ArgumentException ex)
        {
            throw new FormatException("hitomi.la の索引の形が変わりました。", ex);
        }
    }

    private async Task<IReadOnlySet<int>?> IdsAsync((long At, int Length) data, CancellationToken ct)
    {
        if (data.Length > 4 + MostIds * 4)
            return null;
        var bytes = await read($"{Origin}/galleriesindex/galleries.{_version}.data", (data.At, data.At + data.Length - 1), ct);
        var ids = new HashSet<int>();
        for (var i = 4; i + 4 <= bytes.Length; i += 4) // はじめの 4 バイトは数
            ids.Add(BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(i, 4)));
        return ids;
    }
}
