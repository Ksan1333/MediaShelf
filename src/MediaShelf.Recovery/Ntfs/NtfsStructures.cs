using System.Buffers.Binary;
using System.Text;

namespace MediaShelf.Recovery.Ntfs;

/// <summary>NTFS のブートセクターから決まる大きさと場所。</summary>
internal sealed record NtfsGeometry(int ClusterSize, int RecordSize, long TotalClusters, long MftCluster, long MftMirrorCluster)
{
    public static NtfsGeometry Parse(ReadOnlySpan<byte> s)
    {
        if (s.Slice(3, 8).SequenceEqual("-FVE-FS-"u8))
            throw new DiskFormatException("BitLocker で鍵がかかっています。Windows でロックを解除してから選んでください");
        if (!s.Slice(3, 8).SequenceEqual("NTFS    "u8))
            throw new DiskFormatException("NTFS ではありません");
        var sector = BinaryPrimitives.ReadUInt16LittleEndian(s[0x0B..]);
        // 128 を超える値は「2 の何乗か」を負の数で書いたもの（64 KB を超えるクラスター）
        var perCluster = s[0x0D] <= 128 ? s[0x0D] : 1L << Math.Min(256 - s[0x0D], 31);
        var cluster = sector * perCluster;
        if (sector is < 256 or > 4096 || !long.IsPow2(sector) || cluster is <= 0 or > 2 << 20 || !long.IsPow2(cluster))
            throw new DiskFormatException("NTFS の先頭の情報が壊れています（クラスターの大きさ）");
        var r = (sbyte)s[0x40];
        var record = r > 0 ? r * cluster : 1L << Math.Min(-r, 31);
        if (record is < 512 or > 65536 || !long.IsPow2(record))
            throw new DiskFormatException("NTFS の先頭の情報が壊れています（MFT のレコードの大きさ）");
        return new((int)cluster, (int)record, BinaryPrimitives.ReadInt64LittleEndian(s[0x28..]) / perCluster,
            BinaryPrimitives.ReadInt64LittleEndian(s[0x30..]), BinaryPrimitives.ReadInt64LittleEndian(s[0x38..]));
    }
}

/// <summary>
/// 修正配列（fixup）。NTFS は MFT のレコードと索引の塊を書くとき、512 バイトごとの終わりの 2 バイトを印に置き換え、元の 2 バイトを先頭近くの配列に退けておく。
/// 印がそろっていなければ、書いている途中で切れた（または壊れた）もの。
/// </summary>
internal static class Fixup
{
    private const int Stride = 512; // セクターが 4096 のディスクでも 512

    /// <summary>元の 2 バイトへ戻す。印が合わなければ false（中身は使わない）。</summary>
    public static bool Apply(Span<byte> block)
    {
        if (block.Length < Stride || block.Length % Stride != 0)
            return false;
        var offset = BinaryPrimitives.ReadUInt16LittleEndian(block[4..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(block[6..]);
        if (count != (block.Length / Stride) + 1 || offset < 8 || offset % 2 != 0 || offset + (count * 2) > Stride - 2)
            return false;
        var mark = block.Slice(offset, 2);
        for (var i = 1; i < count; i++)
        {
            if (!block.Slice((i * Stride) - 2, 2).SequenceEqual(mark))
                return false;
        }
        for (var i = 1; i < count; i++)
            block.Slice(offset + (i * 2), 2).CopyTo(block[((i * Stride) - 2)..]);
        return true;
    }
}

/// <summary>続いているクラスターのまとまり。Lcn が <see cref="Hole"/> なら、ディスクに場所がない（読むと 0）。</summary>
internal readonly record struct DataRun(long Vcn, long Clusters, long Lcn)
{
    public const long Hole = -1;

    public bool IsHole => Lcn == Hole;

    /// <summary>番地の並び（data run）を解く。番地は前との差で書かれ、負のこともある。</summary>
    public static List<DataRun> Decode(ReadOnlySpan<byte> bytes, long startVcn, long totalClusters)
    {
        var runs = new List<DataRun>();
        long vcn = startVcn, lcn = 0;
        while (bytes.Length > 0 && bytes[0] != 0)
        {
            int lengthSize = bytes[0] & 0xF, offsetSize = bytes[0] >> 4;
            if (lengthSize is 0 or > 8 || offsetSize > 8 || 1 + lengthSize + offsetSize > bytes.Length)
                throw Broken();
            var clusters = Signed(bytes.Slice(1, lengthSize));
            if (clusters <= 0 || clusters > long.MaxValue / 2 - vcn)
                throw Broken();
            if (offsetSize == 0)
            {
                runs.Add(new(vcn, clusters, Hole));
            }
            else
            {
                lcn = unchecked(lcn + Signed(bytes.Slice(1 + lengthSize, offsetSize)));
                if (lcn < 0 || clusters > totalClusters || lcn > totalClusters - clusters)
                    throw Broken();
                runs.Add(new(vcn, clusters, lcn));
            }
            vcn += clusters;
            bytes = bytes[(1 + lengthSize + offsetSize)..];
        }
        return runs;

        static DiskFormatException Broken() => new("ファイルの番地の情報が壊れています");
    }

    private static long Signed(ReadOnlySpan<byte> bytes)
    {
        long value = (sbyte)bytes[^1];
        for (var i = bytes.Length - 2; i >= 0; i--)
            value = (value << 8) | bytes[i];
        return value;
    }
}

/// <summary>MFT のレコードの中の 1 つの属性。</summary>
internal sealed class NtfsAttribute
{
    public const uint StandardInformation = 0x10, AttributeList = 0x20, FileName = 0x30, VolumeName = 0x60, Data = 0x80,
        IndexRoot = 0x90, IndexAllocation = 0xA0, Bitmap = 0xB0, ReparsePoint = 0xC0, End = 0xFFFFFFFF;

    public required uint Type { get; init; }
    public required string Name { get; init; }
    public required ushort Flags { get; init; }

    /// <summary>レコードの中にある中身（resident）。ディスクの別の場所にあれば null。</summary>
    public byte[]? Value { get; init; }

    public long StartVcn { get; init; }
    public IReadOnlyList<DataRun> Runs { get; init; } = [];
    public int CompressionUnit { get; init; }
    public long RealSize { get; init; }
    public long InitializedSize { get; init; }

    public bool IsCompressed => (Flags & 0x00FF) != 0;
    public bool IsEncrypted => (Flags & 0x4000) != 0;
}

/// <summary>MFT のレコード 1 つ（1 つのファイルかフォルダー、またはその続き）。</summary>
internal sealed record MftRecord(ushort Sequence, bool InUse, bool IsDirectory, NtfsReference BaseRecord, IReadOnlyList<NtfsAttribute> Attributes)
{
    /// <summary>レコードを読む。印・修正配列が合わなければ null。raw の中身は書き換わる。</summary>
    public static MftRecord? Parse(Span<byte> raw, long totalClusters)
    {
        if (!raw[..4].SequenceEqual("FILE"u8) || !Fixup.Apply(raw))
            return null;
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(raw[0x16..]);
        var used = BinaryPrimitives.ReadUInt32LittleEndian(raw[0x18..]);
        if (used > raw.Length)
            return null;
        var attributes = new List<NtfsAttribute>();
        int at = BinaryPrimitives.ReadUInt16LittleEndian(raw[0x14..]);
        while (at + 4 <= used)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(raw[at..]);
            if (type == NtfsAttribute.End)
                return new(BinaryPrimitives.ReadUInt16LittleEndian(raw[0x10..]), (flags & 1) != 0, (flags & 2) != 0,
                    new(BinaryPrimitives.ReadUInt64LittleEndian(raw[0x20..])), attributes);
            if (at + 0x18 > used)
                return null;
            var length = BinaryPrimitives.ReadUInt32LittleEndian(raw[(at + 4)..]);
            if (length < 0x18 || length % 8 != 0 || length > used - at || ParseAttribute(type, raw.Slice(at, (int)length), totalClusters) is not { } attribute)
                return null;
            attributes.Add(attribute);
            at += (int)length;
        }
        return null; // 終わりの印がない
    }

    private static NtfsAttribute? ParseAttribute(uint type, ReadOnlySpan<byte> a, long totalClusters)
    {
        int nameLength = a[9] * 2, nameOffset = BinaryPrimitives.ReadUInt16LittleEndian(a[0xA..]);
        if (nameLength > 0 && nameOffset + nameLength > a.Length)
            return null;
        var name = nameLength == 0 ? "" : Encoding.Unicode.GetString(a.Slice(nameOffset, nameLength));
        var flags = BinaryPrimitives.ReadUInt16LittleEndian(a[0xC..]);
        if (a[8] == 0)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(a[0x10..]);
            var offset = BinaryPrimitives.ReadUInt16LittleEndian(a[0x14..]);
            return offset > a.Length || size > a.Length - offset ? null
                : new() { Type = type, Name = name, Flags = flags, Value = a.Slice(offset, (int)size).ToArray(), RealSize = size, InitializedSize = size };
        }
        if (a.Length < 0x40)
            return null;
        var runsAt = BinaryPrimitives.ReadUInt16LittleEndian(a[0x20..]);
        if (runsAt > a.Length)
            return null;
        var start = BinaryPrimitives.ReadInt64LittleEndian(a[0x10..]);
        if (start < 0)
            return null;
        List<DataRun> runs;
        try
        {
            runs = DataRun.Decode(a[runsAt..], start, totalClusters);
        }
        catch (DiskFormatException)
        {
            return null;
        }
        return new()
        {
            Type = type, Name = name, Flags = flags, StartVcn = start, Runs = runs,
            CompressionUnit = BinaryPrimitives.ReadUInt16LittleEndian(a[0x22..]),
            RealSize = BinaryPrimitives.ReadInt64LittleEndian(a[0x30..]),
            InitializedSize = BinaryPrimitives.ReadInt64LittleEndian(a[0x38..]),
        };
    }
}

/// <summary>MFT のレコードの番号（48 ビット）と、使い回した回数（16 ビット）。回数が違えば、別のファイルに使い直されている。</summary>
public readonly record struct NtfsReference(ulong Value)
{
    public long Number => (long)(Value & 0xFFFF_FFFF_FFFF);

    public ushort Sequence => (ushort)(Value >> 48);
}

/// <summary>$FILE_NAME の中身（フォルダーの索引にも同じ形で入っている）。</summary>
internal sealed record NtfsFileName(NtfsReference Parent, DateTime CreatedUtc, DateTime ModifiedUtc, long Size, uint Attributes, uint ReparseTag, byte Namespace, string Name)
{
    private const int HeaderSize = 0x42;

    /// <summary>8.3 の短い名前だけのもの（長い名前が別にある）。</summary>
    public bool IsShortNameOnly => Namespace == 2;

    public static NtfsFileName? Parse(ReadOnlySpan<byte> v)
    {
        if (v.Length < HeaderSize || HeaderSize + (v[0x40] * 2) > v.Length || v[0x40] == 0)
            return null;
        return new(new(BinaryPrimitives.ReadUInt64LittleEndian(v)), NtfsTime.From(BinaryPrimitives.ReadInt64LittleEndian(v[8..])),
            NtfsTime.From(BinaryPrimitives.ReadInt64LittleEndian(v[0x10..])), BinaryPrimitives.ReadInt64LittleEndian(v[0x30..]),
            BinaryPrimitives.ReadUInt32LittleEndian(v[0x38..]), BinaryPrimitives.ReadUInt32LittleEndian(v[0x3C..]), v[0x41],
            Encoding.Unicode.GetString(v.Slice(HeaderSize, v[0x40] * 2)));
    }
}

internal static class NtfsTime
{
    /// <summary>壊れた日時（範囲の外）は <see cref="DateTime.MinValue"/> にする。</summary>
    public static DateTime From(long fileTime)
    {
        try
        {
            return DateTime.FromFileTimeUtc(fileTime);
        }
        catch (ArgumentOutOfRangeException)
        {
            return DateTime.MinValue;
        }
    }
}
