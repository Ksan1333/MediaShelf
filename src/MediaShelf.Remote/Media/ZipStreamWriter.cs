using System.Buffers.Binary;
using System.Text;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Media;

/// <summary>ZIP に入れるファイル。Name は ZIP の中の名前（/ 区切り）、日時はエポックミリ秒。</summary>
public sealed record ZipItem(string Path, string Name, long? Modified, long? Created);

/// <summary>
/// ブラウザー向けの ZIP（MediaRelay の zipper.rs を移した）。展開すると日時が戻るように、各ファイルに
/// - 更新日時：ZIP 本来の日時欄（PC の現地時刻）と、拡張タイムスタンプ（UTC）
/// - 作成日時：NTFS の日時欄（7-Zip など対応する展開ソフトで戻る。Windows 標準の展開は更新日時だけ）
/// を書く。写真・動画はもう圧縮されているので、無圧縮（Stored）で入れる。
/// 先頭から順に書くだけなので、そのまま HTTP で流せる（一時ファイルを作らない）。4 GB を超えるファイルは ZIP64 にする。
/// .NET の ZipArchive は NTFS の日時欄を書けないので、自分で書く。
/// </summary>
public static class ZipStreamWriter
{
    private const uint Sig_Local = 0x04034b50, Sig_Central = 0x02014b50, Sig_Descriptor = 0x08074b50, Sig_End = 0x06054b50;
    private const uint Sig_Zip64End = 0x06064b50, Sig_Zip64Locator = 0x07064b50;
    private const ushort FlagDescriptor = 1 << 3, FlagUtf8 = 1 << 11;

    private sealed class Entry
    {
        public required byte[] Name;
        public required ushort DosTime, DosDate;
        public required byte[] Extra;
        public uint Crc;
        public long Size;
        public long Offset;
        public bool Zip64;
    }

    /// <summary>同じ名前が重なったら「名前 (2).拡張子」にする。</summary>
    internal static List<string> UniqueNames(IReadOnlyList<ZipItem> items)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        foreach (var it in items)
        {
            var name = it.Name;
            for (var i = 2; !used.Add(name); i++)
            {
                var dot = it.Name.LastIndexOf('.');
                var slash = it.Name.LastIndexOf('/');
                var (stem, ext) = dot > 0 && dot > slash + 1 ? (it.Name[..dot], it.Name[dot..]) : (it.Name, "");
                name = $"{stem} ({i}){ext}";
            }
            list.Add(name);
        }
        return list;
    }

    internal static (ushort Time, ushort Date) DosTime(long? ms)
    {
        if (ms is not long m) return (0, (1 << 5) | 1);
        var t = DateTimeOffset.FromUnixTimeMilliseconds(m).ToLocalTime().DateTime;
        if (t.Year < 1980) return (0, (1 << 5) | 1);
        if (t.Year > 2107) t = new DateTime(2107, 12, 31, 23, 59, 58);
        var date = (ushort)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day);
        var time = (ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
        return (time, date);
    }

    private static byte[] Extras(long? modified, long? created)
    {
        var mtime = modified ?? 0;
        var ctime = created ?? modified ?? 0;
        var b = new byte[4 + 32 + 4 + 5];
        var s = b.AsSpan();
        // NTFS（0x000a）：予約 4 バイト・属性 1（24 バイト）：更新・アクセス・作成（FILETIME）
        BinaryPrimitives.WriteUInt16LittleEndian(s, 0x000a);
        BinaryPrimitives.WriteUInt16LittleEndian(s[2..], 32);
        BinaryPrimitives.WriteUInt16LittleEndian(s[8..], 0x0001);
        BinaryPrimitives.WriteUInt16LittleEndian(s[10..], 24);
        BinaryPrimitives.WriteUInt64LittleEndian(s[12..], FileTimes.WindowsTicks(mtime));
        BinaryPrimitives.WriteUInt64LittleEndian(s[20..], FileTimes.WindowsTicks(mtime));
        BinaryPrimitives.WriteUInt64LittleEndian(s[28..], FileTimes.WindowsTicks(ctime));
        // 拡張タイムスタンプ（0x5455）：更新日時だけ（UTC の秒）
        BinaryPrimitives.WriteUInt16LittleEndian(s[36..], 0x5455);
        BinaryPrimitives.WriteUInt16LittleEndian(s[38..], 5);
        s[40] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(s[41..], (uint)Math.Clamp(Math.Floor(mtime / 1000.0), 0, uint.MaxValue));
        return b;
    }

    /// <summary>ZIP を output に書き出す。書いた ZIP の大きさを返す。</summary>
    public static async Task<long> WriteAsync(IReadOnlyList<ZipItem> items, Stream output, CancellationToken ct = default)
    {
        var names = UniqueNames(items);
        var entries = new List<Entry>();
        long offset = 0;
        var buf = new byte[256 * 1024];

        async Task Put(byte[] data)
        {
            await output.WriteAsync(data, ct);
            offset += data.Length;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            var (time, date) = DosTime(it.Modified);
            await using var f = new FileStream(it.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
            var e = new Entry { Name = Encoding.UTF8.GetBytes(names[i]), DosTime = time, DosDate = date, Extra = Extras(it.Modified, it.Created), Offset = offset };
            e.Zip64 = f.Length >= uint.MaxValue;

            // ローカルヘッダー（CRC と大きさは後ろのデータ記述子に書く）
            var zip64Local = e.Zip64 ? 20 : 0;
            var h = new byte[30 + e.Name.Length + zip64Local + e.Extra.Length];
            var hs = h.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(hs, Sig_Local);
            BinaryPrimitives.WriteUInt16LittleEndian(hs[4..], (ushort)(e.Zip64 ? 45 : 20));
            BinaryPrimitives.WriteUInt16LittleEndian(hs[6..], FlagDescriptor | FlagUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(hs[8..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(hs[10..], e.DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(hs[12..], e.DosDate);
            if (e.Zip64)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(hs[18..], uint.MaxValue);
                BinaryPrimitives.WriteUInt32LittleEndian(hs[22..], uint.MaxValue);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(hs[26..], (ushort)e.Name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(hs[28..], (ushort)(zip64Local + e.Extra.Length));
            e.Name.CopyTo(hs[30..]);
            var x = 30 + e.Name.Length;
            if (e.Zip64)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(hs[x..], 0x0001);
                BinaryPrimitives.WriteUInt16LittleEndian(hs[(x + 2)..], 16); // 大きさ 2 つ（ここでは 0。本当の値はデータ記述子）
                x += 20;
            }
            e.Extra.CopyTo(hs[x..]);
            await Put(h);

            // 中身
            var crc = new Crc32();
            int n;
            while ((n = await f.ReadAsync(buf, ct)) > 0)
            {
                crc.Append(buf.AsSpan(0, n));
                await output.WriteAsync(buf.AsMemory(0, n), ct);
                offset += n;
                e.Size += n;
            }
            e.Crc = crc.Value;
            if (e.Size >= uint.MaxValue && !e.Zip64) throw new IOException($"送っている間に大きくなりました: {it.Name}");

            // データ記述子
            var d = new byte[e.Zip64 ? 24 : 16];
            BinaryPrimitives.WriteUInt32LittleEndian(d, Sig_Descriptor);
            BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(4), e.Crc);
            if (e.Zip64)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(8), (ulong)e.Size);
                BinaryPrimitives.WriteUInt64LittleEndian(d.AsSpan(16), (ulong)e.Size);
            }
            else
            {
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(8), (uint)e.Size);
                BinaryPrimitives.WriteUInt32LittleEndian(d.AsSpan(12), (uint)e.Size);
            }
            await Put(d);
            entries.Add(e);
        }

        // 中央ディレクトリ
        var cdStart = offset;
        foreach (var e in entries)
        {
            var bigSize = e.Size >= uint.MaxValue;
            var bigOffset = e.Offset >= uint.MaxValue;
            var z64Len = (bigSize ? 16 : 0) + (bigOffset ? 8 : 0);
            var z64 = z64Len > 0 ? 4 + z64Len : 0;
            var c = new byte[46 + e.Name.Length + z64 + e.Extra.Length];
            var cs = c.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(cs, Sig_Central);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[4..], 45);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[6..], (ushort)(e.Zip64 || z64 > 0 ? 45 : 20));
            BinaryPrimitives.WriteUInt16LittleEndian(cs[8..], FlagDescriptor | FlagUtf8);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[10..], 0);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[12..], e.DosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[14..], e.DosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(cs[16..], e.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(cs[20..], bigSize ? uint.MaxValue : (uint)e.Size);
            BinaryPrimitives.WriteUInt32LittleEndian(cs[24..], bigSize ? uint.MaxValue : (uint)e.Size);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[28..], (ushort)e.Name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(cs[30..], (ushort)(z64 + e.Extra.Length));
            BinaryPrimitives.WriteUInt32LittleEndian(cs[42..], bigOffset ? uint.MaxValue : (uint)e.Offset);
            e.Name.CopyTo(cs[46..]);
            var x = 46 + e.Name.Length;
            if (z64 > 0)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(cs[x..], 0x0001);
                BinaryPrimitives.WriteUInt16LittleEndian(cs[(x + 2)..], (ushort)z64Len);
                x += 4;
                if (bigSize)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(cs[x..], (ulong)e.Size);
                    BinaryPrimitives.WriteUInt64LittleEndian(cs[(x + 8)..], (ulong)e.Size);
                    x += 16;
                }
                if (bigOffset)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(cs[x..], (ulong)e.Offset);
                    x += 8;
                }
            }
            e.Extra.CopyTo(cs[x..]);
            await Put(c);
        }
        var cdSize = offset - cdStart;

        var needZip64 = entries.Count >= ushort.MaxValue || cdStart >= uint.MaxValue || cdSize >= uint.MaxValue;
        if (needZip64)
        {
            var z = new byte[56 + 20];
            var zs = z.AsSpan();
            BinaryPrimitives.WriteUInt32LittleEndian(zs, Sig_Zip64End);
            BinaryPrimitives.WriteUInt64LittleEndian(zs[4..], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(zs[12..], 45);
            BinaryPrimitives.WriteUInt16LittleEndian(zs[14..], 45);
            BinaryPrimitives.WriteUInt64LittleEndian(zs[24..], (ulong)entries.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(zs[32..], (ulong)entries.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(zs[40..], (ulong)cdSize);
            BinaryPrimitives.WriteUInt64LittleEndian(zs[48..], (ulong)cdStart);
            var zip64EndAt = offset;
            BinaryPrimitives.WriteUInt32LittleEndian(zs[56..], Sig_Zip64Locator);
            BinaryPrimitives.WriteUInt64LittleEndian(zs[64..], (ulong)zip64EndAt);
            BinaryPrimitives.WriteUInt32LittleEndian(zs[72..], 1);
            await Put(z);
        }
        var end = new byte[22];
        var es = end.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(es, Sig_End);
        var count = (ushort)Math.Min(entries.Count, ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(es[8..], count);
        BinaryPrimitives.WriteUInt16LittleEndian(es[10..], count);
        BinaryPrimitives.WriteUInt32LittleEndian(es[12..], needZip64 ? uint.MaxValue : (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(es[16..], needZip64 ? uint.MaxValue : (uint)cdStart);
        await Put(end);
        await output.FlushAsync(ct);
        return offset;
    }
}

/// <summary>CRC-32（ZIP と同じ、多項式 0xEDB88320）。System.IO.Hashing は NuGet なので自分で持つ。</summary>
public sealed class Crc32
{
    private static readonly uint[] Table = MakeTable();
    private uint _crc = 0xFFFFFFFF;

    private static uint[] MakeTable()
    {
        var t = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            t[i] = c;
        }
        return t;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        var c = _crc;
        foreach (var b in data) c = Table[(c ^ b) & 0xFF] ^ (c >> 8);
        _crc = c;
    }

    public uint Value => _crc ^ 0xFFFFFFFF;
}
