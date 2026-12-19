using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Platform;
using MediaShelf.Recovery;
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

    /// <summary>Windows の確認を断ったことにする。</summary>
    public bool Denied { get; set; }

    /// <summary>Helper の側で書き出し先を断る理由。</summary>
    public string? Refused { get; set; }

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

    /// <summary>画面の形を作る。layout が files なら「取り出す」の中、opened なら開いたところ、それ以外は選んだところ。</summary>
    public static async Task ShowAsync(RecoveryViewModel recovery, string? layout)
    {
        await recovery.RefreshAsync();
        recovery.SelectDisk(new RecoverySample().ListDisks()[2]);
        if (layout is not ("files" or "opened"))
            return;
        await recovery.OpenPendingAsync();
        if (layout == "opened")
            return;
        await recovery.OpenCardAsync(recovery.Cards.First(c => c.IsUsable));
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

        public Task<OpenedSource> OpenAsync(string source, CancellationToken ct) => Task.FromResult(new OpenedSource(1, 466 * Gb, PartitionTable.Mbr, owner.OnlyManagement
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

        public ISalvageDisk DiskOf(int source) => new Disk();

        public Task<string?> RefuseDestinationAsync(string source, string folder, CancellationToken ct) => Task.FromResult(owner.Refused);

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Disk : ISalvageDisk
    {
        private static readonly DateTime When = new(2016, 3, 2, 12, 14, 0, DateTimeKind.Utc);

        public Task<NtfsListing> ListAsync(int partition, NtfsReference folder, CancellationToken ct) => Task.FromResult(new NtfsListing(partition == 1 ? [] : folder.Number switch
        {
            5 => [Folder("Program Files", 60), Folder("Users", 50), Folder("Windows", 61), File("pagefile.sys", 900, 8 * Gb)],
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
            Task.FromResult(new ReadResult(3, When, When, offset == 0 ? [1, 2, 3] : [], 0));

        private static NtfsEntry Folder(string name, ulong number) => new(name, new(number), true, 0, When, When, 0x10, 0);

        private static NtfsEntry File(string name, ulong number, long size) => new(name, new(number), false, size, When, When, 0, 0);
    }
}
