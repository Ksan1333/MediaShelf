using System.IO;
using System.IO.Compression;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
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
        Assert.Equal(["取り出す"], page.Cards.Where(c => c.IsUsable).Select(c => c.Title));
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
        Assert.All(empty.Cards, c => Assert.False(c.IsUsable));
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

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
