using System.IO;
using System.IO.Compression;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Recovery;
using MediaShelf.Recovery.Cloning;
using MediaShelf.Recovery.Salvage;

namespace MediaShelf.Tests;

/// <summary>データの救出の画面（案 B）。ディスクは架空のもの（<see cref="RecoverySample"/>）と、複製（.img）。本物のディスクは読まない。</summary>
[Collection(ViewCollection.Name)]
public sealed class RecoveryPageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("mediashelf-recovery-page-").FullName;
    private readonly List<string> _said = [];
    private readonly List<StatusActivity> _ended = [];
    private string? _inbox;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RecoveryViewModel Page(IRecoveryGateway gateway) => new(gateway, new RecoveryHost(new Dialogs(), (text, cancel) => new StatusActivity(text) { Cancel = cancel },
        _ended.Add, _said.Add, _ => { }, path => { _inbox = path; return Task.CompletedTask; }));

    private static Task OnUi(Func<Task> body)
    {
        UiThread.Run(async () =>
        {
            await Task.Yield();
            await body();
        });
        return Task.CompletedTask;
    }

    [Fact]
    public Task Choosing_DoesNotStartTheHelper_UntilOpened() => OnUi(async () =>
    {
        var disks = new RecoverySample();
        var page = Page(disks);
        await page.RefreshAsync();
        page.SelectDisk(disks.ListDisks()[0]);
        Assert.False(page.IsPending); // Windows のディスクは選べない
        Assert.Contains("Windows が入っている", Assert.Single(_said));

        page.SelectDisk(disks.ListDisks()[2]);
        Assert.True(page.IsPending);
        Assert.Empty(disks.Started); // 矢印キーで行を動かしただけでは、管理者の確認を出さない
        Assert.All(page.Cards, c => Assert.False(c.IsUsable));

        await page.OpenPendingAsync();
        Assert.Equal([true], disks.Started);
        Assert.Equal(["複製する", "取り出す", "ごみ箱", "消したファイル", "形で探す"], page.Cards.Where(c => c.IsUsable).Select(c => c.Title));
        Assert.Contains("パーティション 3", page.Message);

        page.SelectDisk(disks.ListDisks()[1]); // ほかを見て、戻る
        Assert.True(page.IsPending);
        page.SelectDisk(disks.ListDisks()[2]);
        Assert.Contains("パーティション 3", page.Message);
        Assert.Equal([true], disks.Started);

        await page.CloseDiskCommand.ExecuteAsync(null);
        Assert.False(page.IsOpened);
        Assert.Equal(1, disks.Closed);
        Assert.Contains("取り外せます", _said[^1]);
    });

    [Fact]
    public Task Denied_CanBeTriedAgain_AndClosingNamesTheOpenDisk() => OnUi(async () =>
    {
        var disks = new RecoverySample { Denied = true };
        var page = Page(disks);
        await page.RefreshAsync();
        page.SelectDisk(disks.ListDisks()[2]);
        await page.OpenPendingAsync();
        Assert.Contains("許可が出なかった", page.Message);
        Assert.True(page.IsPending); // 「このディスクを開く」が残る

        disks.Denied = false;
        await page.OpenPendingAsync();
        Assert.True(page.IsOpened);

        page.SelectDisk(disks.ListDisks()[1]); // ほかのディスクを見ている間に閉じる
        await page.CloseDiskCommand.ExecuteAsync(null);
        Assert.Equal("「架空の古い PC のディスク」を閉じました。取り外せます", _said[^1]);
        Assert.False(page.IsPending);
    });

    /// <summary>2026-12-19 実機: Windows の予約の領域が「読めません」と出て、失敗したように見えた。</summary>
    [Fact]
    public Task ManagementPartitions_AreNotReportedAsUnreadable() => OnUi(async () =>
    {
        var page = Page(new RecoverySample());
        await RecoverySample.ShowAsync(page, "opened");
        Assert.DoesNotContain("reserved", page.Message);
        Assert.Contains("パーティション 3", page.Message); // ほかの読めない領域は知らせる

        var empty = Page(new RecoverySample { OnlyManagement = true });
        await RecoverySample.ShowAsync(empty, "opened");
        Assert.Contains("管理用の領域だけ", empty.Message);
        Assert.Equal(["複製する", "形で探す"], empty.Cards.Where(c => c.IsUsable).Select(c => c.Title)); // 一覧が読めなくても、ディスク全体から探せる
    });

    [Fact]
    public Task RecycleBin_IsListedWithTheOriginalNames_AndCounted() => OnUi(async () =>
    {
        var page = Page(new RecoverySample());
        await RecoverySample.ShowAsync(page, "recycle");
        var found = page.Found!;
        Assert.True(page.ShowFound);
        Assert.Equal("ごみ箱", page.StepTitle);
        Assert.Equal(["架空の海.jpg", "架空の花火.mp4", "2009", "$RDDDDD4.zip"], found.Rows.Select(r => r.Name)); // 消した日時の新しい順
        Assert.Equal("元の場所が不明", found.Rows[^1].Folder);
        Assert.NotNull(found.Preview);
        Assert.Equal("4 件・650.0 MB", page.SelectionText); // フォルダーは中の 2 件で数える。最後の 1 つは外してある
        Assert.True(page.CanExport);

        page.GoUp();
        Assert.True(page.ShowCards);
        await page.OpenCardAsync(page.Cards.First(c => c.Step == RecoveryStep.Files)); // 下の欄は、作業ごとの数に替わる
        await page.Counting;
        Assert.StartsWith("7 件・", page.SelectionText);
        await page.OpenCardAsync(page.Cards.First(c => c.Step == RecoveryStep.Recycle));
        await page.Counting;
        Assert.Equal("4 件・650.0 MB", page.SelectionText);
        Assert.Same(found, page.Found); // 見つけたものは、ディスクを閉じるまで残る
    });

    [Fact]
    public Task DeletedFiles_AreFilteredSortedAndChosen() => OnUi(async () =>
    {
        var page = Page(new RecoverySample());
        await RecoverySample.ShowAsync(page, "deleted");
        var found = page.Found!;
        Assert.Equal(5, found.Rows.Count);
        Assert.Contains("中身のない 1 件", found.SummaryText);
        Assert.Equal(@"架空の写真\2010", found.Rows[0].Folder);
        Assert.Equal(("良い", "一部上書き"), (found.Rows[0].StateText, found.Rows[1].StateText));
        Assert.Equal("元のフォルダーが不明", found.Rows.Single(r => r.Name == "架空の報告.pdf").Folder);

        found.ShowsLost = true;
        await found.RefreshAsync();
        var lost = found.Rows.Single(r => r.Name == "架空の発表会.mp4");
        found.Toggle(lost);
        Assert.False(lost.IsChecked); // 中身のないものは選べない

        found.ClearChecks();
        Assert.Equal("取り出すものを選んでください", page.ExportHint);
        found.Kind = "画像";
        await found.RefreshAsync();
        Assert.Equal(["架空の夏.jpg", "架空の秋.jpg"], found.Rows.Select(r => r.Name));
        await found.SortByAsync(RecoveryFoundSort.Size);
        await found.SortByAsync(RecoveryFoundSort.Size);
        Assert.Equal(["架空の秋.jpg", "架空の夏.jpg"], found.Rows.Select(r => r.Name));
        found.CheckShown(); // 絞り込んだ分だけ
        await page.Counting;
        Assert.Equal("2 件・7.0 MB", page.SelectionText);
        found.SearchText = "2010";
        await found.RefreshAsync();
        Assert.Equal(2, found.Rows.Count); // 場所の文字でも絞れる
    });

    [Fact]
    public Task Carving_WaitsForTheButton_AndCanBeStoppedAndContinued() => OnUi(async () =>
    {
        var page = Page(new RecoverySample());
        await RecoverySample.ShowAsync(page, "opened");
        await page.OpenCardAsync(page.Cards.First(c => c.Step == RecoveryStep.Carved));
        var found = page.Found!;
        Assert.Equal(("調べる", false), (found.StartLabel, found.IsSearching));
        var searching = found.SearchAsync();
        while (!found.ProgressText.Contains("4 件"))
            await Task.Delay(10);
        Assert.Equal("中止", found.StartLabel);
        Assert.Contains("調べている間", page.ExportHint);
        found.StartOrStopCommand.Execute(null);
        await searching;
        Assert.Equal("続きから調べる", found.StartLabel);
        Assert.Contains("途中でやめました", found.Message);
        Assert.Equal(4, found.Rows.Count); // 見つかった分は残る
        Assert.Equal(("carved_1A2B3000.jpg", "途中まで"), (found.Rows[0].Name, found.Rows[3].StateText));

        await found.SearchAsync();
        Assert.Equal("もう一度調べる", found.StartLabel);
        Assert.Equal(4, found.Rows.Count); // 続きからなので、同じものは増えない
        Assert.Equal(2, _ended.Count);
    });

    /// <summary>通し: 本物の Helper で、複製の中の消したファイルを見つけて書き出す。</summary>
    [Fact]
    public Task DeletedFile_InAnImage_IsFoundAndWritten() => OnUi(async () =>
    {
        var image = Path.Combine(_root, "架空のディスク.img");
        using (var zip = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs-live.zip")))
            zip.GetEntry("disk.img")!.ExtractToFile(image);
        File.WriteAllBytes(image, MediaShelf.Recovery.Tests.DeletedFixture.Fill(File.ReadAllBytes(image)));
        var output = Directory.CreateDirectory(Path.Combine(_root, "出力")).FullName;
        var page = Page(new RecoveryGateway(Path.Combine(AppContext.BaseDirectory, "MediaShelf.Recovery.Helper.exe")));
        try
        {
            await page.OpenImageAsync(image);
            await page.OpenCardAsync(page.Cards.First(c => c.Step == RecoveryStep.Deleted));
            var found = page.Found!;
            var row = found.Rows.Single(r => r.Name == "消した.bin");
            Assert.Equal("良い", row.StateText);
            found.Toggle(row);
            await page.Counting;
            await page.SetDestinationAsync(output);
            await page.ExportAsync();
            Assert.False(page.HasProblems, page.ResultText);
            Assert.Equal(MediaShelf.Recovery.Tests.DeletedFixture.Content, File.ReadAllBytes(Path.Combine(page.Destination!, "消したファイル", "消した.bin")));

            page.BackToCards();
            await page.OpenCardAsync(page.Cards.First(c => c.Step == RecoveryStep.Carved));
            await page.Found!.SearchAsync();
            Assert.Equal("もう一度調べる", page.Found.StartLabel); // 空いている場所を最後まで読めた
            page.BackToCards();
            await page.OpenCardAsync(page.Cards.First(c => c.Step == RecoveryStep.Recycle));
            Assert.Equal("ごみ箱は空です", page.Found.Message);
        }
        finally
        {
            await page.EndSessionsAsync();
        }
        for (var i = 0; i < 100 && !CanWrite(image); i++)
            await Task.Delay(50);
    });

    [Fact]
    public Task Files_AreChosenByPresetAndChecks() => OnUi(async () =>
    {
        var page = Page(new RecoverySample());
        await RecoverySample.ShowAsync(page, "files");
        Assert.Equal("7 件・3.7 GB", page.SelectionText);
        Assert.Equal("ユーザーのフォルダー", page.Presets.Single(p => p.IsSelected).Label);
        bool? Check(string name) => page.Rows.Single(r => r.Name == name).IsChecked;
        Assert.Equal((true, false, null, true), (Check("Desktop"), Check("AppData"), Check("Pictures"), Check("架空の旅行.mp4")));
        Assert.False(page.Rows.Single(r => r.Name == "スタート メニュー").CanCheck); // ほかの場所を指すもの
        Assert.True(page.CanExport);

        page.Toggle(page.Rows.Single(r => r.Name == "Pictures")); // 一部 → 全部 → なし
        Assert.True(Check("Pictures"));
        page.Toggle(page.Rows.Single(r => r.Name == "Pictures"));
        Assert.False(Check("Pictures"));
        Assert.False(page.CanExport); // 数え直している間は押せない
        await page.Counting;
        Assert.Equal("5 件・3.7 GB", page.SelectionText);

        await page.ChoosePresetCommand.ExecuteAsync(page.Presets.Single(p => p.Label == "全部"));
        await page.Counting;
        Assert.True(Check("AppData"));
        page.GoUp();
        page.GoUp();
        Assert.True(page.ShowFiles);
        page.GoUp();
        Assert.True(page.ShowCards); // いちばん上の上は、カード
    });

    [Fact]
    public Task Destination_OnTheSameDiskOrWithoutSpace_IsRefused() => OnUi(async () =>
    {
        var disks = new RecoverySample();
        var page = Page(disks);
        await RecoverySample.ShowAsync(page, "files");

        disks.DestinationDisks = [2];
        await page.SetDestinationAsync(@"F:\");
        Assert.Contains("同じディスクには書き出せません", _said[^1]);
        Assert.StartsWith(@"E:\救出\架空の古い PC のディスク_", page.Destination); // 前に選んだ所のまま

        (disks.DestinationDisks, disks.Free) = ([1], 1L << 30);
        await page.SetDestinationAsync(@"E:\");
        Assert.Contains("足りません", page.ExportHint);

        (disks.Free, disks.Refused) = (1L << 40, "救出するディスクと同じディスクです");
        await page.SetDestinationAsync(_root);
        await page.ExportAsync();
        Assert.Equal("救出するディスクと同じディスクです", _said[^1]); // 始める前に、読む側でも確かめる
        Assert.Null(page.Destination);
        Assert.Empty(Directory.GetFileSystemEntries(_root));
        Assert.False(page.IsExporting);
        Assert.Single(_ended);
    });

    [Fact]
    public void Destination_ContinuesInTheEarlierFolder()
    {
        var now = new DateTime(2026, 12, 19);
        Assert.Equal(Path.Combine(_root, "救出", "架空_20261219"), RecoveryViewModel.DestinationIn(_root, "架空", now));
        var before = Directory.CreateDirectory(Path.Combine(_root, "救出", "架空_20261210")).FullName;
        Directory.CreateDirectory(Path.Combine(_root, "救出", "架空_のメモです。"));
        Assert.Equal(before, RecoveryViewModel.DestinationIn(_root, "架空", now));
        File.WriteAllText(Path.Combine(before, "救出の記録.txt"), "");
        Assert.Equal(before, RecoveryViewModel.DestinationIn(before, "架空", now)); // 前の書き出し先そのものを選んだ
    }

    /// <summary>通し: 本物の Helper を、アプリと同じ起動のしかた（複製なので、ふつうの権限）で動かして読み、この側で書き出す。</summary>
    [Fact]
    public Task Image_IsReadByTheHelper_AndWrittenByTheApp() => OnUi(async () =>
    {
        var image = Path.Combine(_root, "架空のディスク.img");
        using (var zip = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs-live.zip")))
            zip.GetEntry("disk.img")!.ExtractToFile(image);
        var before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(image)));
        var output = Directory.CreateDirectory(Path.Combine(_root, "出力")).FullName;
        var page = Page(new RecoveryGateway(Path.Combine(AppContext.BaseDirectory, "MediaShelf.Recovery.Helper.exe")));
        try
        {
            await page.OpenImageAsync(image);
            Assert.Equal("", page.Message);
            await page.OpenCardAsync(page.Cards.First(c => c.IsUsable));
            Assert.Equal("メディアだけ", page.Presets.Single(p => p.IsSelected).Label); // Users のないディスク
            await page.ChoosePresetAsync(SalvagePreset.Everything);
            page.Toggle(page.Rows.Single(r => r.Name == "フォルダー"));
            await page.Counting;
            await page.SetDestinationAsync(output);
            Assert.Equal("", page.ExportHint);
            await page.ExportAsync();

            Assert.StartsWith(page.SelectionText, page.ResultText); // 数えた分を、全部取り出した
            Assert.False(page.HasProblems);
            Assert.Equal(300, Directory.GetFiles(Path.Combine(page.Destination!, "たくさん")).Length);
            Assert.Equal(15_729_417, new FileInfo(Path.Combine(page.Destination!, "ばらばら.bin")).Length);
            Assert.False(Directory.Exists(Path.Combine(page.Destination!, "フォルダー")));
            await page.OpenInInboxCommand.ExecuteAsync(null);
            Assert.Equal(page.Destination, _inbox);
        }
        finally
        {
            await page.EndSessionsAsync();
        }
        for (var i = 0; i < 100 && !CanWrite(image); i++)
            await Task.Delay(50); // Helper は、つながりが切れたら自分で終わる
        Assert.Equal(before, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(image)))); // 元は 1 バイトも変わらない
    });

    private static bool CanWrite(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Fact]
    public Task Cloning_CanRest_GoesOn_AndOpensTheImage() => OnUi(async () =>
    {
        var bytes = new byte[12 << 20];
        new Random(5).NextBytes(bytes);
        var raw = new Memory(bytes, 5 << 20) { HoldAt = 7 << 20 };
        var disks = new RecoverySample { Raw = raw };
        var page = Page(disks);
        await page.RefreshAsync();
        page.SelectDisk(disks.ListDisks()[2]);
        await page.OpenPendingAsync();
        Assert.True(page.Cards[0].IsUsable);

        disks.DestinationDisks = [2];
        await page.CloneToAsync(_root);
        Assert.Contains("同じディスクには", _said[^1]);
        disks.DestinationDisks = [1];
        disks.Free = 1 << 20;
        await page.CloneToAsync(_root);
        Assert.Contains("足りません", _said[^1]);
        Assert.False(page.HasClone);
        disks.Free = null;

        await page.CloneToAsync(_root);
        await raw.Held.Task;
        Assert.True(page.IsCloning);
        Assert.False(page.CanCloseDisk);
        Assert.All(page.Cards, c => Assert.False(c.IsUsable)); // 同じディスクを同時に読ませない
        var resting = page.RestCloneAsync();
        raw.HoldAt = null;
        raw.Release.Set();
        await resting;
        Assert.Equal(CloneStage.Resting, page.CloneStage);
        Assert.True(page.CanCloseDisk);
        Assert.Contains(CloneState.Untried, page.CloneCells);

        raw.Reads.Clear();
        await page.RestCloneAsync();
        await page.Cloning;
        Assert.Equal(CloneStage.Finished, page.CloneStage);
        Assert.DoesNotContain(2L << 20, raw.Reads); // 写した所は読み直さない
        Assert.Contains("読めなかった", page.CloneDetail);
        Assert.Contains(CloneState.Bad, page.CloneCells);
        var image = Path.Combine(_root, "救出", "架空の古い PC のディスク.img");
        bytes.AsSpan(5 << 20, 512).Clear();
        Assert.Equal(bytes, File.ReadAllBytes(image));

        // 同じ型番・同じ大きさの、別のディスク: 前の複製に混ぜず、番号を付ける
        var other = new byte[bytes.Length];
        new Random(6).NextBytes(other);
        disks.Raw = new Memory(other, -1);
        await page.CloneToAsync(_root);
        await page.Cloning;
        Assert.Equal(other, File.ReadAllBytes(Path.Combine(_root, "救出", "架空の古い PC のディスク_2.img")));
        Assert.Equal(bytes, File.ReadAllBytes(image));

        await page.OpenCloneAsync();
        Assert.False(page.HasClone);
        Assert.Equal("これはもう複製です", page.Cards[0].Note);
    });

    [Fact]
    public Task Cloning_StopsWhenTheDiskIsLost_AndCanGoOn() => OnUi(async () =>
    {
        var raw = new Memory(new byte[4 << 20], -1) { LostAt = 2 << 20 };
        var disks = new RecoverySample { Raw = raw };
        var page = Page(disks);
        await page.RefreshAsync();
        page.SelectDisk(disks.ListDisks()[2]);
        await page.OpenPendingAsync();
        await page.CloneToAsync(_root);
        await page.Cloning;
        Assert.Equal(CloneStage.Failed, page.CloneStage);
        Assert.Contains("外れました", page.CloneDetail);
        Assert.Single(_ended);
        raw.LostAt = null;
        await page.RestCloneAsync();
        await page.Cloning;
        Assert.Equal(CloneStage.Finished, page.CloneStage);
        page.StopClone();
        Assert.False(page.HasClone);
    });

    [Fact]
    public Task PhotoRec_OpensOnlyAnImage_AndRemembersThePlace() => OnUi(async () =>
    {
        var (exe, image) = (Path.Combine(_root, "photorec_win.exe"), Path.Combine(_root, "架空の 複製.img"));
        File.WriteAllText(exe, "");
        string? saved = null;
        System.Diagnostics.ProcessStartInfo? started = null;
        var page = new RecoveryViewModel(new RecoverySample(), new RecoveryHost(new Dialogs { Folder = _root, Tool = exe }, (text, _) => new StatusActivity(text), _ => { }, _said.Add, _ => { }, _ => Task.CompletedTask)
        {
            PhotoRec = () => saved,
            SavePhotoRec = path => saved = path,
            Start = start => { started = start; return null; },
        });
        await page.RefreshAsync();
        page.SelectDisk(new RecoverySample().ListDisks()[2]);
        await page.OpenPendingAsync();
        Assert.Equal("先に複製すると使えます", page.Cards[^1].Note);

        await page.OpenImageAsync(image);
        await page.OpenCardAsync(page.Cards[^1]);
        var output = Path.Combine(_root, "救出", "架空の 複製_photorec");
        Assert.Equal(["/d", Path.Combine(output, "recup_dir"), image], started!.ArgumentList);
        Assert.Equal((exe, output), (saved, page.ToolFolder));
        Assert.True(Directory.Exists(output));
    });

    /// <summary>決めた所で、読めない・待つ・外れるディスク。</summary>
    private sealed class Memory(byte[] bytes, long bad) : IBlockSource
    {
        public long? HoldAt { get; set; }
        public long? LostAt { get; set; }
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim Release { get; } = new();
        public List<long> Reads { get; } = [];
        public long Length => bytes.Length;
        public int SectorSize => 512;

        public int ReadAt(long offset, Span<byte> buffer)
        {
            Reads.Add(offset);
            if (offset >= LostAt)
                throw new IOException("ディスクが外れました");
            if (offset == HoldAt)
            {
                Held.TrySetResult();
                Release.Wait(TimeSpan.FromSeconds(20));
            }
            if (bad >= offset && bad < offset + buffer.Length)
                throw new BadSectorException(bad, "読めない");
            var count = (int)Math.Min(buffer.Length, Length - offset);
            bytes.AsSpan((int)offset, count).CopyTo(buffer);
            return count;
        }

        public void Dispose()
        {
        }
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Folder { get; init; }
        public string? Tool { get; init; }
        public string? PickFolder(string title) => Folder;
        public string? PickPhotoRec(string title) => Tool;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
