using System.IO;
using System.IO.Compression;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
using MediaShelf.App.Services;
using MediaShelf.Data;
using MediaShelf.Remote.Shelf;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>公開フォルダーの中の書庫・PDF を、棚に入っていなくてもスマホのビューアで開く（2026-12-16 ユーザー希望「PCデータを閲覧したい」）。名前はすべて架空。</summary>
public sealed class PhoneBookFilesTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static readonly byte[] Page = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    private static byte[] ZipBytes(params (string Name, byte[] Data)[] entries)
    {
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in entries)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(data);
            }
        return stream.ToArray();
    }

    private string Put(string relative, byte[] data)
    {
        var path = _temp.Combine("E", relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private LibraryShelf OpenShelf(Action<LibraryService>? prepare = null)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        prepare?.Invoke(library);
        return new LibraryShelf(library, database, AppComposition.CreateThumbnails(_temp.Combine("data")), _temp.Combine("cache"));
    }

    [Fact]
    public async Task ArchivesAndPdfsOpenWithoutBeingOnTheShelf()
    {
        var zip = Put(@"ダウンロード\架空の本.zip", ZipBytes(("2.jpg", [.. Page, 2]), ("10.jpg", [.. Page, 10]), ("1.jpg", [.. Page, 1]), ("説明.txt", [1])));
        var pdf = Put(@"ダウンロード\架空の説明書.pdf", DemoLibrary.Pdf(2, 7));
        var bundle = Put(@"ダウンロード\架空のまとめ.zip", ZipBytes(("第1巻.zip", ZipBytes(("1.jpg", Page), ("2.jpg", Page))), ("第2巻.zip", ZipBytes(("1.jpg", Page)))));
        var broken = Put(@"ダウンロード\壊れた本.zip", [1, 2, 3]);
        using (var shelf = OpenShelf())
        {
            IBookFiles books = shelf;
            Assert.Equal([true, true, true, true, false, false], new[] { "a.zip", "a.CBR", "a.7z", "a.pdf", "a.txt", "a.part2.rar" }.Select(books.CanOpen));
            Assert.Null(books.WorkOf(zip));

            var book = books.Open(zip)!;
            Assert.Equal(3, book.Pages.Count);
            Assert.Equal([[.. Page, 1], [.. Page, 2], [.. Page, 10]], new[] { await books.PageAsync(zip, 0, default), await books.PageAsync(zip, 1, default), await books.PageAsync(zip, 2, default) });
            Assert.Null(await books.PageAsync(zip, 3, default));

            Assert.Equal(2, books.Open(pdf)!.Pages.Count);
            Assert.Equal([0xFF, 0xD8], (await books.PageAsync(pdf, 1, default))!.Take(2)); // 描いて JPEG にしたもの
            Assert.Equal([(0, 2), (2, 1)], books.Open(bundle)!.Volumes.Select(v => (v.First, v.Count)));
            Assert.Null(books.Open(broken));
        }
        File.Delete(zip); // 閉じたら、ファイルをつかんだままにしない
        Assert.False(File.Exists(zip));
    }

    [Fact]
    public async Task AReplacedFileIsReadAgain()
    {
        var zip = Put(@"ダウンロード\架空の本.zip", ZipBytes(("1.jpg", Page)));
        using var shelf = OpenShelf();
        IBookFiles books = shelf;
        var before = books.Open(zip)!;
        File.Move(zip, zip + ".old"); // 開いている間も、名前を変えられる
        Put(@"ダウンロード\架空の本.zip", ZipBytes(("1.jpg", [.. Page, 9]), ("2.jpg", Page)));
        var after = books.Open(zip)!;
        Assert.Equal((1, 2), (before.Pages.Count, after.Pages.Count));
        Assert.NotEqual(before.Version, after.Version);
        Assert.Equal([.. Page, 9], await books.PageAsync(zip, 0, default));
    }

    [Fact]
    public void ABookOnTheShelfKeepsItsShelfId()
    {
        var path = Put(@"Library\30_manga\架空の漫画.zip", ZipBytes(("1.jpg", Page), ("2.jpg", Page), ("3.jpg", Page)));
        using var shelf = OpenShelf(library =>
        {
            library.AddRoot(_temp.Combine("E", "Library"));
            library.ScanRoot(library.GetRoots().Single());
        });
        var work = Assert.Single(shelf.Works());
        Assert.Equal(work.Id, shelf.WorkOf(path));
        Assert.Equal(work.Id, shelf.WorkOf(path.ToUpperInvariant()));
        Assert.Null(shelf.WorkOf(Path.Combine(Path.GetDirectoryName(path)!, "ほかの本.zip")));
    }

    /// <summary>メディア別のいちばん上：公開フォルダーに足していなくても、隠していないメディアが対象フォルダーつきで並ぶ。棚のフォルダーと同じ番号なので、そのままたどれる。</summary>
    [Fact]
    public async Task TheMedia_AreListedWithTheirFolders()
    {
        Put(@"Library\30_manga\架空の漫画.zip", ZipBytes(("1.jpg", Page)));
        using var shelf = OpenShelf(library =>
        {
            library.AddRoot(_temp.Combine("E", "Library"));
            library.ScanRoot(library.GetRoots().Single());
        });
        var media = shelf.Media();
        Assert.NotEmpty(media);
        Assert.All(media, m => Assert.NotEmpty(m.Folders));
        var manga = media.First(m => m.Kind == "manga");
        var work = Assert.Single(shelf.Works());
        Assert.Contains(manga.Folders, f => MediaShelf.Remote.Shelf.ShelfService.InFolder(work, f));
        Assert.Null(await shelf.MediaCoverAsync("ない架空のメディア", default));
    }
}
