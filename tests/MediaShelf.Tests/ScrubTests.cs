using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>動画カードのスクラブ（2026-11-22 ユーザー希望「閲覧の 3: 動画カードのスクラブ」）。本物の mpv でコマを取り出す。</summary>
public sealed class ScrubTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public ScrubTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(),
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task MovingAcrossAVideoCard_ShowsTheFrameAtThatPosition_AndLeavingRestoresTheThumbnail()
    {
        var folder = _temp.Combine("E", "動画");
        Directory.CreateDirectory(folder);
        TestMedia.WriteVideo(Path.Combine(folder, "架空の動画.mkv"), seconds: 4);
        File.WriteAllBytes(Path.Combine(folder, "架空の写真.jpg"), [1]);
        var extracted = 0;
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: _temp.Combine("data"))
        {
            ScrubVideoCards = true,
            FrameExtractor = (video, positions, outputs, cancel) =>
            {
                Interlocked.Increment(ref extracted);
                return VideoFrames.Extract(video, positions, outputs, 160, cancel);
            },
        });
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(folder));
        await shell.FolderLoading;
        var video = shell.Items.OfType<WorkRow>().Single(r => r.Title.EndsWith(".mkv", StringComparison.Ordinal));
        var photo = shell.Items.OfType<WorkRow>().Single(r => r.Title.EndsWith(".jpg", StringComparison.Ordinal));

        shell.ScrubCard(video, 0.05);
        await shell.WhenScrubLoaded();
        var first = video.ScrubFrame;
        Assert.NotNull(first);
        Assert.Equal(0, video.ScrubIndex);
        shell.ScrubCard(video, 0.95);
        await shell.WhenScrubLoaded();
        Assert.Equal(ShellViewModel.ScrubFrameCount - 1, video.ScrubIndex);
        Assert.NotSame(first, video.ScrubFrame);
        Assert.Equal(0.95, video.ScrubPosition, 3);

        shell.EndScrub();
        Assert.Null(video.ScrubFrame);
        Assert.Equal(ShellViewModel.ScrubFrameCount, Directory.GetFiles(_temp.Combine("data", "scrub"), "*.jpg", SearchOption.AllDirectories).Length);

        shell.ScrubCard(video, 0.5); // 2 回目は取り出し直さない
        await shell.WhenScrubLoaded();
        Assert.NotNull(video.ScrubFrame);
        Assert.Equal(1, extracted);

        shell.ScrubCard(photo, 0.5); // 動画でなければ何もしない
        await shell.WhenScrubLoaded();
        Assert.Null(photo.ScrubFrame);
        Assert.Null(video.ScrubFrame); // 前のカードはサムネイルに戻る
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
