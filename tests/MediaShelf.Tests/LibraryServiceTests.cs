using System.Diagnostics;
using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

public sealed class LibraryServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public LibraryServiceTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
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
        Assert.Equal(5, works.Count(w => w.Kind == MediaKind.Photo)); // CG集の 3 枚 + カメラ 2 枚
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
        var shell = new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs());
        shell.Reload();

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
        var shell = new ShellViewModel(_library, new RecordingOpener(opened), new NoDialogs());
        shell.Reload();

        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "マンガ");
        Assert.Equal(3, shell.Works.Count);
        shell.SearchText = "第2巻";
        var row = Assert.Single(shell.Works);

        shell.OpenCommand.Execute(row);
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
        var shell = new ShellViewModel(_library, new RecordingOpener(opened), new NoDialogs(), clipboard: clipboard);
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
        var shell = new ShellViewModel(_library, new RecordingOpener([]), new NoDialogs(), clipboard: clipboard);
        shell.Reload();

        shell.CopyPathCommand.Execute(shell.Works[0]);

        Assert.Empty(clipboard.Texts);
        Assert.Contains("接続されていません", shell.StatusText);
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
