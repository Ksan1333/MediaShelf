using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Platform;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Cloning;
using MediaShelf.Recovery.Ntfs;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.App.Diagnostics;

/// <summary>データの救出の見本（--render-snapshot とテスト）。ディスク・フォルダー・ファイルの名前はすべて架空で、本物のディスクは読まない。</summary>
internal sealed class RecoverySample : IRecoveryGateway
{
    private const long Gb = 1L << 30, Mb = 1L << 20;

    /// <summary>書き出し先のフォルダーがあることにする物理ディスク。</summary>
    public IReadOnlyList<int> DestinationDisks { get; set; } = [1];

    /// <summary>起動した回数（管理者かどうか）と、閉じた回数。</summary>
    public List<bool> Started { get; } = [];
    public int Closed { get; private set; }

    /// <summary>Windows の管理用の領域しかないディスクにする。</summary>
    public bool OnlyManagement { get; set; }

    /// <summary>形で探すのを、途中で待たせる（途中の形を描くため）。</summary>
    public bool StopsCarving { get; set; }

    /// <summary>Windows の確認を断ったことにする。</summary>
    public bool Denied { get; set; }

    /// <summary>Helper の側で書き出し先を断る理由。</summary>
    public string? Refused { get; set; }

    /// <summary>複製で読む、ディスクの生の中身（置かなければ、複製は始められない）。</summary>
    public IBlockSource? Raw { get; set; }

    public IReadOnlyList<PhysicalDisk> ListDisks() =>
    [
        new(0, "架空の SSD 1TB", "NVMe", 1000 * Gb, 512, true, true, [@"C:\"]),
        new(1, "架空の外付け HDD", "USB", 4000 * Gb, 512, false, false, [@"E:\"]),
        new(2, "架空の古い PC のディスク", "USB", 466 * Gb, 512, false, false, []),
    ];

    public IReadOnlyList<int> DisksOf(string folder) => DestinationDisks;

    public long? Free { get; set; } = 1800 * Gb;

    public long? FreeSpace(string folder) => Free;

    public Task<IRecoverySession> StartAsync(bool asAdministrator, CancellationToken ct)
    {
        Started.Add(asAdministrator);
        if (Denied)
            throw new RecoveryHelperException("管理者の許可が出なかったので、ディスクを開けません");
        return Task.FromResult<IRecoverySession>(new Session(this));
    }

    /// <summary>画面の形を作る。layout が files・recycle・deleted・carved・carving（途中）なら各カードの中、opened なら開いたところ、cloning なら複製の途中、それ以外は選んだところ。</summary>
    public static async Task ShowAsync(RecoveryViewModel recovery, string? layout)
    {
        await recovery.RefreshAsync();
        recovery.SelectDisk(new RecoverySample().ListDisks()[2]);
        if (layout is not ("files" or "opened" or "cloning" or "recycle" or "deleted" or "carved" or "carving"))
            return;
        await recovery.OpenPendingAsync();
        if (layout == "cloning")
        {
            var map = new CloneMap(466 * Gb);
            map.Set(0, 298 * Gb, CloneState.Done);
            map.Set(160 * Gb, 2 * Mb, CloneState.Skipped);
            map.Set(241 * Gb, 3 * Mb, CloneState.Skipped);
            map.Set(40 * Gb, 4096, CloneState.Bad);
            recovery.PoseClone(map, @"E:\救出\架空の古い PC のディスク.img");
        }
        if (layout is "opened" or "cloning")
            return;
        var step = layout switch { "recycle" => RecoveryStep.Recycle, "deleted" => RecoveryStep.Deleted, "files" => RecoveryStep.Files, _ => RecoveryStep.Carved };
        await recovery.OpenCardAsync(recovery.Cards.First(c => c.Step == step));
        if (recovery.Found is { } found)
        {
            if (layout == "carving")
            {
                _ = found.SearchAsync();
                await Task.Delay(400);
                return;
            }
            if (step == RecoveryStep.Carved)
                await found.SearchAsync();
            found.CheckShown();
            found.Toggle(found.Rows[^1]);
            found.SelectedRow = found.Rows.FirstOrDefault(r => r.Name.EndsWith(".jpg", StringComparison.Ordinal));
            await found.Previewing;
            await recovery.SetDestinationAsync(@"E:\");
            await recovery.Counting;
            return;
        }
        foreach (var name in new[] { "Users", "架空の利用者" })
            await recovery.OpenRowAsync(recovery.Rows.First(r => r.Name == name));
        recovery.Toggle(recovery.Rows.First(r => r.Name == "架空の旅行.mp4"));
        await recovery.OpenRowAsync(recovery.Rows.First(r => r.Name == "Pictures"));
        recovery.Toggle(recovery.Rows.First(r => r.Name == "2010"));
        recovery.GoUp();
        await recovery.SetDestinationAsync(@"E:\");
        await recovery.Counting;
    }

    private sealed class Session(RecoverySample owner) : IRecoverySession
    {
        public bool IsOpen { get; private set; } = true;

        public Task<OpenedSource> OpenAsync(string source, CancellationToken ct) => Task.FromResult(new OpenedSource(1, owner.Raw?.Length ?? 466 * Gb, PartitionTable.Mbr, owner.OnlyManagement
            ? [new(1, 1 * Mb, 16 * Mb, "Microsoft reserved partition", FileSystemKind.Unknown, "", "NTFS ではないため、中を読めません", IsManagement: true)] :
        [
            new(1, 1 * Mb, 100 * Mb, "", FileSystemKind.Ntfs, "システムで予約済み", null),
            new(2, 101 * Mb, 465 * Gb, "", FileSystemKind.Ntfs, "OS", null),
            new(4, 1 * Mb, 16 * Mb, "Microsoft reserved partition", FileSystemKind.Unknown, "", "NTFS ではないため、中を読めません", IsManagement: true),
            new(3, 466 * Gb, 500 * Mb, "", FileSystemKind.Fat, "", "NTFS ではないため、中を読めません"),
        ]));

        public Task CloseAsync(int source)
        {
            owner.Closed++;
            return Task.CompletedTask;
        }

        public ISalvageDisk DiskOf(int source) => new Disk(owner);

        public IBlockSource RawOf(OpenedSource source) => owner.Raw ?? throw new NotSupportedException();

        public Task<string?> RefuseDestinationAsync(string source, string folder, CancellationToken ct) => Task.FromResult(owner.Refused);

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Disk(RecoverySample owner) : ISalvageDisk
    {
        private static readonly DateTime When = new(2016, 3, 2, 12, 14, 0, DateTimeKind.Utc);

        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct) => Task.FromResult(new NtfsListing(partition == 1 ? [] : folder.Number switch
        {
            5 => [Folder("$Recycle.Bin", 40), Folder("Program Files", 60), Folder("Users", 50), Folder("Windows", 61), File("pagefile.sys", 900, 8 * Gb)],
            40 => [Folder("S-1-5-21-1000", 41), Folder("S-1-5-21-1001", 42)],
            41 =>
            [
                File("$IAAAAA1.jpg", 201, 200), File("$RAAAAA1.jpg", 211, 4 * Mb), File("$IBBBBB2.mp4", 202, 200), File("$RBBBBB2.mp4", 212, 640 * Mb),
                File("$ICCCCC3", 203, 200), Folder("$RCCCCC3", 43),
            ],
            42 => [File("$RDDDDD4.zip", 214, 90 * Mb)],
            43 => [File("架空の一枚目.jpg", 215, 3 * Mb), File("架空の二枚目.jpg", 216, 3 * Mb)],
            50 => [Folder("Public", 51), Folder("架空の利用者", 52)],
            52 =>
            [
                Folder("AppData", 70), Folder("Desktop", 71), Folder("Documents", 72), Folder("Downloads", 73), Folder("Links", 74), Folder("Pictures", 75), Folder("Videos", 76),
                new("スタート メニュー", new(77), true, 0, When, When, 0x400, 0xA000_0003),
                File("架空のメモ.txt", 101, 4096), File("架空の写真集.zip", 102, 312 * Mb), File("架空の旅行.mp4", 103, 820 * Mb),
            ],
            70 => [File("設定.dat", 110, 20 * Mb)],
            71 => [File("架空の覚え書き.txt", 111, 2048)],
            72 => [File("架空の報告.pdf", 112, 3 * Mb)],
            73 => [File("架空の書庫.zip", 113, 900 * Mb)],
            75 => [Folder("2010", 80), Folder("2011", 81)],
            76 => [File("架空の運動会.mp4", 114, 2 * Gb)],
            80 => [File("夏.jpg", 115, 4 * Mb)],
            81 => [File("春.jpg", 116, 5 * Mb), File("秋.jpg", 117, 5 * Mb)],
            _ => [],
        }, 0));

        public Task<ReadResult> ReadAsync(int partition, NtfsReference file, long offset, int count, CancellationToken ct) =>
            Task.FromResult(file.Number is >= 201 and <= 203
                ? Whole(Info(file.Number switch { 201 => @"C:\Users\架空の利用者\Pictures\架空の海.jpg", 202 => @"C:\Users\架空の利用者\Videos\架空の花火.mp4", _ => @"C:\Users\架空の利用者\Pictures\2009" }, file.Number), offset)
                : file.Number == 211 ? Whole(Picture.Value, offset) : new ReadResult(3, When, When, offset == 0 ? [1, 2, 3] : [], 0));

        public Task<MftChunk> ScanMftAsync(int partition, long from, CancellationToken ct)
        {
            const ulong Root = 5;
            static MftFile Gone(ulong number, ulong parent, string name, long size, FoundState state, int days) => new(number, parent, name, size, When.AddDays(-days), state, (long)number << 20, null);
            return Task.FromResult(partition == 1 ? new MftChunk(0, 0, [], []) : new(90_000, 90_000,
                [new(80, 0, true, 81, "2010"), new(81, 0, true, Root, "架空の写真"), new(82, 0, false, Root, "架空の録画")],
                [
                    Gone(301, 80, "架空の夏.jpg", 4 * Mb, FoundState.Good, 1), Gone(302, 80, "架空の秋.jpg", 3 * Mb, FoundState.Partial, 2), Gone(303, 82, "架空の運動会.mp4", 900 * Mb, FoundState.Good, 3),
                    Gone(304, 82, "架空の発表会.mp4", 700 * Mb, FoundState.Lost, 4), Gone(305, 999, "架空の報告.pdf", 2 * Mb, FoundState.Good, 5), Gone(306, Root, "架空の書庫.zip", 60 * Mb, FoundState.Good, 6),
                ]));
        }

        public async Task<CarveChunk> CarveAsync(int partition, bool all, long from, CancellationToken ct)
        {
            if (partition != 2)
                return new(1, 1, []);
            await Task.Delay(owner.StopsCarving && from > 0 ? Timeout.Infinite : 50, ct);
            var at = from == 0 ? 1 : from + (40 * Gb);
            return new(Math.Min(at, 200 * Gb), 200 * Gb, from != 0 ? [] :
            [
                new(0, 0x1A2B3000, 3 * Mb, "jpg", FoundState.Good), new(1, 0x2C40000, 5 * Mb, "png", FoundState.Good), new(2, 0x5E7F2000, 420 * Mb, "mp4", FoundState.Good), new(3, 0x7A110000, 2 * Mb, "jpg", FoundState.Partial),
            ]);
        }

        public Task<ReadResult> ReadFoundAsync(int partition, SalvageKind kind, ulong value, long length, long offset, int count, CancellationToken ct) => Task.FromResult(Whole(Picture.Value, offset));

        private static ReadResult Whole(byte[] bytes, long offset) => new(bytes.Length, When, When, offset == 0 ? bytes : [], 0);

        /// <summary>ごみ箱の情報（<c>$I…</c>）。</summary>
        private static byte[] Info(string path, long order)
        {
            using var memory = new System.IO.MemoryStream();
            using var writer = new System.IO.BinaryWriter(memory);
            writer.Write(2L);
            writer.Write(order == 203 ? 6 * Mb : 1L);
            writer.Write(When.AddDays(201 - order).ToFileTimeUtc());
            writer.Write(path.Length + 1);
            writer.Write(System.Text.Encoding.Unicode.GetBytes(path + "\0"));
            return memory.ToArray();
        }

        /// <summary>その場で描いた、架空の写真。</summary>
        private static readonly Lazy<byte[]> Picture = new(() =>
        {
            using var bitmap = new SkiaSharp.SKBitmap(640, 480);
            using (var canvas = new SkiaSharp.SKCanvas(bitmap))
            using (var paint = new SkiaSharp.SKPaint { Color = new(0xFF, 0xD5, 0x80) })
            {
                canvas.Clear(new(0x3A, 0x78, 0xB5));
                canvas.DrawCircle(470, 130, 60, paint);
                paint.Color = new(0x2E, 0x5E, 0x3A);
                canvas.DrawRect(0, 330, 640, 150, paint);
            }
            using var image = SkiaSharp.SKImage.FromBitmap(bitmap);
            return image.Encode(SkiaSharp.SKEncodedImageFormat.Jpeg, 85).ToArray();
        });

        private static NtfsEntry Folder(string name, ulong number) => new(name, new(number), true, 0, When, When, 0x10, 0);

        private static NtfsEntry File(string name, ulong number, long size) => new(name, new(number), false, size, When, When, 0, 0);
    }
}
