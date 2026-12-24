using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>フォルダーの作品の中だけを走査しても、作品のまとまりは変わらない（開いたフォルダーの読み直し・貼り付け・ファイルの見張りが走査する）。</summary>
public sealed class PartialScanTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public PartialScanTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin { Holding = _temp.Combine("E", "bin") },
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private List<string> Works() => [.. _library.ListWorks().Select(w => $"{w.Id}|{w.SourcePath}|{w.Unit}|{w.Kind}|{w.SizeBytes}|{w.Availability}").Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(@"40_voice\RJ00000003 架空の動画作品")] // 作品のフォルダーそのもの
    [InlineData(@"40_voice\RJ00000003 架空の動画作品\おまけ")]
    [InlineData(@"40_voice\[RJ00000001] 架空の音声作品\mp3")]
    [InlineData(@"20_anime\架空サイト\架空の夏休み\data\voice")]
    public void ScanFolders_InsideAWork_KeepsTheWorkWhole(string folder)
    {
        var before = Works();

        _library.ScanFolders(_library.GetRoots().Single(), [folder]);
        Assert.Equal(before, Works());

        // 中のファイルが増えたら、作品の中身として入る
        var added = Path.Combine(_rootPath, folder, "架空の追加.mp3");
        File.WriteAllBytes(added, new byte[1234]);
        _library.ScanFolders(_library.GetRoots().Single(), [folder]);
        var works = _library.ListWorks();
        Assert.Equal(before.Count, works.Count);
        var work = works.Single(w => folder == w.SourcePath || folder.StartsWith(w.SourcePath + "\\", StringComparison.Ordinal));
        Assert.Contains(_library.GetWorkFileNames(work), f => f.EndsWith("架空の追加.mp3", StringComparison.Ordinal));
    }

    /// <summary>エクスプローラーで作品のフォルダーを丸ごと入れると、見張りはそのフォルダーだけを走査する。それでも 1 つの作品になる。</summary>
    [Fact]
    public void ScanFolders_OfANewWorkFolder_MakesOneWork()
    {
        var folder = Path.Combine(_rootPath, "40_voice", "RJ00000099 架空の新しい音声");
        Directory.CreateDirectory(Path.Combine(folder, "mp3"));
        File.WriteAllBytes(Path.Combine(folder, "mp3", "01.mp3"), new byte[10]);
        File.WriteAllBytes(Path.Combine(folder, "mp3", "02.mp3"), new byte[10]);

        _library.ScanFolders(_library.GetRoots().Single(), [@"40_voice\RJ00000099 架空の新しい音声"]);

        var work = Assert.Single(_library.ListWorks(), w => w.SourcePath.Contains("RJ00000099", StringComparison.Ordinal));
        Assert.Equal((WorkUnit.Folder, MediaKind.Audio), (work.Unit, work.Kind));
    }

    /// <summary>作品かどうかを名前で見分けていたフォルダーの名前を変えても、次の走査で中のファイルごとの作品に分かれない。</summary>
    [Theory]
    [InlineData(@"40_voice\RJ00000003 架空の動画作品", MediaKind.Video)]
    [InlineData(@"50_game\架空のゲーム [RJ00000002] v1.0", MediaKind.Game)]
    [InlineData(@"20_anime\架空サイト\架空の夏休み", MediaKind.Video)]
    public void RenamedWorkFolder_StaysOneWork(string path, MediaKind kind)
    {
        var root = _library.GetRoots().Single();
        var work = _library.ListWorks().Single(w => w.SourcePath == path);
        Assert.Equal(kind, work.Kind);
        var plan = _library.PlanRename(work, [root], "架空の新しい名前");
        Assert.Null(_library.Rename(work, plan));
        var before = Works();

        _library.ScanRoot(root);

        Assert.Equal(before, Works());
        Assert.Contains(_library.ListWorks(), w => w.Id == work.Id && w.Kind == kind);
        Assert.Empty(_library.GetRootsNeedingRescan()); // 次の起動で全体を走査し直させない
    }

    /// <summary>番号だけの名前の音声の書庫は、中のフォルダーの名前を題名にしている。場所が変わっても、その題名のまま。</summary>
    [Fact]
    public void RenamedFolder_KeepsTheTitleReadFromInsideTheArchive()
    {
        var root = _library.GetRoots().Single();
        var work = _library.ListWorks().Single(w => w.SourcePath == @"40_voice\RJ00000004.zip");
        Assert.Equal("架空のささやき", work.Title);

        Assert.Null(_library.RenameFolder(root.Root.Id, "40_voice", "架空の音声", [root]));

        Assert.Equal("架空のささやき", _library.ListWorks().Single(w => w.Id == work.Id).Title);
    }

    private async Task<ShellViewModel> OpenAsync(string folder)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs()) { WatchFileChanges = true, WatchDelay = TimeSpan.FromMilliseconds(50) };
        shell.Reload();
        await shell.WhenWatching();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(Path.Combine(_rootPath, folder)));
        await shell.FolderLoading;
        return shell;
    }

    /// <summary>フォルダー画面で作品の中のファイルを消す・戻すと、作品の中身（大きさ・曲の一覧）も新しくなる。</summary>
    [Fact]
    public async Task DeletingAFileInsideAWork_UpdatesTheWork()
    {
        const string path = @"40_voice\[RJ00000001] 架空の音声作品";
        WorkSummary Work() => _library.ListWorks().Single(w => w.SourcePath == path);
        async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 200 && !done(); i++)
                await Task.Delay(50);
            Assert.True(done());
        }
        var before = Work();
        var shell = await OpenAsync(path);
        shell.SelectedItem = shell.Items.OfType<WorkRow>().Single(r => r.Work.SourcePath.EndsWith("cover.jpg", StringComparison.Ordinal));

        await shell.DiskFileActionCommand.ExecuteAsync("delete");
        await Until(() => Work().SizeBytes < before.SizeBytes);
        Assert.Equal(before.Id, Work().Id);

        await shell.UndoCommand.ExecuteAsync(null);
        await Until(() => Work().SizeBytes == before.SizeBytes);
        Assert.Equal(before.Id, Work().Id);
    }

    /// <summary>作品をほかの作品のフォルダーの中へ移すと、走査でその作品の中身になる。それでも Ctrl+Z で元の場所へ戻る。</summary>
    [Fact]
    public async Task Undo_BringsBackAWorkThatBecamePartOfAnother()
    {
        const string into = @"40_voice\[RJ00000001] 架空の音声作品";
        const string from = @"90_other\壊れた.zip";
        var shell = await OpenAsync(Path.GetDirectoryName(from)!);
        var row = shell.Items.OfType<WorkRow>().Single(r => r.Work.SourcePath.EndsWith("壊れた.zip", StringComparison.Ordinal));
        await shell.DropDiskFilesAsync([row], Path.Combine(_rootPath, into));
        Assert.True(File.Exists(Path.Combine(_rootPath, into, "壊れた.zip")));
        _library.ScanRoot(_library.GetRoots().Single());

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(_rootPath, from)));
        Assert.DoesNotContain("戻せなかった", shell.StatusText);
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
