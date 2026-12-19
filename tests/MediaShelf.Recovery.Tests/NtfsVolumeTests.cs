using System.Security.Cryptography;
using MediaShelf.Recovery.Ntfs;

namespace MediaShelf.Recovery.Tests;

/// <summary>Windows が作った NTFS の複製から、フォルダーの木とファイルの中身が、Windows で読んだものと同じに読める。</summary>
public sealed class NtfsVolumeTests(DiskFixture fixture) : IClassFixture<DiskFixture>
{
    private static NtfsVolume Open(IBlockSource disk)
    {
        var partition = Assert.Single(DiskLayout.Read(disk).Partitions);
        return NtfsVolume.Open(new SliceBlockSource(disk, partition.Offset, partition.Length));
    }

    private static void Walk(NtfsVolume volume, NtfsReference folder, string prefix, Dictionary<string, NtfsEntry> found)
    {
        var listing = volume.List(folder);
        Assert.Equal(0, listing.Damaged);
        foreach (var e in listing.Entries)
        {
            if (prefix.Length == 0 && (e.Name == "System Volume Information" || e.Name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase)))
                continue;
            found.Add(prefix + e.Name, e);
            if (e.IsDirectory && !e.IsLink)
                Walk(volume, e.Reference, prefix + e.Name + "\\", found);
        }
    }

    [Fact]
    public void Layout_FindsTheNtfsPartition()
    {
        var layout = DiskLayout.Read(new MemorySource(fixture.Image));
        Assert.Equal(PartitionTable.Mbr, layout.Table);
        Assert.Equal(FileSystemKind.Ntfs, Assert.Single(layout.Partitions).FileSystem);
        Assert.Equal("FIXTURE", Open(new MemorySource(fixture.Image)).Label);
    }

    [Fact]
    public void Tree_IsTheSameAsWindows()
    {
        var found = new Dictionary<string, NtfsEntry>();
        Walk(Open(new MemorySource(fixture.Image)), NtfsVolume.Root, "", found);

        Assert.Equal(fixture.Expected.Select(e => e.Path).Order(StringComparer.Ordinal), found.Keys.Order(StringComparer.Ordinal)); // 消したものも、短い名前も出ない
        Assert.All(fixture.Expected, e => Assert.Equal(e.Kind, found[e.Path] switch { { IsLink: true } => 'L', { IsDirectory: true } => 'D', _ => 'F' }));
    }

    [Fact]
    public void Contents_AreTheSameAsWindows()
    {
        var volume = Open(new MemorySource(fixture.Image));
        foreach (var expected in fixture.Expected.Where(e => e.Kind == 'F'))
        {
            var file = volume.Open(volume.Find(expected.Path)!.Reference);
            Assert.Equal(NtfsContentState.Available, file.State);
            Assert.Equal(expected.Size, file.Size);
            Assert.Equal(expected.CreatedUtc, file.CreatedUtc);
            Assert.Equal(expected.ModifiedUtc, file.ModifiedUtc);
            using var stream = file.OpenRead();
            Assert.False(stream.CanWrite);
            Assert.True(expected.Sha256 == Convert.ToHexStringLower(SHA256.HashData(stream)), $"中身が違う: {expected.Path}");
        }
    }

    /// <summary>途中から少しずつ読んでも、前から読んだものと同じ（圧縮・まばら・細かく分かれたもの）。</summary>
    [Theory]
    [InlineData("圧縮.txt")]
    [InlineData("まばら.bin")]
    [InlineData("ばらばら.bin")]
    [InlineData("書きかけ.bin")]
    public void Contents_CanBeReadFromAnywhere(string path)
    {
        var volume = Open(new MemorySource(fixture.Image));
        using var stream = volume.Open(volume.Find(path)!.Reference).OpenRead();
        var all = new byte[stream.Length];
        stream.ReadExactly(all);
        var part = new byte[5003];
        for (long at = stream.Length - 1; at > 0; at -= 61_001)
        {
            stream.Position = at;
            var n = stream.ReadAtLeast(part, part.Length, throwOnEndOfStream: false);
            Assert.Equal(Math.Min(part.Length, stream.Length - at), n);
            Assert.True(all.AsSpan((int)at, n).SequenceEqual(part.AsSpan(0, n)));
        }
    }

    /// <summary>複製に、確かめたい形（番地の続きが別のレコード・索引の塊・圧縮・まばら）が本当に入っている。</summary>
    [Fact]
    public void Fixture_CoversTheHardShapes()
    {
        var disk = new MemorySource(fixture.Image);
        var layout = DiskLayout.Read(disk).Partitions[0];
        var volume = new SliceBlockSource(disk, layout.Offset, layout.Length);
        var geometry = NtfsGeometry.Parse(volume.ReadExactly(0, 512));
        bool attributeList = false, index = false, compressed = false, hole = false, uninitialized = false, deleted = false;
        for (long at = 0; at + geometry.RecordSize <= volume.Length; at += geometry.RecordSize)
        {
            if (MftRecord.Parse(volume.ReadExactly(at, geometry.RecordSize), geometry.TotalClusters) is not { } record)
                continue;
            deleted |= !record.InUse;
            foreach (var a in record.Attributes.Where(_ => record.InUse))
            {
                attributeList |= a.Type == NtfsAttribute.AttributeList;
                index |= a is { Type: NtfsAttribute.IndexAllocation, Name: "$I30" };
                compressed |= a is { Type: NtfsAttribute.Data, IsCompressed: true, CompressionUnit: > 0 };
                hole |= a is { Type: NtfsAttribute.Data, Name: "", IsCompressed: false } && a.Runs.Any(r => r.IsHole);
                uninitialized |= a is { Type: NtfsAttribute.Data, Value: null, StartVcn: 0 } && a.InitializedSize < a.RealSize;
            }
        }
        Assert.Equal((true, true, true, true, true, true), (attributeList, index, compressed, hole, uninitialized, deleted));
    }

    [Fact]
    public void Find_IgnoresCaseAndSeparator()
    {
        var volume = Open(new MemorySource(fixture.Image));
        Assert.NotNull(volume.Find(@"フォルダー/中のフォルダー\もっと中\大きい.BIN"));
        Assert.Null(volume.Find(@"フォルダー\ない.txt"));
        Assert.Null(volume.Find(@"リンク\項目 001.txt")); // リンクの先はたどらない
        Assert.Null(volume.Find("消した.bin"));
        Assert.Throws<DiskFormatException>(() => volume.List(volume.Find("小さい.txt")!.Reference));
    }

    /// <summary>MFT の先頭が読めなければ、控え（$MFTMirr）で場所を引く。</summary>
    [Fact]
    public void Open_FallsBackToTheMftMirror()
    {
        var partition = DiskLayout.Read(new MemorySource(fixture.Image)).Partitions[0];
        var geometry = NtfsGeometry.Parse(fixture.Image.AsSpan((int)partition.Offset, 512));
        var at = partition.Offset + (geometry.MftCluster * geometry.ClusterSize);

        var broken = fixture.Image.ToArray();
        broken.AsSpan((int)at, 4).Clear();
        Assert.NotEmpty(Open(new MemorySource(broken)).List(NtfsVolume.Root).Entries);
        Assert.NotEmpty(Open(new MemorySource(fixture.Image, bad: at)).List(NtfsVolume.Root).Entries);
    }

    /// <summary>使い直されたレコード・壊れたレコードは、別のファイルの中身を返さずに失敗にする。</summary>
    [Fact]
    public void Open_RefusesReusedOrBrokenRecords()
    {
        var volume = Open(new MemorySource(fixture.Image));
        var reference = volume.Find("ばらばら.bin")!.Reference;
        Assert.Throws<DiskFormatException>(() => volume.Open(new NtfsReference(reference.Value + (1UL << 48))));
        Assert.Throws<DiskFormatException>(() => volume.Open(new NtfsReference(0xFFFF_FFFF)));
    }

    /// <summary>不良のセクターに当たったら、0 で埋めたものを黙って返さず、場所を伝える。</summary>
    [Fact]
    public void BadSector_IsReported()
    {
        var needle = "large 00000100"u8.ToArray();
        var at = fixture.Image.AsSpan().IndexOf(needle);
        Assert.True(at > 0);
        var volume = Open(new MemorySource(fixture.Image, bad: at));
        using var stream = volume.Open(volume.Find(@"フォルダー\中のフォルダー\もっと中\大きい.bin")!.Reference).OpenRead();
        Assert.Equal(at, Assert.Throws<BadSectorException>(() => stream.CopyTo(Stream.Null)).Offset);
    }

    /// <summary>複製をどこで切っても・どこを壊しても、決めた失敗だけになる（止まらない・配列の外を読まない）。</summary>
    [Fact]
    public void Damage_NeverEscapesAsAnUnexpectedError()
    {
        var random = new Random(20261219);
        var partition = DiskLayout.Read(new MemorySource(fixture.Image)).Partitions[0];
        var geometry = NtfsGeometry.Parse(fixture.Image.AsSpan((int)partition.Offset, 512));
        var mft = (int)(partition.Offset + (geometry.MftCluster * geometry.ClusterSize));
        for (var round = 0; round < 60; round++)
        {
            var image = fixture.Image.ToArray();
            for (var i = 0; i < 400; i++)
                image[i < 200 ? mft + random.Next(64 * 1024) : random.Next(image.Length)] = (byte)random.Next(256);
            try
            {
                var layout = DiskLayout.Read(new MemorySource(image));
                foreach (var p in layout.Partitions.Where(p => p.FileSystem == FileSystemKind.Ntfs))
                {
                    var volume = NtfsVolume.Open(new SliceBlockSource(new MemorySource(image), p.Offset, p.Length));
                    foreach (var e in volume.List(NtfsVolume.Root).Entries)
                    {
                        try
                        {
                            if (e.IsDirectory)
                                volume.List(e.Reference);
                            else if (volume.Open(e.Reference) is { State: NtfsContentState.Available, Size: < 64 << 20 } file)
                                file.OpenRead().CopyTo(Stream.Null);
                        }
                        catch (DiskFormatException)
                        {
                        }
                    }
                }
            }
            catch (DiskFormatException)
            {
            }
        }
    }
}
