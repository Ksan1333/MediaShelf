using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>ファイルの変更の自動反映（2026-11-22 ユーザー希望「整理の 4: ファイル変更の自動反映」）。本物の FileSystemWatcher で確かめる。</summary>
public sealed class WatchTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public WatchTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private sealed class Players : MediaShelf.Playback.IMediaPlayerFactory
    {
        public MediaShelf.Playback.IMediaPlayer Create(MediaShelf.Playback.PlayerOptions options) => new PlaybackTests.FakePlayer();
    }

    private ShellViewModel Shell(MediaShelf.Playback.IMediaPlayerFactory? players = null)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), players: players)
        {
            WatchFileChanges = true,
            WatchDelay = TimeSpan.FromMilliseconds(150),
        });
        shell.Reload();
        shell.WhenWatching().GetAwaiter().GetResult(); // 見張りは裏で始まる
        return shell;
    }

    /// <summary>条件がそろうまで待つ（見張りの知らせは裏のスレッドから来る。10 秒で諦める）。</summary>
    private static async Task Until(Func<bool> done, ShellViewModel shell)
    {
        for (var i = 0; i < 200 && !done(); i++)
        {
            await Task.Delay(50);
            await shell.WhenWatchedChangesApplied();
        }
        Assert.True(done(), "見張りで反映されませんでした");
    }

    /// <summary>フォルダー画面: 開いているフォルダーにほかのアプリでファイルを足す・消すと、押さなくても一覧が変わる。</summary>
    [Fact]
    public async Task FolderScreen_ShowsFilesAddedAndRemovedOutside()
    {
        var folder = _temp.Combine("E", "ダウンロード");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "架空の元からある.jpg"), [1]);
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(folder));
        await shell.FolderLoading;
        await shell.WhenWatching();
        Assert.Single(shell.Items.OfType<WorkRow>());

        File.WriteAllBytes(Path.Combine(folder, "架空の足した.jpg"), [1, 2]);
        await Until(() => shell.Items.OfType<WorkRow>().Any(r => r.Title == "架空の足した.jpg"), shell);

        File.Delete(Path.Combine(folder, "架空の元からある.jpg"));
        await Until(() => shell.Items.OfType<WorkRow>().All(r => r.Title != "架空の元からある.jpg"), shell);

        File.WriteAllBytes(Path.Combine(folder, "書きかけ.mp4" + MoveExecutor.PartialSuffix), [1]); // 移す途中のファイルは数えない
        Assert.DoesNotContain(shell.Items.OfType<WorkRow>(), r => r.Title.EndsWith(MoveExecutor.PartialSuffix, StringComparison.Ordinal));
    }

    /// <summary>ライブラリ: 登録したフォルダーの中にほかのアプリで動画を足すと、そのフォルダーだけを走査して作品になる。</summary>
    [Fact]
    public async Task Library_ScansOnlyTheChangedFolder()
    {
        var shell = Shell();
        var added = Path.Combine(_rootPath, @"10_video\@ジャンル^ほのぼの\架空の足した動画.mp4");

        File.WriteAllBytes(added, new byte[5_000]);

        await Until(() => _library.ListWorks().Any(w => w.SourcePath.EndsWith("架空の足した動画.mp4", StringComparison.Ordinal)), shell);
        await Until(() => shell.Works.Any(w => w.Title.Contains("架空の足した動画", StringComparison.Ordinal)) || !shell.IsScanning, shell);
    }

    /// <summary>音楽を聴いている間は待たせない（待たせるのは、ビューアと動画だけ）。</summary>
    [Fact]
    public async Task Library_DoesNotWaitWhileMusicPlays()
    {
        File.WriteAllBytes(Path.Combine(_rootPath, @"40_voice\架空の 1 曲.mp3"), new byte[3_000]);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell(new Players());
        await shell.OpenItemCommand.ExecuteAsync(shell.Works.First(w => w.Title.Contains("架空の 1 曲", StringComparison.Ordinal)));
        shell.Contents!.PlayFromStartCommand.Execute(null);
        await Until(() => shell.Player is not null, shell);
        Assert.True(shell.IsMiniPlayerVisible);

        File.WriteAllBytes(Path.Combine(_rootPath, @"10_video\@ジャンル^ほのぼの\架空の音楽中に足した.mp4"), new byte[5_000]);
        await Until(() => _library.ListWorks().Any(w => w.SourcePath.EndsWith("架空の音楽中に足した.mp4", StringComparison.Ordinal)), shell);
    }

    /// <summary>マンガを読んでいる間は走査を待たせ（裏の一覧を差し替えると画面が止まる。2026-11-22 ユーザー指摘「ページを送るのにすごくおもい」）、閉じたら走査する。</summary>
    [Fact]
    public async Task Library_WaitsWhileReading_AndScansAfterClosing()
    {
        var shell = Shell();
        var manga = shell.Works.First(w => w.Title.Contains("架空のまんが 第1巻", StringComparison.Ordinal));
        await shell.OpenItemCommand.ExecuteAsync(manga);
        Assert.NotNull(shell.Viewer);

        File.WriteAllBytes(Path.Combine(_rootPath, @"10_video\@ジャンル^ほのぼの\架空の読書中に足した.mp4"), new byte[5_000]);
        await Task.Delay(1500);
        await shell.WhenWatchedChangesApplied();
        Assert.DoesNotContain(_library.ListWorks(), w => w.SourcePath.EndsWith("架空の読書中に足した.mp4", StringComparison.Ordinal));

        shell.CloseViewerCommand.Execute(null);
        await Until(() => _library.ListWorks().Any(w => w.SourcePath.EndsWith("架空の読書中に足した.mp4", StringComparison.Ordinal)), shell);
    }

    /// <summary>
    /// MediaShelf 自身が消した変更では走査しない（2026-11-22 ユーザー指摘「fan サイトの整理が難しい。毎回走査がはじまってないか？」:
    /// 消すたびに変わったフォルダーを走査し、その書き込みを次の削除が待っていた）。そのあとのほかのアプリの変更は今までどおり拾う。
    /// </summary>
    [Fact]
    public async Task Library_IgnoresItsOwnChanges()
    {
        var shell = Shell();
        var scans = 0;
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsScanning) && shell.IsScanning)
                scans++;
        };
        var work = shell.Works.First(w => w.Title.Contains("架空のまんが 第1巻", StringComparison.Ordinal));
        shell.SelectCommand.Execute(work);

        await shell.DeleteCommand.ExecuteAsync(work);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == work.Work.Id);
        await Task.Delay(1500); // 見張りの知らせが届いて、走査するなら始まるまで
        await shell.WhenWatchedChangesApplied();

        Assert.Equal(0, scans);
        Assert.True(_library.OwnChanges.IsActiveOrRecent(TimeSpan.FromMinutes(1)));

        await Task.Delay(ShellViewModel.OwnChangeGrace);
        File.WriteAllBytes(Path.Combine(_rootPath, @"10_video\@ジャンル^ほのぼの\架空の消したあとに足した.mp4"), new byte[5_000]);
        await Until(() => _library.ListWorks().Any(w => w.SourcePath.EndsWith("架空の消したあとに足した.mp4", StringComparison.Ordinal)), shell);
    }

    [Fact]
    public void Collapse_KeepsOnlyTheOuterFolders()
    {
        Assert.Equal([@"a", @"b\c"], ShellViewModel.Collapse([@"a\x", "a", @"b\c", @"b\c\d", @"A\y"]));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
