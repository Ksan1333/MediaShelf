using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-20 フリーズ対策 #3: ドライブの一覧・名前・空きと、フォルダーの有無は、画面のスレッドで問い合わせず裏で読む
/// （止まっている HDD は回り出すまで返らない。見張りの記録で、フォルダー画面を開いたときに 8.94 秒止まっていた）。
/// テストでは、読むのを止めておける偽のドライブを使い、読み終わる前でも画面の操作が返ることを確かめる。
/// </summary>
public sealed class DriveCacheTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public DriveCacheTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    /// <summary>一時フォルダーのあるドライブ（「C:\」など。偽のドライブの一覧に使う。中は読まない）。</summary>
    private string Root => Path.GetPathRoot(_temp.Path)!;

    private string Letter => Root.TrimEnd('\\');

    private string RootPath => _library.GetRoots().Single().CurrentPath!;

    [Fact]
    public async Task RefreshAsync_ReadsInTheBackground_AndSharesOneReadWhileReading()
    {
        using var gate = new ManualResetEventSlim();
        var calls = 0;
        var cache = new DriveCache(() =>
        {
            Interlocked.Increment(ref calls);
            gate.Wait(TimeSpan.FromSeconds(10));
            return [new DriveSnapshot(@"E:\", "架空のドライブ (E:)", 1000, 400)];
        });
        Assert.True(cache.IsStale);
        Assert.False(cache.HasRead);
        Assert.Equal("E:", cache.LabelOf(@"E:\")); // まだ読んでいなければ、問い合わせずにドライブ文字だけ

        var first = cache.RefreshAsync();
        var second = cache.RefreshAsync(); // 読んでいる途中は、その読み込みを待つ（2 回読まない）
        Assert.Same(first, second);
        Assert.False(first.IsCompleted); // 読み終わるのを待たずに返る
        Assert.True(cache.IsReading);
        Assert.False(cache.IsStale);
        Assert.Empty(cache.Drives);

        gate.Set();
        Assert.True(await first);
        Assert.Equal(1, calls);
        Assert.True(cache.HasRead);
        Assert.False(cache.IsStale);
        Assert.Equal("架空のドライブ (E:)", cache.LabelOf(@"E:\"));
        Assert.Equal("架空のドライブ (E:)", cache.LabelOf("e:"));
        Assert.Equal("F:", cache.LabelOf(@"F:\")); // ないドライブもドライブ文字だけ
    }

    [Fact]
    public async Task Invalidate_ReadsAgain_AndAFailedReadKeepsThePreviousDrives()
    {
        var reads = new Queue<Func<IReadOnlyList<DriveSnapshot>>>();
        reads.Enqueue(() => [new DriveSnapshot(@"E:\", "架空のドライブ (E:)", 1000, 400)]);
        reads.Enqueue(() => [new DriveSnapshot(@"E:\", "架空のドライブ (E:)", 1000, 400)]);
        reads.Enqueue(() => throw new IOException("架空の読み込みの失敗"));
        var cache = new DriveCache(() => reads.Dequeue()());

        Assert.True(await cache.RefreshAsync());
        Assert.False(await cache.RefreshAsync()); // 同じなら「変わっていない」
        cache.Invalidate(); // 抜き差しがあった
        Assert.True(cache.IsStale);
        Assert.False(await cache.RefreshAsync()); // 読めなければ前の値のまま
        Assert.Equal("架空のドライブ (E:)", Assert.Single(cache.Drives).Label);
        Assert.False(cache.IsStale); // すぐ読み直し続けない
        Assert.Empty(reads);
    }

    [Theory]
    [InlineData("MAIN", @"E:\", "MAIN (E:)")]
    [InlineData("", @"C:\", "ローカル ディスク (C:)")]
    [InlineData(null, @"D:\", "ローカル ディスク (D:)")]
    public void FormatLabel_IsLikeExplorer(string? volumeLabel, string root, string expected) =>
        Assert.Equal(expected, DriveCache.FormatLabel(volumeLabel, root));

    /// <summary>
    /// 止まっている HDD があっても、フォルダー画面を開く・左のツリーを作るのは待たない。読み終わったら並べ直す。
    /// warmUp: アプリと同じく、画面を作る前に読み始めておく（読んでいる途中にフォルダー画面を開く）。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FolderMode_DoesNotWaitForASlowDrive_AndShowsItOnceRead(bool warmUp) => UiThread.Run(async () =>
    {
        using var gate = new ManualResetEventSlim();
        var cache = new DriveCache(() =>
        {
            gate.Wait(TimeSpan.FromSeconds(10)); // 回り出すまで返らないドライブ
            return [new DriveSnapshot(Root, DriveCache.FormatLabel("架空のドライブ", Root), 1000, 400)];
        });
        if (warmUp)
            _ = cache.RefreshAsync(); // AppComposition.CreateShell と同じ
        var shell = Shell(cache);

        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        var tree = shell.DiskTree;
        Assert.Empty(shell.Items); // 読み終わるまでは空（画面は止まらない）
        Assert.False(shell.FolderLoading.IsCompleted);
        Assert.Equal("ドライブを読み込んでいます…", shell.LoadingText);
        Assert.False(shell.ShowEmpty); // 「条件に合う作品はありません」は出さない
        Assert.Equal("", shell.CountText); // 「0 ファイル」も出さない
        Assert.Empty(tree.Single(n => n.Header == "PC").Children);

        gate.Set();
        await shell.FolderLoading;
        var drive = Assert.IsType<FolderItem>(Assert.Single(shell.Items));
        Assert.Equal($"架空のドライブ ({Letter})", drive.Title);
        Assert.False(shell.IsLoading);
        Assert.Equal("1 フォルダー", shell.CountText);
        Assert.NotSame(tree, shell.DiskTree); // 左のツリーの「PC」も作り直す
        Assert.Equal([$"架空のドライブ ({Letter})"], shell.DiskTree.Single(n => n.Header == "PC").Children.Select(n => n.Header));
    });

    /// <summary>ドライブの抜き差し（WM_DEVICECHANGE）を受けたら読み直し、名前が変わっていればドライブの一覧・左のツリー・場所の帯を直す。</summary>
    [Fact]
    public void OnDrivesChanged_ReadsAgain_AndUpdatesTheListTreeAndBreadcrumbs() => UiThread.Run(async () =>
    {
        var label = "架空のドライブ";
        var reads = 0;
        var cache = new DriveCache(() =>
        {
            Interlocked.Increment(ref reads);
            return [new DriveSnapshot(Root, DriveCache.FormatLabel(label, Root), 1000, 400)];
        });
        var shell = Shell(cache);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        await shell.FolderLoading;
        Assert.Equal($"架空のドライブ ({Letter})", Assert.IsType<FolderItem>(Assert.Single(shell.Items)).Title);
        var tree = shell.DiskTree;

        label = "名前を変えたドライブ";
        shell.OnDrivesChanged();
        await shell.DrivesLoading;
        Assert.Equal(2, reads);
        Assert.Equal($"名前を変えたドライブ ({Letter})", Assert.IsType<FolderItem>(Assert.Single(shell.Items)).Title);
        Assert.NotSame(tree, shell.DiskTree);

        // ドライブの中を開いているときは、場所の帯のドライブの名前を直す
        shell.NavigateTo(FolderLocation.OnDisk(RootPath));
        await shell.FolderLoading;
        Assert.Equal($"名前を変えたドライブ ({Letter})", shell.Breadcrumbs[1].Label);
        label = "また変えたドライブ";
        shell.OnDrivesChanged();
        await shell.DrivesLoading;
        Assert.Equal($"また変えたドライブ ({Letter})", shell.Breadcrumbs[1].Label);
        Assert.Equal(FolderLocation.OnDisk(RootPath), shell.CurrentLocation); // 開いている場所はそのまま
    });

    /// <summary>「新着の整理」の @tmp の有無は裏で確かめ、確かめ終わったら一覧に出す（なくなったら消す）。</summary>
    [Fact]
    public void TmpFolders_AreCheckedInTheBackground() => UiThread.Run(async () =>
    {
        var tmp = Path.Combine(RootPath, "@tmp");
        Directory.CreateDirectory(tmp);
        var shell = Shell(new DriveCache(() => []));
        await shell.FolderChecks;
        var row = Assert.Single(shell.AutoInboxFolderRows);
        Assert.Equal("@tmp", row.Folder.RelativePath);

        Directory.Delete(tmp);
        shell.Reload();
        await shell.FolderChecks;
        Assert.Empty(shell.AutoInboxFolderRows);
    });

    /// <summary>「場所を開く」も、止まっている HDD を待たずに返る（開いたら状態欄に出す）。</summary>
    [Fact]
    public void Reveal_DoesNotWaitForASlowDrive() => UiThread.Run(async () =>
    {
        using var gate = new ManualResetEventSlim();
        var opener = new SlowOpener(gate);
        var shell = Shell(new DriveCache(() => []), opener);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        var row = shell.Works[0];

        shell.RevealCommand.Execute(row);
        Assert.False(shell.ShellOpening.IsCompleted); // 開き終わるのを待たずに返る
        gate.Set();
        await shell.ShellOpening;
        Assert.Equal($"「{row.Title}」の場所を開きました", shell.StatusText);
        Assert.Single(opener.Revealed);
    });

    /// <summary>ドライブを渡さずに作った画面（テスト・見本の画面）は、前と同じくその場で読む。</summary>
    [Fact]
    public void ShellWithoutACache_ReadsTheDrivesInline()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs());
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        Assert.True(shell.FolderLoading.IsCompleted);
        Assert.Contains(shell.Items.OfType<FolderItem>(), f => f.Title.EndsWith($"({Letter})", StringComparison.Ordinal));
    }

    private ShellViewModel Shell(DriveCache drives, IFileOpener? opener = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, opener ?? new NullOpener(), new NullDialogs(), drives: drives));
        shell.Reload();
        return shell;
    }

    /// <summary>「場所を開く」が、止まっている HDD のように gate が開くまで返らない。</summary>
    private sealed class SlowOpener(ManualResetEventSlim gate) : IFileOpener
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Revealed { get; } = new();

        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath)
        {
            gate.Wait(TimeSpan.FromSeconds(10));
            Revealed.Enqueue(fullPath);
            return OpenResult.Opened;
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
