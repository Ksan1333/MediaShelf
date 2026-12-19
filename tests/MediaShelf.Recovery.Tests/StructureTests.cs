using System.Buffers.Binary;
using System.Text;
using MediaShelf.Recovery.Ntfs;

namespace MediaShelf.Recovery.Tests;

/// <summary>小さな形を 1 つずつ：修正配列・番地の並び・圧縮・パーティションの表・ごみ箱の情報・読み出し元・安全の決まり。</summary>
public sealed class StructureTests
{
    [Fact]
    public void Fixup_RestoresTheOriginalBytes_AndRejectsATornBlock()
    {
        var block = new byte[1024];
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(4), 0x30);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(6), 3);
        new byte[] { 7, 0, 0x11, 0x22, 0x33, 0x44 }.CopyTo(block, 0x30);
        block[510] = block[1022] = 7;
        var torn = block.ToArray();
        torn[1022] = 6; // 後ろの半分だけ、前に書いたもの

        Assert.True(Fixup.Apply(block));
        Assert.Equal(new byte[] { 0x11, 0x22 }, block[510..512]);
        Assert.Equal(new byte[] { 0x33, 0x44 }, block[1022..1024]);
        Assert.False(Fixup.Apply(torn));
        Assert.False(Fixup.Apply(new byte[1024])); // 数が合わない
    }

    [Fact]
    public void DataRuns_HandleNegativeOffsetsAndHoles()
    {
        // 24 クラスター（番地 0x5634）・16 クラスターの穴・8 クラスター（前から -0x100）
        byte[] bytes = [0x21, 0x18, 0x34, 0x56, 0x01, 0x10, 0x21, 0x08, 0x00, 0xFF, 0x00];
        Assert.Equal([new(0, 24, 0x5634), new(24, 16, DataRun.Hole), new(40, 8, 0x5534)], DataRun.Decode(bytes, 0, 0x10000));
        Assert.Equal(100, DataRun.Decode(bytes, 100, 0x10000)[0].Vcn); // 続きのレコードは途中の番号から
    }

    [Theory]
    [InlineData(new byte[] { 0x21, 0x18, 0x34 })] // 途中で切れている
    [InlineData(new byte[] { 0x21, 0x18, 0x00, 0x80, 0x00 })] // 負の番地
    [InlineData(new byte[] { 0x21, 0x18, 0xFF, 0x7F, 0x00 })] // ディスクの外
    [InlineData(new byte[] { 0x11, 0x00, 0x05, 0x00 })] // 長さ 0
    [InlineData(new byte[] { 0x19, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 })] // 長さが 9 バイト
    public void DataRuns_RejectBrokenBytes(byte[] bytes) => Assert.Throws<DiskFormatException>(() => DataRun.Decode(bytes, 0, 0x1000));

    [Fact]
    public void Lznt1_ExpandsLiteralsMatchesAndRawChunks()
    {
        // [MS-XCA] 2.5 の例（縮めたもの）
        var packed = Convert.FromHexString("38B08846232000204720410010A24701A045204400084501507900C045200524138805B4024A44EF0358028C091601484500BE009E000401189000");
        var text = "F# F# G A A G F# E D D E F# F# E E F# F# G A A G F# E D D E F# E D D E E F# D E F# G F# D E F# G F# E D E A F# F# G A A G F# E D D E F# E D D\0";
        var output = new byte[text.Length + 10];
        Lznt1.Decompress(packed, output);
        Assert.Equal(text, Encoding.ASCII.GetString(output, 0, text.Length));
        Assert.All(output[text.Length..], b => Assert.Equal(0, b));

        // 縮めずに置いた塊（先頭の印が 0x3FFF）
        var raw = new byte[4098];
        raw[0] = 0xFF;
        raw[1] = 0x3F;
        raw.AsSpan(2).Fill(9);
        var plain = new byte[4096];
        Lznt1.Decompress(raw, plain);
        Assert.All(plain, b => Assert.Equal(9, b));

        Assert.Throws<DiskFormatException>(() => Lznt1.Decompress(packed.AsSpan(0, 20), new byte[4096]));
        Assert.Throws<DiskFormatException>(() => Lznt1.Decompress([0x02, 0xB0, 0x01, 0xFF, 0xFF], new byte[4096])); // まだ書いていない前を指す
    }

    [Fact]
    public void Geometry_ReadsSignedSizes_AndExplainsBitLocker()
    {
        var boot = Boot("NTFS    ");
        boot[0x0D] = 8;
        boot[0x40] = unchecked((byte)-10);
        Assert.Equal((4096, 1024), (NtfsGeometry.Parse(boot).ClusterSize, NtfsGeometry.Parse(boot).RecordSize));
        boot[0x0D] = 0xF4; // 2^12 セクター = 2 MB
        boot[0x40] = unchecked((byte)-12);
        Assert.Equal((2 << 20, 4096), (NtfsGeometry.Parse(boot).ClusterSize, NtfsGeometry.Parse(boot).RecordSize));
        boot[0x0D] = 3;
        Assert.Throws<DiskFormatException>(() => NtfsGeometry.Parse(boot));
        Assert.Contains("BitLocker", Assert.Throws<DiskFormatException>(() => NtfsGeometry.Parse(Boot("-FVE-FS-"))).Message);
    }

    private static byte[] Boot(string name)
    {
        var boot = new byte[512];
        Encoding.ASCII.GetBytes(name).CopyTo(boot, 3);
        BinaryPrimitives.WriteUInt16LittleEndian(boot.AsSpan(0x0B), 512);
        BinaryPrimitives.WriteInt64LittleEndian(boot.AsSpan(0x28), 1 << 20);
        boot[510] = 0x55;
        boot[511] = 0xAA;
        return boot;
    }

    private static void Entry(byte[] disk, int table, int slot, byte type, uint start, uint count)
    {
        var e = disk.AsSpan(table + 0x1BE + (slot * 16));
        e[4] = type;
        BinaryPrimitives.WriteUInt32LittleEndian(e[8..], start);
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], count);
        disk[table + 510] = 0x55;
        disk[table + 511] = 0xAA;
    }

    [Fact]
    public void Mbr_ReadsPrimaryAndLogicalPartitions()
    {
        var disk = new byte[512 * 100];
        Entry(disk, 0, 0, 0x07, 10, 5);
        Entry(disk, 0, 1, 0x0F, 20, 60);
        Entry(disk, 20 * 512, 0, 0x07, 2, 5); // 22 から
        Entry(disk, 20 * 512, 1, 0x05, 30, 30); // 次の表は 50
        Entry(disk, 50 * 512, 0, 0x07, 1, 500); // 51 から。ディスクの終わりで切る
        Entry(disk, 50 * 512, 1, 0x05, 0x10, 30); // 前へ戻る指し方（輪）はたどらない
        Boot("NTFS    ").CopyTo(disk, 10 * 512);
        Boot("-FVE-FS-").CopyTo(disk, 22 * 512);

        var layout = DiskLayout.Read(new MemorySource(disk));
        Assert.Equal(PartitionTable.Mbr, layout.Table);
        Assert.Equal([(1, 10L * 512, 5L * 512, FileSystemKind.Ntfs), (2, 22L * 512, 5L * 512, FileSystemKind.BitLocker), (3, 51L * 512, 49L * 512, FileSystemKind.Unknown)],
            layout.Partitions.Select(p => (p.Number, p.Offset, p.Length, p.FileSystem)));
    }

    private static byte[] Gpt(int sector, bool breakPrimary)
    {
        var disk = new byte[sector * 64];
        Entry(disk, 0, 0, 0xEE, 1, 63);
        var entries = new byte[128 * 4];
        entries.AsSpan(128, 16).Fill(1); // 先頭の 1 つは空き
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(128 + 32), 20);
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(128 + 40), 29);
        Encoding.Unicode.GetBytes("データ").CopyTo(entries, 128 + 56);
        new Guid("e3c9e316-0b5c-4db8-817d-f92df00215ae").ToByteArray().CopyTo(entries, 256); // Windows の予約の領域
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(256 + 32), 30);
        BinaryPrimitives.WriteInt64LittleEndian(entries.AsSpan(256 + 40), 34);
        Boot("NTFS    ").CopyTo(disk, 20 * sector);
        Header(1, 2);
        Header(63, 50);
        if (breakPrimary)
            disk[sector + 40] ^= 1;
        return disk;

        void Header(int at, int table)
        {
            entries.CopyTo(disk, table * sector);
            var h = disk.AsSpan(at * sector, 92);
            "EFI PART"u8.CopyTo(h);
            BinaryPrimitives.WriteInt32LittleEndian(h[12..], 92);
            BinaryPrimitives.WriteInt64LittleEndian(h[72..], table);
            BinaryPrimitives.WriteInt32LittleEndian(h[80..], 4);
            BinaryPrimitives.WriteInt32LittleEndian(h[84..], 128);
            BinaryPrimitives.WriteUInt32LittleEndian(h[88..], DiskLayout.Crc32(entries));
            BinaryPrimitives.WriteUInt32LittleEndian(h[16..], DiskLayout.Crc32(h));
        }
    }

    /// <summary>先頭の表が壊れていれば控えを読み、セクターが 4096 のディスクの複製も読む（複製は 512 としか分からない）。</summary>
    [Theory]
    [InlineData(512, false)]
    [InlineData(512, true)]
    [InlineData(4096, false)]
    public void Gpt_ReadsPrimaryOrBackup(int sector, bool breakPrimary)
    {
        var layout = DiskLayout.Read(new MemorySource(Gpt(sector, breakPrimary)));
        Assert.Equal((PartitionTable.Gpt, sector), (layout.Table, layout.SectorSize));
        Assert.Equal([false, true], layout.Partitions.Select(x => x.IsManagement));
        var p = layout.Partitions[0];
        Assert.Equal((20L * sector, 10L * sector, "データ", FileSystemKind.Ntfs), (p.Offset, p.Length, p.Name, p.FileSystem));
    }

    /// <summary>2026-12-19 実機: MBR に作り直したディスクに前の GPT が残っていて、そちらを読んでしまい、1 つも開けなかった。</summary>
    [Fact]
    public void Mbr_WinsOverAGptLeftFromBefore()
    {
        var disk = Gpt(512, breakPrimary: false);
        Entry(disk, 0, 0, 0x07, 8, 40); // GPT だと知らせる印（EE）が、ふつうのパーティションに変わった
        Boot("NTFS    ").CopyTo(disk, 8 * 512);
        var layout = DiskLayout.Read(new MemorySource(disk));
        Assert.Equal(PartitionTable.Mbr, layout.Table);
        Assert.Equal((8L * 512, 40L * 512, FileSystemKind.Ntfs), layout.Partitions.Select(p => (p.Offset, p.Length, p.FileSystem)).Single());

        // MBR のほうに中身が見つからなければ、GPT を使う
        disk.AsSpan(8 * 512, 512).Clear();
        Assert.Equal(PartitionTable.Gpt, DiskLayout.Read(new MemorySource(disk)).Table);
    }

    [Fact]
    public void Layout_HandlesAVolumeImageAndGarbage()
    {
        var volume = new byte[4096];
        Boot("NTFS    ").CopyTo(volume, 0);
        Assert.Equal((PartitionTable.None, 1), (DiskLayout.Read(new MemorySource(volume)).Table, DiskLayout.Read(new MemorySource(volume)).Partitions.Count));
        Assert.Empty(DiskLayout.Read(new MemorySource(new byte[4096])).Partitions);
        Assert.Empty(DiskLayout.Read(new MemorySource([])).Partitions);
        Assert.Empty(DiskLayout.Read(new MemorySource(new byte[4096], bad: 0)).Partitions);
    }

    [Fact]
    public void RecycleInfo_ReadsBothFormats_AndRejectsOthers()
    {
        var when = new DateTime(2016, 5, 4, 3, 2, 1, DateTimeKind.Utc);
        byte[] Make(long version, Action<BinaryWriter> path)
        {
            var memory = new MemoryStream();
            using var w = new BinaryWriter(memory);
            w.Write(version);
            w.Write(77L);
            w.Write(when.ToFileTimeUtc());
            path(w);
            w.Flush();
            return memory.ToArray();
        }
        var text = Encoding.Unicode.GetBytes(@"C:\架空\絵.png" + "\0");
        var v1 = Make(1, w => w.Write([.. text, .. new byte[520 - text.Length]]));
        var v2 = Make(2, w => { w.Write(text.Length / 2); w.Write(text); });
        Assert.Equal(new RecycleInfo(@"C:\架空\絵.png", when, 77), RecycleInfo.Parse(v1));
        Assert.Equal(RecycleInfo.Parse(v1), RecycleInfo.Parse(v2));
        Assert.Null(RecycleInfo.Parse(v2[..^4])); // 途中で切れている
        Assert.Null(RecycleInfo.Parse(Make(3, w => w.Write(text))));
        Assert.Null(RecycleInfo.Parse([1, 2, 3]));
    }

    [Theory]
    [InlineData(512)]
    [InlineData(4096)]
    public void AlignedSource_ReadsAnywhereInWholeSectors(int sector)
    {
        var data = new byte[(3 << 20) + 512];
        new Random(1).NextBytes(data);
        using var source = new AlignedSource(data, sector);
        foreach (var (at, count) in new[] { (0, 1), (511, 2), (4095, 4098), (1000, 2 << 20), (data.Length - 3, 3), (data.Length - 3, 100), (data.Length, 5), (0, data.Length) })
        {
            var buffer = new byte[count];
            var n = source.ReadAt(at, buffer);
            Assert.Equal(Math.Min(count, data.Length - at), n);
            Assert.True(data.AsSpan(at, n).SequenceEqual(buffer.AsSpan(0, n)));
        }
    }

    [Fact]
    public void Slice_StaysInsideItsPartition()
    {
        var slice = new SliceBlockSource(new MemorySource([.. Enumerable.Range(0, 100).Select(i => (byte)i)]), 10, 20);
        var buffer = new byte[50];
        Assert.Equal(5, slice.ReadAt(15, buffer));
        Assert.Equal(new byte[] { 25, 26, 27, 28, 29, 0 }, buffer[..6]);
        Assert.Equal(0, slice.ReadAt(20, buffer));
        Assert.Throws<DiskFormatException>(() => slice.ReadExactly(15, 6));
        Assert.Equal(90, new SliceBlockSource(new MemorySource(new byte[100]), 10, 1000).Length);
    }

    /// <summary>複製は読み取り専用で開く：同じハンドルで書こうとしても断られ、ファイルは変わらない。</summary>
    [Fact]
    public void Image_IsOpenedReadOnly()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, [1, 2, 3]);
            using (var source = new ImageBlockSource(path))
            {
                Assert.Throws<UnauthorizedAccessException>(() => RandomAccess.Write(source.Handle, new byte[] { 9 }, 0));
                Assert.Equal(new byte[] { 2, 3 }, source.ReadExactly(1, 2));
            }
            Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>書き出し先は、別の物理ディスクだけ。分からないときも拒む。</summary>
    [Fact]
    public void Safety_RefusesTheSameOrUnknownDisk()
    {
        Assert.Null(RecoverySafety.RefuseDestination([2], [1]));
        Assert.NotNull(RecoverySafety.RefuseDestination([2], [2]));
        Assert.NotNull(RecoverySafety.RefuseDestination([2], [1, 2])); // いくつかのディスクにまたがるボリューム
        Assert.NotNull(RecoverySafety.RefuseDestination([2], []));
        Assert.NotNull(RecoverySafety.RefuseDestination([], [1]));
        Assert.Null(RecoverySafety.RefuseSource([2], [0]));
        Assert.NotNull(RecoverySafety.RefuseSource([0], [0]));
        Assert.NotNull(RecoverySafety.RefuseSource([], [0]));
        Assert.NotNull(RecoverySafety.RefuseSource([2], []));
    }
}
