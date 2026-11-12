using System.Diagnostics;
using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class LibraryServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly LibraryService _library;

    public LibraryServiceTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
            _recycleBin, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
    }

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void DemoLibrary_EndToEnd_DetectsEveryMediaKind()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var root = DemoLibrary.Create(_temp.Combine("E"));
        Assert.Null(_library.AddRoot(root).Error);

        var summary = _library.ScanRoot(Assert.Single(_library.GetRoots()));

        Assert.NotNull(summary);
        var works = _library.ListWorks();
        var byTitle = works.ToDictionary(w => w.Title);
        Assert.Equal(MediaKind.Video, byTitle["夜明けの記録"].Kind);
        Assert.Equal(MediaKind.Video, byTitle["架空アニメ - 01"].Kind);
        Assert.Equal(MediaKind.Manga, byTitle["架空のまんが 第1巻"].Kind);
        Assert.Equal(MediaKind.Manga, byTitle["架空の画集"].Kind);
        Assert.Equal((MediaKind.Audio, WorkUnit.Folder), (byTitle["架空の音声作品"].Kind, byTitle["架空の音声作品"].Unit));
        Assert.Equal(MediaKind.Audio, byTitle["架空の朗読"].Kind);
        Assert.Equal((MediaKind.Game, WorkUnit.Folder), (byTitle["架空のゲーム v1.0"].Kind, byTitle["架空のゲーム v1.0"].Unit));
        Assert.Equal(MediaKind.Game, byTitle["架空の体験版"].Kind);
        Assert.Equal(5, works.Count(w => w.Kind == MediaKind.Image)); // CG集の 3 枚 + カメラ 2 枚
        Assert.Equal((MediaKind.Video, WorkUnit.Folder), (byTitle["架空の動画作品"].Kind, byTitle["架空の動画作品"].Unit));
        Assert.Equal(ThumbnailMode.Image, byTitle["架空の旅行記"].ThumbnailMode);
        Assert.True(byTitle["壊れた"].NeedsReview);
        Assert.Equal(1, summary.Issues); // 壊れた.zip

        // パターン辞書の値
        Assert.Equal("星見サークル", byTitle["夜明けの記録"].FirstFact(NameFields.Author));
        Assert.Equal(("架空作者", "架空サークル", "2024-01"),
            (byTitle["架空のまんが 第1巻"].FirstFact(NameFields.Author), byTitle["架空のまんが 第1巻"].FirstFact(NameFields.Circle),
             byTitle["架空のまんが 第1巻"].FirstFact(NameFields.Date)));
        var touhou = byTitle["Touhou^ 架空の弾幕"]; // ID と _1080p はタイトルから除く
        Assert.Contains(new NameFact(NameFields.Tag, "ジャンル:ほのぼの", "P4"), touhou.Facts);
        Assert.Equal("niconico:sm12345678", touhou.FirstFact(NameFields.ExternalId));
        Assert.Equal("dlsite:RJ00000002", byTitle["架空のゲーム v1.0"].FirstFact(NameFields.ExternalId));
    }

    [Fact]
    public void DisablingAPattern_AppliesOnNextScan()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.SetPatternEnabled("P5", false);
        Assert.NotNull(_library.AddUserPattern("壊れた", "(["));
        Assert.Null(_library.AddUserPattern("夜明け", "(?<tag>夜明け)"));

        _library.ScanRoot(_library.GetRoots().Single());

        var work = _library.ListWorks().Single(w => w.Title == "星見サークル; 夜明けの記録");
        Assert.Null(work.FirstFact(NameFields.Author));
        Assert.Equal("タグ:夜明け", work.FirstFact(NameFields.Tag));
    }

    [Fact]
    public void Search_MatchesAuthorAndIds()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);

        shell.SearchText = "架空作者";
        Assert.Equal(3, shell.Works.Count);
        shell.SearchText = "rj00000002";
        Assert.Equal("架空のゲーム v1.0", Assert.Single(shell.Works).Title);

        shell.SearchText = "20240105";
        var video = Assert.Single(shell.Works);
        Assert.Equal(("2024-01-05", "動画ファイル ／ P8 P11 P17"), (video.DateText, video.Reason));
        shell.SearchText = "120005";
        Assert.Equal("2024-01-01", Assert.Single(shell.Works).DateText);
    }

    [Fact]
    public void MissingWorks_AreNotListed_ButComeBackWhenTheFileReturns()
    {
        // 2026-11-12 ユーザー指摘「音声のメディア別が崩れすぎてる」: フォルダーの名前を変えたあとの古いパスの作品（見つからない）が並んでいた
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs()));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var before = shell.Works.Count;
        var video = shell.Works.First(w => w.Title == "夜明けの記録").Work;
        var full = Path.Combine(_library.GetRoots().Single().CurrentPath!, video.SourcePath);
        var aside = full + ".aside";
        File.Move(full, aside);

        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        Assert.Contains(_library.ListWorks(), w => w.Id == video.Id && w.Availability == Availability.Missing); // DB には残す
        // 一覧に出す分だけを読むとき（2026-11-12 軽量化）: 見つからない作品は読まず、ほかの作品のタグ・名前の事実は全部を読んだときと同じ
        var shown = _library.ListWorks(includeMissing: false);
        Assert.DoesNotContain(shown, w => w.Id == video.Id);
        static string Key(WorkSummary w) => $"{w.Id}|{w.Title}|{string.Join(",", w.Tags)}|{string.Join(",", w.Facts.Select(f => f.Field + "=" + f.Value))}";
        Assert.Equal(_library.ListWorks().Where(w => w.Availability != Availability.Missing).Select(Key), shown.Select(Key));
        Assert.Contains(shown, w => w.Tags.Count > 0);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == video.Id);
        Assert.Equal(before - 1, shell.Works.Count);

        File.Move(aside, full);
        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        Assert.Contains(shell.Works, w => w.Work.Id == video.Id);
    }

    [Fact]
    public void DriveLetterChange_IsFollowed_WithoutDuplicates()
    {
        _volumes.Set("vol-x", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\a.mp4");
        _temp.WriteFile(@"E\lib\b.mp4");
        Assert.Null(_library.AddRoot(_temp.Combine("E", "lib")).Error);
        _library.ScanRoot(_library.GetRoots().Single());
        var ids = _library.ListWorks().Select(w => w.Id).Order().ToList();

        // 同じボリュームが別の文字（フォルダー）にマウントされた状態を再現する
        Directory.Move(_temp.Combine("E"), _temp.Combine("F"));
        _volumes.Set("vol-x", _temp.Combine("F"));

        var status = Assert.Single(_library.GetRoots());
        Assert.Equal((RootState.Online, _temp.Combine("F", "lib")), (status.State, status.CurrentPath));
        var summary = _library.ScanRoot(status)!;

        Assert.Equal(0, summary.Added);
        Assert.Equal(ids, _library.ListWorks().Select(w => w.Id).Order().ToList());
        Assert.Equal(_temp.Combine("F") + "\\", _library.GetRoots().Single().Root.LastMountPath);
    }

    [Fact]
    public void OfflineVolume_KeepsWorks_AndSkipsScan()
    {
        _volumes.Set("vol-x", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\a.mp4");
        _library.AddRoot(_temp.Combine("E", "lib"));
        _library.ScanRoot(_library.GetRoots().Single());

        _volumes.Volumes.Clear();

        var status = Assert.Single(_library.GetRoots());
        Assert.Equal(RootState.Offline, status.State);
        Assert.Null(_library.ScanRoot(status));
        var work = Assert.Single(_library.ListWorks());
        Assert.Equal(Availability.Online, work.Availability);
        Assert.Null(LibraryService.ResolveWorkPath(work, _library.GetRoots()));
    }

    [Fact]
    public void OverlappingRoots_AreRejected()
    {
        _volumes.Set("vol-x", _temp.Combine("E"));
        Directory.CreateDirectory(_temp.Combine("E", "lib", "sub"));
        Assert.Null(_library.AddRoot(_temp.Combine("E", "lib")).Error);

        Assert.NotNull(_library.AddRoot(_temp.Combine("E", "lib", "sub")).Error);
        Assert.NotNull(_library.AddRoot(_temp.Combine("E")).Error);
        Assert.NotNull(_library.AddRoot(_temp.Combine("E", "LIB")).Error);
    }

    [Fact]
    public void UnknownVolume_IsRejected()
    {
        Directory.CreateDirectory(_temp.Combine("nowhere"));
        Assert.NotNull(_library.AddRoot(_temp.Combine("nowhere")).Error);
    }

    [Fact]
    public void ShellViewModel_FiltersByKindAndText_AndOpensResolvedPath()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var opened = new List<string>();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener(opened), new NoDialogs()));
        shell.Reload();

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        Assert.Equal(3, shell.Works.Count);
        shell.SearchText = "第2巻";
        var row = Assert.Single(shell.Works);

        shell.OpenExternalCommand.Execute(row);
        Assert.Equal(Path.Combine(_temp.Combine("E", DemoLibrary.RootName), row.Work.SourcePath), Assert.Single(opened));
    }

    [Fact]
    public void WorkMenu_RevealsAndCopies_WithoutOpening()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        var opened = new List<string>();
        var clipboard = new RecordingClipboard();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener(opened), new NoDialogs(), clipboard: clipboard));
        shell.Reload();
        var row = shell.Works.Single(w => w.Title == "架空の音声作品");
        var path = Path.Combine(_temp.Combine("E", DemoLibrary.RootName), row.Work.SourcePath);

        shell.RevealCommand.Execute(row);
        shell.CopyPathCommand.Execute(row);
        shell.SelectedWork = row;
        shell.CopyTitleCommand.Execute(null); // 引数なしは選択中の作品

        Assert.Equal(["select:" + path], opened);
        Assert.Equal([path, "架空の音声作品"], clipboard.Texts);
    }

    [Fact]
    public void WorkMenu_OfflineDrive_ReportsInsteadOfCopying()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _library.AddRoot(DemoLibrary.Create(_temp.Combine("E")));
        _library.ScanRoot(_library.GetRoots().Single());
        _volumes.Volumes.Clear();
        var clipboard = new RecordingClipboard();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs(), clipboard: clipboard));
        shell.Reload();

        shell.CopyPathCommand.Execute(shell.Works[0]);

        Assert.Empty(clipboard.Texts);
        Assert.Contains("接続されていません", shell.StatusText);
    }

    private WorkSummary ScanSingleVideo()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _temp.WriteFile(@"E\lib\v\作者A; 古い題.mp4", "video");
        _temp.WriteFile(@"E\lib\v\作者A; 古い題.srt", "sub");
        _library.AddRoot(_temp.Combine("E", "lib"));
        _library.ScanRoot(_library.GetRoots().Single());
        return Assert.Single(_library.ListWorks());
    }

    [Fact]
    public void Rename_KeepsWorkId_AndRereadsTitleAndFacts()
    {
        var work = ScanSingleVideo();
        var roots = _library.GetRoots();

        var plan = _library.PlanRename(work, roots, "作者B; 新しい題 [RJ01234567]");
        Assert.Equal(2, plan.Moves.Count);
        Assert.Null(_library.Rename(work, plan));

        var renamed = Assert.Single(_library.ListWorks());
        Assert.Equal((work.Id, "新しい題", @"v\作者B; 新しい題 [RJ01234567].mp4"), (renamed.Id, renamed.Title, renamed.SourcePath));
        Assert.Equal("作者B", renamed.FirstFact(NameFields.Author));
        Assert.Equal("dlsite:RJ01234567", renamed.FirstFact(NameFields.ExternalId));
        Assert.True(File.Exists(_temp.Combine("E", "lib", "v", "作者B; 新しい題 [RJ01234567].srt")));

        // 再走査しても同じ作品のまま（新規・見つからないにならない）
        var summary = _library.ScanRoot(_library.GetRoots().Single())!;
        Assert.Equal((0, 0), (summary.Added, summary.Missing));
        Assert.Equal(work.Id, Assert.Single(_library.ListWorks()).Id);
    }

    [Fact]
    public void Delete_RecyclesFiles_AndRemovesTheWork()
    {
        var work = ScanSingleVideo();

        var plan = _library.PlanDelete(work, _library.GetRoots());
        Assert.Null(_library.Delete(work, plan));

        Assert.Equal(2, _recycleBin.Recycled.Count);
        Assert.Empty(_library.ListWorks());
        Assert.Equal(0, _library.ScanRoot(_library.GetRoots().Single())!.Works);
    }

    [Fact]
    public async Task WorkMenu_RenameAndDelete_GoThroughDialogs()
    {
        ScanSingleVideo();
        var dialogs = new ScriptedDialogs { NewName = "新しい題", ConfirmResult = true };
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), dialogs));
        shell.Reload();

        await shell.RenameCommand.ExecuteAsync(shell.Works[0]);

        Assert.Equal("作者A; 古い題", dialogs.CurrentName);
        Assert.Equal(".mp4", dialogs.Extension);
        Assert.Equal("", dialogs.UnchangedPreview!.Error); // 名前を変えるまでは決定できない（エラー表示はしない）
        Assert.Equal("新しい題", Assert.Single(shell.Works).Title);
        Assert.Equal(shell.Works[0], shell.SelectedWork);

        await shell.DeleteCommand.ExecuteAsync(null); // 引数なしは選択中の作品
        Assert.Contains(@"v\新しい題.mp4", dialogs.ConfirmDetails!);
        Assert.Empty(shell.Works);
    }

    [Fact]
    public async Task WorkMenu_DeleteCancelled_KeepsFiles()
    {
        ScanSingleVideo();
        var shell = TestShell.Flat(new ShellViewModel(_library, new RecordingOpener([]), new ScriptedDialogs { ConfirmResult = false }));
        shell.Reload();

        await shell.DeleteCommand.ExecuteAsync(shell.Works[0]);

        Assert.Empty(_recycleBin.Recycled);
        Assert.Single(shell.Works);
    }

    private sealed class ScriptedDialogs : IDialogService
    {
        public string? NewName { get; init; }
        public bool ConfirmResult { get; init; }
        public string? CurrentName { get; private set; }
        public string? Extension { get; private set; }
        public RenamePreview? UnchangedPreview { get; private set; }
        public IReadOnlyList<string>? ConfirmDetails { get; private set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
        {
            (CurrentName, Extension, UnchangedPreview) = (currentName, extension, preview(currentName));
            return NewName;
        }

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            ConfirmDetails = details;
            return ConfirmResult;
        }
    }

    private sealed class RecordingClipboard : IClipboardService
    {
        public List<string> Texts { get; } = [];

        public bool SetText(string text)
        {
            Texts.Add(text);
            return true;
        }
    }

    private sealed class RecordingOpener(List<string> opened) : IFileOpener
    {
        public OpenResult Open(string fullPath)
        {
            opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath)
        {
            opened.Add("select:" + fullPath);
            return OpenResult.Opened;
        }
    }

    private sealed class NoDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}

public sealed class ShellFileOpenerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly List<ProcessStartInfo> _started = [];

    public void Dispose() => _temp.Dispose();

    private ShellFileOpener Opener() => new(info =>
    {
        _started.Add(info);
        return null;
    });

    [Fact]
    public void File_OpensWithShellExecute()
    {
        var path = _temp.WriteFile("movie.mp4");
        Assert.Equal(OpenResult.Opened, Opener().Open(path));
        var info = Assert.Single(_started);
        Assert.True(info.UseShellExecute);
        Assert.Equal(path, info.FileName);
    }

    [Fact]
    public void Folder_OpensExplorerWithArgumentList()
    {
        Directory.CreateDirectory(_temp.Combine("作品 & 名前"));
        Assert.Equal(OpenResult.Opened, Opener().Open(_temp.Combine("作品 & 名前")));
        var info = Assert.Single(_started);
        Assert.Equal(("explorer.exe", false), (info.FileName, info.UseShellExecute));
        Assert.Equal([_temp.Combine("作品 & 名前")], info.ArgumentList);
    }

    [Fact]
    public void Reveal_SelectsItemInExplorer_EvenForExecutables()
    {
        var path = _temp.WriteFile(@"作品 & 名前\Game.exe", "NOT-A-REAL-EXE");
        Assert.Equal(OpenResult.Opened, Opener().Reveal(path));
        var info = Assert.Single(_started);
        Assert.Equal(("explorer.exe", false), (info.FileName, info.UseShellExecute));
        Assert.Equal("/select,\"" + path + "\"", info.Arguments);
        Assert.Equal(OpenResult.NotFound, Opener().Reveal(_temp.Combine("none.mp4")));
    }

    [Theory]
    [InlineData("Game.exe")]
    [InlineData("run.bat")]
    [InlineData("link.lnk")]
    public void Executables_AreBlocked(string name)
    {
        Assert.Equal(OpenResult.Blocked, Opener().Open(_temp.WriteFile(name, "NOT-A-REAL-EXE")));
        Assert.Empty(_started);
    }

    [Fact]
    public void Missing_IsNotFound() => Assert.Equal(OpenResult.NotFound, Opener().Open(_temp.Combine("none.mp4")));
}

public sealed class WindowsVolumeCatalogTests
{
    [Fact]
    public void LocatesTempFolderOnARealVolume()
    {
        var catalog = new WindowsVolumeCatalog();
        var temp = Path.GetTempPath();

        Assert.True(catalog.TryLocate(temp, out var volume, out var relative));
        Assert.Matches("^[0-9a-f-]{36}$", volume.VolumeId);
        Assert.Equal(Path.GetFullPath(temp), Path.GetFullPath(Path.Combine(volume.MountPath, relative)) + "\\");
        Assert.Contains(catalog.GetMountedVolumes(), v => v.VolumeId == volume.VolumeId);
    }
}
