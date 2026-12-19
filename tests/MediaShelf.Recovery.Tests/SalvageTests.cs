using System.Security.Cryptography;
using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.Recovery.Tests;

/// <summary>残っているファイルの取り出し（R2）：選び方・数え方・写し方。名前はすべて架空。</summary>
public sealed class SalvageTests(DiskFixture fixture) : IClassFixture<DiskFixture>, IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("mediashelf-salvage-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    // ---- 選び方 ----

    [Fact]
    public void Presets_ChooseWhatTheySay()
    {
        var users = SalvageSelection.From(SalvagePreset.UserFolders, [("架空", ["Pictures", "AppData", "OneDrive - 架空の会社"])]);
        Assert.True(users.Includes(@"Users\架空\Pictures\旅行\1.jpg"));
        Assert.True(users.Includes(@"users\架空\OneDrive - 架空の会社\表.xlsx"));
        Assert.False(users.Includes(@"Users\架空\AppData\x.dat"));
        Assert.True(users.MayContain("Users"));
        Assert.False(users.MayContain("Windows"));
        Assert.Null(users.StateOf("Users", true)); // 一部だけ
        Assert.True(users.StateOf(@"Users\架空\Pictures", true));

        var media = SalvageSelection.From(SalvagePreset.MediaOnly, []);
        Assert.True(media.Includes(@"動画\a.mp4"));
        Assert.False(media.Includes(@"動画\メモ.txt"));
        Assert.False(media.Includes(@"Windows\Media\b.wav"));
        Assert.False(media.Includes(@"Program Files (x86)\架空\c.png"));
        Assert.True(media.With(@"動画\メモ.txt", true).Includes(@"動画\メモ.txt")); // 手で選んだファイルは、メディアでなくても

        var all = SalvageSelection.From(SalvagePreset.Everything, []);
        Assert.True(all.Includes(@"Windows\notepad.exe"));
        Assert.False(all.Includes("pagefile.sys"));
        Assert.True(SalvageSelection.None.IsEmpty);
        Assert.False(all.IsEmpty);
    }

    [Fact]
    public void Checks_FollowTheNearestChoice()
    {
        var s = SalvageSelection.None.With(@"写真", true).With(@"写真\2010", false).With(@"写真\2010\夏", true);
        Assert.Null(s.StateOf("写真", true));
        Assert.Null(s.StateOf("", true));
        Assert.Null(s.StateOf(@"写真\2010", true));
        Assert.True(s.StateOf(@"写真\2010\夏", true));
        Assert.False(s.Includes(@"写真\2010\冬.jpg"));
        Assert.True(s.Includes(@"写真\2011\春.jpg"));
        Assert.False(s.Includes(@"写真集\1.jpg")); // 名前の頭が同じだけのもの
        s = s.With("写真", true); // 選び直すと、下の決まりは消える
        Assert.True(s.StateOf("写真", true));
        Assert.True(s.Includes(@"写真\2010\冬.jpg"));
        Assert.True(s.With("写真", false).IsEmpty);
    }

    [Theory]
    [InlineData("ふつう.txt", "ふつう.txt")]
    [InlineData("..", "__")]
    [InlineData("a:b?.txt", "a_b_.txt")]
    [InlineData("終わりの点. ", "終わりの点__")]
    [InlineData("con.txt", "_con.txt")]
    [InlineData("console.txt", "console.txt")]
    public void Names_AreMadeSafe(string name, string expected) => Assert.Equal(expected, SalvageNames.Safe(name));

    // ---- 本物の NTFS から ----

    private SalvagePart Part(ISalvageDisk disk, SalvageSelection? selection = null, string name = "") =>
        new(new SalvageTree(disk, 1).Choose(selection ?? SalvageSelection.From(SalvagePreset.Everything, [])), name);

    private VolumeDisk Fixture(params long[] bad)
    {
        var source = new MemorySource(fixture.Image, 512, bad);
        var partition = Assert.Single(DiskLayout.Read(new MemorySource(fixture.Image)).Partitions);
        return new(NtfsVolume.Open(new SliceBlockSource(source, partition.Offset, partition.Length)));
    }

    private IReadOnlyList<ExpectedItem> Files => [.. fixture.Expected.Where(e => e.Kind == 'F')];

    private void AssertSame(ExpectedItem expected)
    {
        var file = new FileInfo(Path.Combine(folder, expected.Path));
        Assert.True(file.Exists, expected.Path);
        Assert.Equal(expected.Size, file.Length);
        Assert.Equal(expected.ModifiedUtc, file.LastWriteTimeUtc);
        Assert.Equal(expected.CreatedUtc, file.CreationTimeUtc);
        using var stream = file.OpenRead();
        Assert.Equal(expected.Sha256, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }

    [Fact]
    public async Task Copy_MakesTheSameFiles_AndTheSecondTimeSkipsThem()
    {
        var disk = Fixture();
        var count = await new SalvageTree(disk, 1).CountAsync(SalvageSelection.From(SalvagePreset.Everything, []), null, default);
        Assert.True(count.Files >= Files.Count);
        Assert.Equal(0, count.Unread);

        var progress = new List<SalvageProgress>();
        var copier = new SalvageCopier() { ChunkSize = 10_007 }; // 塊の境目をまたぐ
        var first = await copier.CopyAsync([Part(disk)], folder, true, new Sync<SalvageProgress>(progress));
        Assert.True(first.IsComplete, first.Stopped);
        Assert.Empty(first.Failed);
        Assert.Empty(first.Partial);
        Assert.Equal(count.Files, first.Copied);
        Assert.Equal((count.Files, count.Bytes), (progress[^1].Files, progress[^1].Bytes));
        Assert.All(Files, AssertSame);
        Assert.Empty(Leftovers());
        Assert.Contains("取り出したもの", File.ReadAllText(Path.Combine(folder, SalvageCopier.RecordName)));

        File.Delete(Path.Combine(folder, "小さい.txt"));
        var second = await copier.CopyAsync([Part(disk)], folder, true);
        Assert.Equal((1, count.Files - 1), (second.Copied, second.Skipped)); // 続きから
        Assert.All(Files, AssertSame);
        Assert.DoesNotContain(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), f => f.Contains(" (1)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Existing_IsNeverOverwritten()
    {
        File.WriteAllText(Path.Combine(folder, "小さい.txt"), "前からあるもの");
        var disk = Fixture();
        await new SalvageCopier().CopyAsync([Part(disk, SalvageSelection.None.With("小さい.txt", true))], folder, true);
        Assert.Equal("前からあるもの", File.ReadAllText(Path.Combine(folder, "小さい.txt")));
        Assert.True(File.Exists(Path.Combine(folder, "小さい (1).txt")));
    }

    [Fact]
    public async Task BadSectors_LeaveAPartialFile_OrAFailure()
    {
        // 中身の途中が載っている場所を 1 つ壊す（圧縮していない、1 続きのファイル）
        var clean = Fixture();
        var entry = clean.Volume.Find(@"フォルダー\同じ中身.bin")!;
        var content = new byte[entry.Size];
        clean.Volume.Open(entry.Reference).OpenRead().ReadExactly(content);
        var at = fixture.Image.AsSpan().IndexOf(content.AsSpan(8192, 512));
        Assert.True(at > 0);
        var disk = Fixture(at);
        var only = SalvageSelection.None.With(@"フォルダー\同じ中身.bin", true);

        var kept = await new SalvageCopier().CopyAsync([Part(disk, only)], folder, true);
        Assert.Equal(@"フォルダー\同じ中身.bin", Assert.Single(kept.Partial).Path);
        Assert.Empty(kept.Failed);
        var bytes = File.ReadAllBytes(Path.Combine(folder, @"フォルダー\同じ中身.partial.bin"));
        Assert.Equal(content.Length, bytes.Length);
        var lost = Enumerable.Range(0, bytes.Length).Where(i => bytes[i] != content[i]).ToList();
        Assert.All(lost, i => Assert.Equal(0, bytes[i]));
        Assert.InRange(lost[^1] - lost[0], 1, 4096); // 読めない所のまわりだけ
        Assert.False(File.Exists(Path.Combine(folder, @"フォルダー\同じ中身.bin")));

        // 2 回目は、悪い場所を読み直さずに飛ばす
        Assert.Equal(1, (await new SalvageCopier().CopyAsync([Part(disk, only)], folder, true)).Skipped);

        File.Delete(Path.Combine(folder, @"フォルダー\同じ中身.partial.bin"));
        var dropped = await new SalvageCopier().CopyAsync([Part(disk, only)], folder, false);
        Assert.Contains("読めない所", Assert.Single(dropped.Failed).Reason);
        Assert.Equal([SalvageCopier.RecordName], Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
    }

    // ---- 途中で止まる ----

    [Fact]
    public async Task Cancel_KeepsFinishedFiles_AndLeavesNoHalfFiles()
    {
        using var stop = new CancellationTokenSource();
        var disk = Fixture();
        var copied = 0;
        var copier = new SalvageCopier() { AfterFileCopied = _ => { if (++copied == 5) stop.Cancel(); } };
        var report = await copier.CopyAsync([Part(disk)], folder, true, null, stop.Token);
        Assert.True(report.Cancelled);
        Assert.Equal(5, report.Copied);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task LostDisk_StopsInsteadOfFailingEveryFile()
    {
        var disk = Fixture();
        var report = await new SalvageCopier() { AfterFileCopied = _ => disk.Lost = "ディスクが見つかりません" }.CopyAsync([Part(disk)], folder, true);
        Assert.Contains("続きから", report.Stopped);
        Assert.Equal(1, report.Copied);
        Assert.Equal(5, report.Failed.Count); // 5 件続けて読めなければ、ディスクを確かめる
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task DamagedOutput_IsNotGivenItsName()
    {
        var disk = Fixture();
        var copier = new SalvageCopier() { AfterFileCopied = temp => File.WriteAllText(temp, "壊れた") };
        var report = await copier.CopyAsync([Part(disk, SalvageSelection.None.With("小さい.txt", true))], folder, true);
        Assert.Contains("中身が違いました", Assert.Single(report.Failed).Reason);
        Assert.False(File.Exists(Path.Combine(folder, "小さい.txt")));
        Assert.Empty(Leftovers());
    }

    // ---- 作った木（Windows にはない形） ----

    [Fact]
    public async Task StrangeTrees_EndAndStayInsideTheFolder()
    {
        var disk = new FakeDisk
        {
            [5] = [Dir("輪", 100), Dir("読めない", 101), File_("..", 200), File_("A.txt", 201), File_("a.txt", 202), Dir("..", 103)],
            [100] = [Dir("上へ戻る", 100), File_("中.txt", 203)],
            [103] = [File_("外.txt", 204)],
        };
        var inner = Path.Combine(folder, "中");
        var report = await new SalvageCopier().CopyAsync([Part(disk, name: "1 番目")], inner, true);

        Assert.True(report.IsComplete);
        Assert.Equal("1 番目\\読めない", Assert.Single(report.Failed).Path);
        Assert.Equal(5, report.Copied);
        Assert.Equal([inner], Directory.EnumerateFileSystemEntries(folder)); // 外には何も作らない
        Assert.Equal(["A.txt", "__", "a (1).txt", "中.txt", "外.txt"], // 「..」のファイルは「__」、フォルダーは「___」
            Directory.EnumerateFiles(Path.Combine(inner, "1 番目"), "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.True(File.Exists(Path.Combine(inner, "1 番目", "___", "外.txt")));
        var again = await new SalvageCopier().CopyAsync([Part(disk, name: "1 番目")], inner, true);
        Assert.Equal((0, 5), (again.Copied, again.Skipped)); // 直した名前でも、続きからできる
    }

    [Fact]
    public async Task Users_AreFoundForThePreset()
    {
        var disk = new FakeDisk
        {
            [5] = [Dir("Users", 100), Dir("Windows", 101)],
            [100] = [Dir("架空", 110), Dir("壊れた", 111)],
            [110] = [Dir("Pictures", 120), Dir("AppData", 121)],
            [120] = [File_("1.jpg", 200)],
            [121] = [File_("x.dat", 201)],
        };
        var tree = new SalvageTree(disk, 1);
        var selection = SalvageSelection.From(SalvagePreset.UserFolders, await tree.UsersAsync(default));
        Assert.Equal(1, (await tree.CountAsync(selection, null, default)).Files);
        var reads = disk.Lists;
        await tree.CountAsync(selection, null, default);
        Assert.Equal(reads, disk.Lists); // 2 回目はディスクを読まない
    }

    private IEnumerable<string> Leftovers() => Directory.EnumerateFiles(folder, "*" + SalvageCopier.PartialSuffix, SearchOption.AllDirectories);

    private static readonly DateTime When = new(2010, 5, 1, 0, 0, 0, DateTimeKind.Utc);

    private static NtfsEntry Dir(string name, ulong number) => new(name, new(number), true, 0, When, When, 0, 0);

    private static NtfsEntry File_(string name, ulong number) => new(name, new(number), false, 3, When, When, 0, 0);

    private sealed class Sync<T>(List<T> all) : IProgress<T>
    {
        public void Report(T value) => all.Add(value);
    }

    /// <summary>複製の中の NTFS を、Helper を通さずに読む。Lost を入れると、そのあとは何も読めない。</summary>
    private sealed class VolumeDisk(NtfsVolume volume) : ISalvageDisk
    {
        public NtfsVolume Volume => volume;
        public string? Lost { get; set; }

        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct) =>
            Lost is { } why ? throw new SalvageReadException(why) : Task.FromResult(volume.List(folder));

        public Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct)
        {
            if (Lost is { } why)
                throw new SalvageReadException(why);
            var opened = volume.Open(file);
            var buffer = new byte[(int)Math.Clamp(opened.Size - offset, 0, count)];
            opened.ReadTolerant(offset, buffer, out var bad, ct);
            return Task.FromResult(new ReadResult(opened.Size, opened.CreatedUtc, opened.ModifiedUtc, buffer, bad));
        }

        public Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct) => throw new NotSupportedException();

        public Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class FakeDisk : Dictionary<ulong, NtfsEntry[]>, ISalvageDisk
    {
        public int Lists { get; private set; }

        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct)
        {
            Lists++;
            return Task.FromException<NtfsListing>(new SalvageReadException("壊れています")) is var failed && TryGetValue((ulong)folder.Number, out var entries)
                ? Task.FromResult(new NtfsListing(entries, 0)) : failed;
        }

        public Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct) =>
            Task.FromResult(new ReadResult(3, When, When, [1, 2, 3], 0));

        public Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct) => throw new NotSupportedException();

        public Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct) => throw new NotSupportedException();

        public Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct) => throw new NotSupportedException();
    }
}
