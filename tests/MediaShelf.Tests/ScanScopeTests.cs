using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-12 ユーザー指示「あくまでも走査するのは各メディアで登録したフォルダかつ有効なメディアのみとしてください」:
/// 走査は隠していないメディアの対象フォルダーと新着の整理（受信箱のフォルダー・@tmp）だけ。範囲の外の作品はライブラリから外す。
/// フォルダー・ファイル名はすべて架空。
/// </summary>
public sealed class ScanScopeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public ScanScopeTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        foreach (var relative in new[] { @"1_movie\架空の映画.mp4", @"8_backup\架空の映画.mp4", @"9_other\架空の写真.jpg", @"2_photo\架空の写真.jpg" })
            Write(relative);
        _library.RegisterFolder(_rootPath, addToBuiltinMedia: false); // 今の登録のしかた（メディアの対象として足す）
    }

    public void Dispose() => _temp.Dispose();

    private RootStatus Root => Assert.Single(_library.GetRoots());

    private void Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private IReadOnlyList<string> Paths() => _library.ListWorks().Select(w => w.SourcePath).Order(StringComparer.Ordinal).ToList();

    private MediaDefinition Media(string name, MediaKind kind, string ext, string folder) =>
        _library.AddMediaDefinition(name, "", kind, [ext], [new MediaFolder(Root.Root.Id, folder)], null);

    [Fact]
    public void WithoutMediaFolders_TheWholeRootIsScanned()
    {
        _library.ScanRoot(Root);

        Assert.Equal(4, Paths().Count);
    }

    [Fact]
    public void OnlyTheFoldersOfShownMediaAreScanned_AndWorksOutsideAreRemoved()
    {
        _library.ScanRoot(Root); // 前の版: ルート全体を取り込んでいた
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");
        var hidden = Media("架空の画像", MediaKind.Image, ".jpg", "2_photo");
        _store.UpdateMediaDefinition(hidden.Id, hidden.Name, hidden.Icon, hidden: true);

        _library.ScanRoot(Root);

        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
        Assert.True(File.Exists(Path.Combine(_rootPath, @"8_backup\架空の映画.mp4"))); // ファイルはそのまま
    }

    [Fact]
    public void InboxFoldersAndTmpAreScanned()
    {
        Write(@"@tmp\架空の新着.mp4");
        Write(@"7_inbox\架空の受信.mp4");
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");
        _library.SetFolderSetting(new FolderSetting(Root.Root.Id, "7_inbox", FolderHandling.Inbox, null));

        _library.ScanRoot(Root);

        Assert.Equal([@"1_movie\架空の映画.mp4", @"7_inbox\架空の受信.mp4", @"@tmp\架空の新着.mp4"], Paths());
    }

    [Fact]
    public void ScanningAFolderOutsideTheScope_DoesNotAddIt()
    {
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");

        _library.ScanFolders(Root, ["8_backup"]);
        _library.ScanFolders(Root, [""]);

        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
    }

    [Fact]
    public void RemoveWorksOutsideScope_CleansUpWithoutScanning()
    {
        _library.ScanRoot(Root);
        Media("架空の動画", MediaKind.Video, ".mp4", "1_movie");

        Assert.Equal(3, _library.RemoveWorksOutsideScope());
        Assert.Equal([@"1_movie\架空の映画.mp4"], Paths());
    }
}
