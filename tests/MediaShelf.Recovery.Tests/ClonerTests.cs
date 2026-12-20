using MediaShelf.Recovery.Cloning;

namespace MediaShelf.Recovery.Tests;

public sealed class ClonerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("MediaShelf-clone-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Image => Path.Combine(_folder, "disk.img");

    private static byte[] Data(int length)
    {
        var data = new byte[length];
        new Random(7).NextBytes(data);
        for (var i = 0; i < length; i += 97)
            data[i] = (byte)(data[i] | 1);
        return data;
    }

    private static byte[] WithHoles(byte[] data, params long[] sectors)
    {
        var copy = (byte[])data.Clone();
        foreach (var s in sectors)
            copy.AsSpan((int)s, 512).Clear();
        return copy;
    }

    [Fact]
    public void BadSectors_AreLeftAsZero_AndEverythingElseIsCopied()
    {
        var data = Data((3 << 20) + 1536);
        long[] bad = [512 * 10, (1 << 20) + (512 * 300), (1 << 20) + (512 * 301), (3 << 20) + 1024];
        var result = new DiskCloner(new MemorySource(data, 512, bad), Image).Run(new());
        Assert.Equal(new CloneResult(data.Length - (4 * 512), 4 * 512), result);
        Assert.Equal(WithHoles(data, bad), File.ReadAllBytes(Image));
        var map = CloneMap.Load(DiskCloner.MapPathOf(Image), data.Length)!;
        Assert.Equal([(512 * 10, 512), ((1 << 20) + (512 * 300), 1024), ((3 << 20) + 1024, 512)], map.Of(CloneState.Bad).Select(r => ((int)r.Start, (int)r.Length)));
    }

    [Fact]
    public void Stopped_ThenResumed_ReadsOnlyTheRest()
    {
        var data = Data(5 << 20);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => new DiskCloner(new MemorySource(data), Image).Run(new(), new Now(p =>
        {
            if (p.Done >= 2 << 20)
                cancel.Cancel();
        }), cancel.Token));
        Assert.Equal(2 << 20, CloneMap.Load(DiskCloner.MapPathOf(Image), data.Length)!.BytesOf(CloneState.Done));

        var rest = new CountingSource(data);
        Assert.Equal(0, new DiskCloner(rest, Image).Run(new()).Unreadable);
        Assert.Equal((3 << 20) + (2 * (64 << 10)), rest.Read); // 残りと、同じディスクかを確かめる分
        Assert.Equal(data, File.ReadAllBytes(Image));
    }

    [Fact]
    public void UnpluggedDisk_KeepsTheMap()
    {
        var data = Data(4 << 20);
        Assert.Throws<IOException>(() => new DiskCloner(new CountingSource(data) { FailAfter = 2 << 20 }, Image).Run(new()));
        Assert.Equal(2 << 20, CloneMap.Load(DiskCloner.MapPathOf(Image), data.Length)!.BytesOf(CloneState.Done));
        new DiskCloner(new MemorySource(data), Image).Run(new());
        Assert.Equal(data, File.ReadAllBytes(Image));
    }

    [Fact]
    public void ManyErrorsInARow_JumpsAhead_AndComesBackWithoutAsking()
    {
        var data = Data(40 << 20);
        var bad = Enumerable.Range(2, 10).Select(i => (long)i << 20).ToArray();
        var order = new List<long>();
        var result = new DiskCloner(new Watched(new MemorySource(data, 512, bad), order), Image).Run(new());
        Assert.Equal(new CloneResult(data.Length - (10 * 512), 10 * 512), result);
        Assert.Equal(WithHoles(data, bad), File.ReadAllBytes(Image));
        // 傷んだ所は 4 回で抜け（2・3・5・8 の次は 13）、後ろの元気な所を写し終えてから戻る
        Assert.Equal([0, 1, 2, 3, 5, 8, 13, 14], order.Take(8).Select(o => o >> 20));
        Assert.True(order.IndexOf(39L << 20) < order.IndexOf(4L << 20));
    }

    [Fact]
    public void AnotherDiskOfTheSameSize_IsNotMixedIn()
    {
        var first = Data(4 << 20);
        Assert.Throws<IOException>(() => new DiskCloner(new CountingSource(first) { FailAfter = 2 << 20 }, Image).Run(new()));
        var before = File.ReadAllBytes(Image);
        Assert.Throws<OtherDiskException>(() => new DiskCloner(new MemorySource([.. first.Reverse()]), Image).Run(new()));
        Assert.Equal(before, File.ReadAllBytes(Image));
    }

    [Fact]
    public void AnotherFileWithTheSameName_IsNotOverwritten()
    {
        File.WriteAllText(Image, "別のファイル");
        Assert.Throws<IOException>(() => new DiskCloner(new MemorySource(Data(4096)), Image).Run(new()));
        Assert.Equal("別のファイル", File.ReadAllText(Image));
    }

    [Fact]
    public void Map_AlwaysCoversTheDisk_AndSurvivesSaving()
    {
        var random = new Random(3);
        var map = new CloneMap(10_000);
        var expected = Enumerable.Repeat(CloneState.Untried, 10_000).ToArray();
        CloneState[] states = [CloneState.Untried, CloneState.Skipped, CloneState.Narrowed, CloneState.Bad, CloneState.Done];
        for (var i = 0; i < 500; i++)
        {
            var start = random.Next(10_000);
            var length = random.Next(1, Math.Min(900, 10_000 - start) + 1);
            var state = states[random.Next(states.Length)];
            map.Set(start, length, state);
            Array.Fill(expected, state, start, length);
        }
        Assert.Equal(expected, map.Regions.SelectMany(r => Enumerable.Repeat(r.State, (int)r.Length)));
        Assert.All(map.Regions.Zip(map.Regions.Skip(1)), p => Assert.True(p.First.End == p.Second.Start && p.First.State != p.Second.State));
        map.Save(Image);
        Assert.Equal(map.Regions, CloneMap.Load(Image, 10_000)!.Regions);
        Assert.Null(CloneMap.Load(Image, 9_999));
    }

    private sealed class Now(Action<CloneProgress> report) : IProgress<CloneProgress>
    {
        public void Report(CloneProgress value) => report(value);
    }

    [Fact]
    public void Cells_ShowEvenASmallUnreadablePlace()
    {
        var map = new CloneMap(1000);
        map.Set(0, 560, CloneState.Done);
        map.Set(120, 1, CloneState.Bad);
        map.Set(350, 1, CloneState.Narrowed);
        Assert.Equal([CloneState.Done, CloneState.Bad, CloneState.Done, CloneState.Skipped, CloneState.Done, CloneState.Done, CloneState.Untried, CloneState.Untried, CloneState.Untried, CloneState.Untried], map.Cells(10));
        Assert.Equal(1000, new CloneMap(466L << 30).Cells(1000).Count);
    }

    private sealed class Watched(IBlockSource source, List<long> order) : IBlockSource
    {
        public long Length => source.Length;
        public int SectorSize => source.SectorSize;

        public int ReadAt(long offset, Span<byte> buffer)
        {
            order.Add(offset);
            return source.ReadAt(offset, buffer);
        }

        public void Dispose()
        {
        }
    }

    private sealed class CountingSource(byte[] data) : IBlockSource
    {
        public long Read { get; private set; }
        public long FailAfter { get; init; } = long.MaxValue;
        public long Length => data.Length;
        public int SectorSize => 512;

        public int ReadAt(long offset, Span<byte> buffer)
        {
            if (Read >= FailAfter)
                throw new IOException("抜けた");
            data.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            Read += buffer.Length;
            return buffer.Length;
        }

        public void Dispose()
        {
        }
    }
}
