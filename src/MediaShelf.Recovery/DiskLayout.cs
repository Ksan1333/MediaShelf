using System.Buffers.Binary;
using System.Text;

namespace MediaShelf.Recovery;

/// <summary>パーティションの表の種類（None は、表のない 1 つのボリュームの複製）。</summary>
public enum PartitionTable { None, Mbr, Gpt }

public enum FileSystemKind { Unknown, Ntfs, BitLocker, Fat, ExFat, ReFs }

/// <summary>1 つのパーティション。Offset・Length はバイト。</summary>
public sealed record Partition(int Number, long Offset, long Length, string Name, FileSystemKind FileSystem)
{
    /// <summary>Windows が自分のために作る、利用者のファイルが入らない領域（予約と、起動用の EFI）。</summary>
    public bool IsManagement { get; init; }
}

/// <summary>ディスクのパーティションの並び（MBR・GPT）。</summary>
public sealed record DiskLayout(PartitionTable Table, int SectorSize, IReadOnlyList<Partition> Partitions)
{
    private const int MaxPartitions = 256;

    /// <summary>GPT の種類：Microsoft reserved partition と EFI system partition。</summary>
    private static readonly Guid[] ManagementTypes = [new("e3c9e316-0b5c-4db8-817d-f92df00215ae"), new("c12a7328-f81f-11d2-ba4b-00a0c93ec93b")];

    public static DiskLayout Read(IBlockSource source)
    {
        // ボリュームだけを複製したものは、先頭がそのままブートセクター
        if (Probe(source, 0) is var whole and not FileSystemKind.Unknown)
            return new(PartitionTable.None, source.SectorSize, [new(1, 0, source.Length, "", whole)]);

        // USB のアダプターには、セクターの大きさを 512 と 4096 で読み替えるものがあり、表の番号の単位がディスクの言う大きさと違うことがある。
        // 中身（ファイルシステム）が見つかるほうを採る
        DiskLayout? first = null;
        foreach (var sector in new[] { source.SectorSize, 512, 4096 }.Distinct())
        {
            foreach (var layout in Tables(source, sector))
            {
                if (layout is not { Partitions.Count: > 0 })
                    continue;
                if (layout.Partitions.Any(p => p.FileSystem != FileSystemKind.Unknown))
                    return layout;
                first ??= layout;
            }
        }
        return first ?? new(PartitionTable.None, source.SectorSize, []);
    }

    /// <summary>
    /// 読む順の表。GPT のディスクの MBR には、GPT だと知らせる種類（EE）が入っている。それがなくてほかのパーティションがあれば、今の表は MBR で、
    /// GPT は MBR に作り直す前の残り（Windows は消さないことがある）なので、あとに回す。
    /// </summary>
    private static IEnumerable<DiskLayout?> Tables(IBlockSource source, int sector)
    {
        var mbr = ReadMbr(source, sector);
        var isMbr = mbr is { Partitions.Count: > 0 } && !Entries(source.ReadExactly(0, 512)).Any(e => e.Type == 0xEE);
        if (isMbr)
            yield return mbr;
        yield return ReadGpt(source, sector);
        if (!isMbr)
            yield return mbr;
    }

    /// <summary>その場所から始まるファイルシステムを、ブートセクターの印で見分ける。</summary>
    public static FileSystemKind Probe(IBlockSource source, long offset)
    {
        if (offset < 0 || offset > source.Length - 512)
            return FileSystemKind.Unknown;
        Span<byte> s = stackalloc byte[512];
        try
        {
            source.ReadExactly(offset, s);
        }
        catch (BadSectorException)
        {
            return FileSystemKind.Unknown; // 先頭が読めないだけで、ほかのパーティションまで出せなくしない
        }
        if (s.Slice(3, 8).SequenceEqual("NTFS    "u8))
            return FileSystemKind.Ntfs;
        if (s.Slice(3, 8).SequenceEqual("-FVE-FS-"u8))
            return FileSystemKind.BitLocker;
        if (s.Slice(3, 8).SequenceEqual("EXFAT   "u8))
            return FileSystemKind.ExFat;
        if (s.Slice(3, 4).SequenceEqual("ReFS"u8))
            return FileSystemKind.ReFs;
        if (s[510] == 0x55 && s[511] == 0xAA && (s.Slice(0x52, 5).SequenceEqual("FAT32"u8) || s.Slice(0x36, 3).SequenceEqual("FAT"u8)))
            return FileSystemKind.Fat;
        return FileSystemKind.Unknown;
    }

    private static DiskLayout? ReadMbr(IBlockSource source, int sector)
    {
        if (source.Length < 512 || TryRead(source, 0, 512) is not { } mbr || mbr[510] != 0x55 || mbr[511] != 0xAA)
            return null;
        var found = new List<Partition>();
        long extended = 0;
        foreach (var (type, start, count) in Entries(mbr))
        {
            if (type is 0x05 or 0x0F or 0x85)
                extended = extended == 0 ? start : extended;
            else if (type is not (0 or 0xEE))
                Add(found, source, (long)start * sector, (long)count * sector, $"種類 {type:X2}");
        }

        // 拡張パーティション：中の表が次の表を指す。壊れて輪になっていても終わるように、進むほうだけをたどる
        for (long at = extended, next; at != 0 && found.Count < MaxPartitions; at = next)
        {
            next = 0;
            if (TryRead(source, at * sector, 512) is not { } table || table[510] != 0x55 || table[511] != 0xAA)
                break;
            foreach (var (type, start, count) in Entries(table))
            {
                if (type is 0x05 or 0x0F or 0x85)
                    next = extended + start > at ? extended + start : 0;
                else if (type != 0)
                    Add(found, source, (at + start) * sector, (long)count * sector, $"種類 {type:X2}");
            }
        }
        return new(PartitionTable.Mbr, sector, found);
    }

    private static List<(byte Type, uint Start, uint Count)> Entries(byte[] table)
    {
        var entries = new List<(byte, uint, uint)>();
        for (var i = 0; i < 4; i++)
        {
            var e = table.AsSpan(0x1BE + (i * 16), 16);
            var start = BinaryPrimitives.ReadUInt32LittleEndian(e[8..]);
            var count = BinaryPrimitives.ReadUInt32LittleEndian(e[12..]);
            if (e[4] != 0 && start != 0 && count != 0)
                entries.Add((e[4], start, count));
        }
        return entries;
    }

    private static DiskLayout? ReadGpt(IBlockSource source, int sector) =>
        // 先頭の表が壊れていれば、終わりにある控えを読む
        ReadGptAt(source, sector, sector) ?? ReadGptAt(source, sector, (source.Length / sector * sector) - sector);

    private static DiskLayout? ReadGptAt(IBlockSource source, int sector, long at)
    {
        if (at < sector || TryRead(source, at, 512) is not { } h || !h.AsSpan(0, 8).SequenceEqual("EFI PART"u8))
            return null;
        var headerSize = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(12));
        if (headerSize is < 92 or > 512)
            return null;
        var crc = BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(16));
        h.AsSpan(16, 4).Clear();
        if (Crc32(h.AsSpan(0, headerSize)) != crc)
            return null;
        var table = BinaryPrimitives.ReadInt64LittleEndian(h.AsSpan(72));
        var count = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(80));
        var size = BinaryPrimitives.ReadInt32LittleEndian(h.AsSpan(84));
        if (count is <= 0 or > 4096 || size is < 128 or > 4096 || table <= 0 || table > source.Length / sector
            || TryRead(source, table * sector, count * size) is not { } entries || Crc32(entries) != BinaryPrimitives.ReadUInt32LittleEndian(h.AsSpan(88)))
            return null;
        var found = new List<Partition>();
        for (var i = 0; i < count && found.Count < MaxPartitions; i++)
        {
            var e = entries.AsSpan(i * size, size);
            if (e[..16].IndexOfAnyExcept((byte)0) < 0)
                continue;
            var start = BinaryPrimitives.ReadInt64LittleEndian(e[32..]);
            var end = BinaryPrimitives.ReadInt64LittleEndian(e[40..]);
            if (start <= 0 || end < start || end > long.MaxValue / sector - 1)
                continue;
            Add(found, source, start * sector, (end - start + 1) * sector, Encoding.Unicode.GetString(e.Slice(56, 72)).TrimEnd('\0'), ManagementTypes.Contains(new Guid(e[..16])));
        }
        return new(PartitionTable.Gpt, sector, found);
    }

    private static void Add(List<Partition> found, IBlockSource source, long offset, long length, string name, bool isManagement = false)
    {
        if (offset < source.Length)
            found.Add(new(found.Count + 1, offset, Math.Min(length, source.Length - offset), name, Probe(source, offset)) { IsManagement = isManagement });
    }

    private static byte[]? TryRead(IBlockSource source, long offset, int count)
    {
        try
        {
            return offset < 0 || offset > source.Length - count ? null : source.ReadExactly(offset, count);
        }
        catch (BadSectorException)
        {
            return null;
        }
    }

    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = uint.MaxValue;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}
