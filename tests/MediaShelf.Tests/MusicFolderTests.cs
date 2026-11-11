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

/// <summary>
/// 音楽フォルダー（v0.25.0）と、名前を変えた記録。架空ライブラリで確かめる。
/// 一括命名（§5.16）は v0.69.0 でなくし、その規則・翻訳のコードも 2026-11-11 に消した（NamingTests から残すものだけ移した）。
/// </summary>
public sealed class MusicFolderTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogDatabase _database;
    private readonly OperationJournal _journal;
    private readonly LibraryService _library;
    private readonly string _rootPath;
    private readonly string _rootId;

    public MusicFolderTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), _journal);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    /// <summary>架空のアルバム（トラック番号付きの音声フォルダー）を足して走査する。</summary>
    private void AddMusicAlbum()
    {
        var album = Full(@"60_music\架空アルバム");
        Directory.CreateDirectory(album);
        File.WriteAllBytes(Path.Combine(album, "1. 架空の曲.mp3"), [1]);
        File.WriteAllBytes(Path.Combine(album, "02 架空の歌.mp3"), [2]);
        File.WriteAllBytes(Path.Combine(album, "cover.jpg"), [3]);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    [Fact]
    public void MusicFolder_SplitsTheAlbumIntoTracks()
    {
        AddMusicAlbum();
        Assert.Contains(_library.ListWorks(), w => w.SourcePath == @"60_music\架空アルバム" && w.Unit == WorkUnit.Folder);

        _library.SetFolderSetting(new FolderSetting(_rootId, "60_music", null, null, IsMusic: true));
        _library.ScanRoot(_library.GetRoots().Single());

        var works = _library.ListWorks();
        Assert.DoesNotContain(works, w => w.SourcePath == @"60_music\架空アルバム"); // 「見つからない」としても残さない
        Assert.DoesNotContain(works, w => w.SourcePath.EndsWith("cover.jpg", StringComparison.Ordinal)); // ジャケット画像は項目にしない
        var first = works.Single(w => w.SourcePath == @"60_music\架空アルバム\1. 架空の曲.mp3");
        Assert.Equal(WorkDetector.MusicTrackReason, first.Reason);
        Assert.Equal("音楽", new WorkRow(first, "E", RootState.Online).KindLabel);

        var folder = new FolderItem(new FolderLocation(_rootId, @"60_music\架空アルバム"), "架空アルバム", 2, 0,
            _library.GetFolderPolicies().Resolve(_rootId, @"60_music\架空アルバム"));
        Assert.True(folder.IsMusic);
        Assert.False(folder.IsMusicOwn); // 親で付けたので、ここではやめられない
        Assert.False(folder.CanMakeMusic);
        Assert.Contains("音楽", folder.PolicyText);
    }

    [Fact]
    public void MusicFolder_Off_GoesBackToTheAlbum()
    {
        AddMusicAlbum();
        _library.SetFolderSetting(new FolderSetting(_rootId, "60_music", null, null, IsMusic: true));
        _library.ScanRoot(_library.GetRoots().Single());

        _library.SetFolderSetting(new FolderSetting(_rootId, "60_music", null, null, IsMusic: null));
        _library.ScanRoot(_library.GetRoots().Single());

        var works = _library.ListWorks();
        Assert.Contains(works, w => w.SourcePath == @"60_music\架空アルバム" && w.Unit == WorkUnit.Folder);
        Assert.DoesNotContain(works, w => w.SourcePath.StartsWith(@"60_music\架空アルバム\", StringComparison.Ordinal));
        Assert.Null(_library.GetFolderPolicies().Own(_rootId, "60_music")); // 設定がすべて空なら消える
    }

    [Fact]
    public void NameHistory_IsStillRecorded_WhenRenamed()
    {
        // v0.70.0: 「前の名前に戻す」はなくしたが、名前を変えた記録は DB に残す（画面には出さない）
        var work = _library.ListWorks().Single(w => w.SourcePath == @"10_video\星見サークル; 夜明けの記録.mp4");
        Assert.Null(_library.ApplyName(work, _library.GetRoots(), "星見サークル - 夜明けの記録"));

        var renamed = _library.ListWorks().Single(w => w.Id == work.Id);
        Assert.Equal("星見サークル; 夜明けの記録.mp4", renamed.PreviousName);
        Assert.Equal("星見サークル - 夜明けの記録.mp4", Assert.Single(_library.GetNameHistory(renamed)).NewName);
        Assert.Contains(_journal.ReadAll(), e => e.Operation == "rename" && e.State == "done");
    }

    [Fact]
    public void RevertName_IsGone()
    {
        Assert.Null(typeof(ShellViewModel).GetProperty("RevertNameCommand"));
        Assert.Null(typeof(LibraryService).GetMethod("RevertName"));
        Assert.Null(typeof(WorkRow).GetProperty("PreviousName"));
    }
}
