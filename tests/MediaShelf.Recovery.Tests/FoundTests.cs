using System.Text;
using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Found;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.Recovery.Tests;

/// <summary>ごみ箱（R3）・消したファイル（R5）・形で探す（R6）。名前はすべて架空。</summary>
public sealed class FoundTests(DiskFixture fixture) : IClassFixture<DiskFixture>, IDisposable
{
    private static readonly DateTime When = new(2010, 5, 1, 0, 0, 0, DateTimeKind.Utc), Deleted = new(2012, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    private readonly string folder = Directory.CreateTempSubdirectory("mediashelf-found-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    private static NtfsEntry Dir(string name, ulong number) => new(name, new(number), true, 0, When, When, 0, 0);

    private static NtfsEntry File_(string name, ulong number, long size = 3) => new(name, new(number), false, size, When, When, 0, 0);

    /// <summary><c>$I</c> の中身。version 1 は長さの決まった欄、2 は長さ＋名前。</summary>
    internal static byte[] Info(int version, string path, long size)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory))
        {
            writer.Write((long)version);
            writer.Write(size);
            writer.Write(Deleted.ToFileTimeUtc());
            if (version == 2)
                writer.Write(path.Length + 1);
            writer.Write(Encoding.Unicode.GetBytes(version == 2 ? path + "\0" : path.PadRight(260, '\0')));
        }
        return memory.ToArray();
    }

    // ---- ごみ箱 ----

    [Fact]
    public async Task RecycleBin_ShowsEveryUser_WithTheOriginalNames_AndCopiesThem()
    {
        var disk = new FakeDisk
        {
            Folders =
            {
                [5] = [Dir("$Recycle.Bin", 10), Dir("Users", 11)],
                [10] = [Dir("S-1-5-21-1", 20), Dir("S-1-5-21-2", 21), Dir("S-1-5-21-3", 22)],
                [20] = [File_("$IAAAAA1.jpg", 30), File_("$RAAAAA1.jpg", 31), File_("$IBBBBB2", 32), Dir("$RBBBBB2", 33), File_("desktop.ini", 34), File_("$IHHHHH9.txt", 39)],
                [21] = [File_("$RCCCCC3.png", 35), File_("$IDDDDD4.txt", 36), File_("$RDDDDD4.txt", 37)],
                [33] = [File_("中.txt", 40), Dir("奥", 41)],
                [41] = [File_("底.txt", 42)],
            },
            Contents =
            {
                [30] = Info(2, @"C:\Users\架空\Pictures\夏.jpg", 3),
                [32] = Info(1, @"C:\Users\架空\旅行", 6),
                [36] = Info(2, @"D:\メモ\覚え書き.txt", 3),
                [39] = Info(2, @"C:\中身のない情報.txt", 3),
            },
        };
        var found = await RecycleScan.ReadAsync(new SalvageTree(disk, 1));
        Assert.Equal([@"Users\架空\Pictures\夏.jpg", @"Users\架空\旅行", @"元の場所が不明\$RCCCCC3.png", @"メモ\覚え書き.txt"], found.Select(f => f.Path));
        Assert.Equal([Deleted, Deleted, null, Deleted], found.Select(f => f.DeletedUtc));
        Assert.Equal(["架空 のごみ箱", "架空 のごみ箱", "S-1-5-21-2 のごみ箱", "S-1-5-21-2 のごみ箱"], found.Select(f => f.Note)); // 名前が分からなければ SID のまま
        Assert.Equal((true, 6, @"Users\架空", "旅行"), (found[1].IsFolder, found[1].Size, found[1].Folder, found[1].Name));

        var files = new FoundFiles(disk, 1, found);
        Assert.Equal(new SalvageCount(5, 15, 0), await files.CountAsync(null, default));
        var report = await new SalvageCopier().CopyAsync([new(files, @"ごみ箱\架空の領域")], folder, true);
        Assert.True(report.IsComplete);
        Assert.Equal((5, 0), (report.Copied, report.Failed.Count));
        var root = Path.Combine(folder, "ごみ箱", "架空の領域");
        Assert.True(File.Exists(Path.Combine(root, @"Users\架空\Pictures\夏.jpg")));
        Assert.True(File.Exists(Path.Combine(root, @"Users\架空\旅行\奥\底.txt")));
    }

    [Fact]
    public async Task RecycleBin_MayBeMissing() =>
        Assert.Empty(await RecycleScan.ReadAsync(new SalvageTree(new FakeDisk { Folders = { [5] = [Dir("Users", 11)] } }, 1)));

    [Theory]
    [InlineData("$IABC123.txt", true, false)]
    [InlineData("$rABC12z", false, true)]
    [InlineData("$RABC1.txt", false, false)]
    [InlineData("$RABC1234.txt", false, false)]
    [InlineData("$Recycle", false, true)] // 形は同じだが、ごみ箱の外では元のパスが見つからないので、名前は変わらない
    public void RecycleNames_AreRecognized(string name, bool info, bool content) => Assert.Equal((info, content), (RecycleNames.IsInfo(name), RecycleNames.IsContent(name)));

    // ---- 消したファイル ----

    private VolumeDisk Fixture(byte[]? image = null)
    {
        var bytes = image ?? fixture.Image;
        var partition = Assert.Single(DiskLayout.Read(new MemorySource(bytes)).Partitions);
        return new(NtfsVolume.Open(new SliceBlockSource(new MemorySource(bytes), partition.Offset, partition.Length)));
    }

    private static async Task<DeletedScan> ScanAsync(ISalvageDisk disk)
    {
        var scan = new DeletedScan();
        while (!scan.IsDone)
            await scan.StepAsync(disk, 1, default);
        return scan;
    }

    [Fact]
    public async Task DeletedFile_ComesBackWithItsContent()
    {
        // 複製のままでは、中身がディスクに届く前に消してあるので、戻せない
        Assert.Equal(FoundState.Lost, Assert.Single((await ScanAsync(Fixture())).Build(), f => f.Path == DeletedFixture.Name).State);

        var disk = Fixture(DeletedFixture.Fill(fixture.Image));
        var scan = await ScanAsync(disk);
        Assert.Contains(DeletedFixture.Start, scan.GoodStarts());
        var found = scan.Build();
        var file = Assert.Single(found, f => f.Path == DeletedFixture.Name);
        Assert.Equal(FoundState.Good, file.State);
        var live = fixture.Expected.Where(e => e.Kind == 'F').Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain(found, f => f.State == FoundState.Good && live.Contains(f.Path)); // 生きているファイルは出さない

        var report = await new SalvageCopier().CopyAsync([new(new FoundFiles(disk, 1, [file]), "")], folder, true);
        Assert.Equal((1, 0), (report.Copied, report.Failed.Count));
        var copied = new FileInfo(Path.Combine(folder, "消した.bin"));
        Assert.Equal(file.Size, copied.Length);
        Assert.Equal(file.ModifiedUtc, copied.LastWriteTimeUtc);
        Assert.Equal(DeletedFixture.Content, File.ReadAllBytes(copied.FullName));
    }

    [Fact]
    public async Task OverwrittenPlaces_AreReported()
    {
        var filled = DeletedFixture.Fill(fixture.Image);
        var size = Fixture().Volume.ClusterSize;
        Assert.Equal(FoundState.Partial, await StateWith(DeletedFixture.Start / size, 1));
        Assert.Equal(FoundState.Lost, await StateWith(DeletedFixture.Start / size, 5));

        // 「使用中」の表に印を付けた複製で、同じファイルの状態を見る
        async Task<FoundState> StateWith(long cluster, int count)
        {
            var image = (byte[])filled.Clone();
            var bitmap = BitmapOffset();
            for (var c = cluster; c < cluster + count; c++)
                image[bitmap + (c / 8)] |= (byte)(1 << (int)(c % 8));
            return Assert.Single((await ScanAsync(Fixture(image))).Build(), f => f.Path == "消した.bin").State;
        }
    }

    private Partition Partition => Assert.Single(DiskLayout.Read(new MemorySource(fixture.Image)).Partitions);

    /// <summary>複製の中の $Bitmap（MFT の 6 番）の中身の場所。</summary>
    private long BitmapOffset()
    {
        var source = new SliceBlockSource(new MemorySource(fixture.Image), Partition.Offset, Partition.Length);
        var geometry = NtfsGeometry.Parse(source.ReadExactly(0, 512));
        var record = MftRecord.Parse(source.ReadExactly((geometry.MftCluster * geometry.ClusterSize) + (6 * geometry.RecordSize), geometry.RecordSize), geometry.TotalClusters)!;
        return Partition.Offset + (record.Attributes.Single(a => a is { Type: NtfsAttribute.Data, Name: "" }).Runs[0].Lcn * geometry.ClusterSize);
    }

    [Fact]
    public void DeletedScan_RebuildsTheFolders_AndTheNamesBeforeTheRecycleBin()
    {
        static ulong Ref(long number, int sequence) => (ulong)number | ((ulong)sequence << 48);
        static MftFile Gone(long number, ulong parent, string name, byte[]? info = null) => new(Ref(number, 2), parent, name, 10, When, FoundState.Good, number * 4096, info);
        var scan = new DeletedScan();
        scan.Add(new(100, 200,
        [
            new(40, 3, true, Ref(5, 5), "写真"),
            new(41, 8, false, Ref(40, 3), "消したフォルダー"), // 消すと、回数が 1 つ増える
            new(42, 9, true, Ref(5, 5), "あとから作ったもの"),
            new(43, 1, true, Ref(44, 1), "輪"), new(44, 1, true, Ref(43, 1), "輪2"),
            new(50, 1, true, Ref(5, 5), "$Recycle.Bin"), new(51, 1, true, Ref(50, 1), "S-1-5-21-1"),
            new(52, 2, false, Ref(51, 1), "$RBBBBB2"),
        ],
        [
            Gone(60, Ref(40, 3), "a.jpg"), Gone(61, Ref(41, 7), "b.jpg"), Gone(62, Ref(42, 4), "c.jpg"), Gone(63, Ref(43, 1), "d.jpg"), Gone(64, Ref(999, 1), "e.jpg"),
        ]));
        Assert.False(scan.IsDone);
        scan.Add(new(200, 200, [],
        [
            Gone(70, Ref(51, 1), "$IAAAAA1.mp4", Info(2, @"C:\動画\架空の旅行.mp4", 10)), Gone(71, Ref(51, 1), "$RAAAAA1.mp4"),
            Gone(72, Ref(51, 1), "$IBBBBB2", Info(2, @"C:\書類", 10)), Gone(73, Ref(52, 1), "中.txt"), Gone(74, Ref(51, 1), "$RCCCCC3.txt"),
        ]));
        Assert.True(scan.IsDone);
        var found = scan.Build();
        Assert.Equal(
        [
            @"写真\a.jpg", @"写真\消したフォルダー\b.jpg", @"元のフォルダーが不明\c.jpg", @"元のフォルダーが不明\d.jpg", @"元のフォルダーが不明\e.jpg",
            @"動画\架空の旅行.mp4", @"書類\中.txt", @"$Recycle.Bin\S-1-5-21-1\$RCCCCC3.txt",
        ], found.Select(f => f.Path));
        Assert.Equal([null, null, null, null, null, Deleted, Deleted, null], found.Select(f => f.DeletedUtc));
    }

    [Fact]
    public async Task ErasedContent_IsNotSaidToBeTakenOut()
    {
        var disk = new FakeDisk { Found = new byte[4096] }; // SSD が、消した場所を 0 で返す
        var report = await new SalvageCopier().CopyAsync([new(new FoundFiles(disk, 1, [new("夏.jpg", SalvageKind.Deleted, 60, 4096, When, null, FoundState.Good)]), "")], folder, true);
        Assert.Contains("0 で消されています", Assert.Single(report.Failed).Reason);
        Assert.Equal(0, report.Copied);
    }

    // ---- 形で探す ----

    [Fact]
    public async Task ManyUnreadableFiles_OnAPartitionWithoutAFileTable_AreNotTakenForALostDisk()
    {
        var disk = new FakeDisk { Found = new byte[512], FailsFiles = true }; // フォルダーの一覧も読めない
        var files = Enumerable.Range(1, 12).Select(i => new FoundFile($@"jpg\carved_{i:X}.jpg", SalvageKind.CarvedAll, (ulong)i, 4096, default, null, FoundState.Good)).ToList();
        var report = await new SalvageCopier().CopyAsync([new(new FoundFiles(disk, 3, files), "")], folder, true);
        Assert.Null(report.Stopped);
        Assert.Equal(12, report.Failed.Count);
    }

    [Fact]
    public async Task Carving_FindsPicturesInFreeSpace_EvenWithoutTheFileTable()
    {
        var image = (byte[])fixture.Image.Clone();
        var clean = Fixture();
        using var free = clean.Volume.FreeSpace();
        var (png, jpeg) = (CarverTests.Png(), CarverTests.Jpeg());
        long Place(byte[] file, long from)
        {
            for (var at = from / clean.Volume.ClusterSize * clean.Volume.ClusterSize; ; at += clean.Volume.ClusterSize)
            {
                if (free.PositionOf(at + file.Length - 1) != free.PositionOf(at) + file.Length - 1)
                    continue;
                file.CopyTo(image, Partition.Offset + free.PositionOf(at));
                return free.PositionOf(at);
            }
        }
        var places = new[] { Place(png, free.Length / 2), Place(jpeg, free.Length * 3 / 4) };

        var disk = Fixture(image);
        var search = new CarveSearch(disk, 1, false, new HashSet<long> { places[1] });
        var found = new List<FoundFile>();
        while (!search.IsDone)
            found.AddRange(await search.StepAsync(default));
        Assert.Equal([$@"png\carved_{places[0]:X}.png"], found.Select(f => f.Path)); // 消したファイルとして残っているものは出さない
        await new SalvageCopier().CopyAsync([new(new FoundFiles(disk, 1, found), "")], folder, true);
        Assert.Equal(png, File.ReadAllBytes(Path.Combine(folder, found[0].Path)));
        Assert.Equal(1, (await new SalvageCopier().CopyAsync([new(new FoundFiles(disk, 1, found), "")], folder, true)).Skipped); // 続きから

        // ファイルの一覧（MFT）が壊れて開けない領域でも、全部の場所から見つかる
        var geometry = NtfsGeometry.Parse(image.AsSpan((int)Partition.Offset, 512).ToArray());
        foreach (var cluster in new[] { geometry.MftCluster, geometry.MftMirrorCluster })
            image.AsSpan((int)(Partition.Offset + (cluster * geometry.ClusterSize)), geometry.RecordSize).Clear();
        Assert.Throws<DiskFormatException>(() => Fixture(image));
        var raw = new SliceBlockSource(new MemorySource(image), Partition.Offset, Partition.Length);
        Assert.Equal([png.Length, jpeg.Length], Carver.Scan(raw, 512, 0, at => at).Files.Where(f => places.Contains(f.Offset)).Select(f => (int)f.Length));
    }

    /// <summary>複製の中の NTFS を、Helper を通さずに読む。</summary>
    private sealed class VolumeDisk(NtfsVolume volume) : ISalvageDisk
    {
        private readonly FreeSpaceSource free = volume.FreeSpace();

        public NtfsVolume Volume => volume;

        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct) => Task.FromResult(volume.List(folder));

        public Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct) => throw new NotSupportedException();

        public Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct) => Task.FromResult(volume.ScanMft(from, ct));

        public Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct) => Task.FromResult(Carver.Scan(free, volume.ClusterSize, from, free.PositionOf, ct));

        public Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct)
        {
            if (kind == SalvageKind.CarvedFree)
                return Task.FromResult(new ReadResult(length, default, default, free.ReadExactly((long)value + offset, (int)Math.Min(count, length - offset)), 0));
            var opened = volume.OpenDeleted(new(value));
            var buffer = new byte[(int)Math.Clamp(opened.Size - offset, 0, count)];
            opened.ReadTolerant(offset, buffer, out var bad, ct);
            return Task.FromResult(new ReadResult(opened.Size, opened.CreatedUtc, opened.ModifiedUtc, buffer, bad));
        }
    }

    private sealed class FakeDisk : ISalvageDisk
    {
        public Dictionary<long, NtfsEntry[]> Folders { get; } = [];
        public Dictionary<long, byte[]> Contents { get; } = [];
        public byte[] Found { get; init; } = [];

        /// <summary>ディスクの先頭のほかは読めない。</summary>
        public bool FailsFiles { get; init; }

        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct) =>
            Folders.TryGetValue(folder.Number, out var entries) ? Task.FromResult(new NtfsListing(entries, 0)) : throw new SalvageReadException("壊れています");

        public Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct) =>
            Task.FromResult(Contents.TryGetValue(file.Number, out var bytes) ? new ReadResult(bytes.Length, When, When, bytes, 0) : new ReadResult(3, When, When, [1, 2, 3], 0));

        public Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct) => throw new NotSupportedException();

        public Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct) =>
            FailsFiles && value != 0 ? throw new SalvageReadException("読めません") : Task.FromResult(new ReadResult(Found.Length, When, When, Found, 0));
    }
}
