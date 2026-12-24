using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 開いている本（ほかのタブ・分けた窓・小さいビューア・スマホ）の入ったフォルダーも、消す・移す・名前を変えられる。
/// Windows は、中のファイルが 1 つでも開いているフォルダーを動かさせない（<see cref="HeldFiles"/>）。
/// </summary>
public sealed class HeldFilesTests : IDisposable
{
    private const string Author = @"30_manga\架空作者M";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string Root => _temp.Combine("E", "デモライブラリ");

    /// <summary>4 巻をまとめた漫画・zip・PDF が 1 つの作者のフォルダーに入ったライブラリ。</summary>
    private LibraryService Library()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin { Holding = _temp.Combine("E", "ごみ箱") }, new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        Assert.Equal(Root, DemoLibrary.Create(_temp.Combine("E")));
        for (var v = 1; v <= 4; v++)
            DemoLibrary.AddComic(Root, $@"{Author}\架空の長編 第{v}巻.zip", 200 + v);
        DemoLibrary.AddComic(Root, $@"{Author}\架空の読み切り.zip", 210);
        File.Copy(Path.Combine(Root, @"30_manga\架空作者 (架空サークル)\架空の画集.pdf"), Path.Combine(Root, Author, "架空の設定集.pdf"));
        var longAgo = DateTime.UtcNow.AddDays(-10);
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, Author)))
        {
            File.SetCreationTimeUtc(file, longAgo);
            File.SetLastWriteTimeUtc(file, longAgo);
        }
        library.RegisterFolder(Root, addToBuiltinMedia: true);
        var root = library.GetRoots().Single();
        library.ScanRoot(root);
        foreach (var media in library.GetMediaDefinitions().Where(m => m.OpenAs == MediaKind.Manga))
            library.SetMediaMergeVolumes(media.Id, true);
        library.MergeVolumes([.. library.PlanVolumeMerges(root, [Author]).Select(plan => (root, plan))], null, CancellationToken.None);
        library.ScanRoot(root);
        return library;
    }

    private static IPageSource Open(LibraryService library, WorkSummary work)
    {
        var (source, error) = library.OpenBook(work, library.GetRoots());
        Assert.True(source is not null, error);
        return source;
    }

    private static void Read(IPageSource book)
    {
        for (var page = 0; page < book.Pages.Count; page++)
        {
            if (book is IRenderedPageSource rendered)
                Assert.NotNull(rendered.RenderPage(page, 200));
            else
                Assert.NotEmpty(book.ReadPage(page));
        }
    }

    [Fact]
    public void FolderWithOpenBooks_IsRenamed_AndTheBooksReadOn()
    {
        var library = Library();
        var works = library.ListWorks().Where(w => w.SourcePath.StartsWith(Author + @"\", StringComparison.Ordinal)).ToList();
        Assert.Equal([WorkUnit.File, WorkUnit.File, WorkUnit.Folder], works.Select(w => w.Unit).Order());
        List<IPageSource> books = [.. works.Select(w => Open(library, w))];
        try
        {
            books.ForEach(Read);
            Assert.Null(library.RenameFolder(library.GetRoots().Single().Root.Id, Author, "架空作者N", library.GetRoots()));
            Assert.False(Directory.Exists(Path.Combine(Root, Author)));
            books.ForEach(Read); // 動かした先で読み続ける
            Assert.Null(library.RenameFolder(library.GetRoots().Single().Root.Id, @"30_manga\架空作者N", "架空作者M", library.GetRoots()));
            books.ForEach(Read);
        }
        finally
        {
            books.ForEach(b => b.Dispose());
        }
    }

    [Fact]
    public void OpenVolumes_AreRecycled_RestoredAndMoved()
    {
        var library = Library();
        var roots = library.GetRoots();
        var work = library.ListWorks().Single(w => w.SourcePath.StartsWith(Author + @"\", StringComparison.Ordinal) && w.Unit == WorkUnit.Folder);
        using var book = Open(library, work);
        Read(book);

        var since = DateTime.UtcNow.AddSeconds(-1);
        var plan = library.PlanDelete(work, roots);
        Assert.Null(library.Recycle(work, plan));
        Assert.False(Directory.Exists(Path.Combine(Root, work.SourcePath)));
        Assert.Throws<ReadingException>(() => book.ReadPage(0)); // 消した本のページは、読めないと知らせる

        Assert.Null(library.Unrecycle(work, plan, since));
        Read(book);

        Assert.Null(library.MoveWorkTo(work, roots.Single().Root.Id, "30_manga", roots, busy: false).Error);
        Assert.True(Directory.Exists(Path.Combine(Root, "30_manga", Path.GetFileName(work.SourcePath))));
        Read(book);
    }

    /// <summary>手放している間に中身が替わったファイルは読まない（ZIP の目録と合わない中身を、ページとして出さない）。</summary>
    [Fact]
    public void FileReplacedWhileLetGo_IsNotRead()
    {
        var folder = Directory.CreateDirectory(_temp.Combine("本")).FullName;
        var path = Path.Combine(folder, "a.bin");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        using var file = FileRangeStream.Whole(path);
        Assert.Equal(1, file.ReadByte());
        HeldFiles.While([folder], () => true);
        Assert.Equal(2, file.ReadByte());
        HeldFiles.While([folder], () =>
        {
            File.WriteAllBytes(path, [9, 9, 9, 9, 9]);
            return true;
        });
        Assert.Throws<IOException>(() => file.ReadByte());
    }

    /// <summary>フォルダーを動かしている間に読んだら、動かし終わるまで待って、動かした先で読む。</summary>
    [Fact]
    public async Task ReadDuringTheMove_Waits()
    {
        var folder = Directory.CreateDirectory(_temp.Combine("元")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), [1, 2, 3, 4]);
        using var file = FileRangeStream.Whole(Path.Combine(folder, "a.bin"));
        using ManualResetEventSlim started = new(), go = new();
        var move = Task.Run(() => HeldFiles.While([folder], () =>
        {
            started.Set();
            go.Wait(TimeSpan.FromSeconds(20));
            HeldFiles.MoveFolder(folder, _temp.Combine("先"));
            return true;
        }));
        Assert.True(started.Wait(TimeSpan.FromSeconds(20)));
        var read = Task.Run(() => file.ReadByte());
        await Task.Delay(100);
        Assert.False(read.IsCompleted);
        go.Set();
        await move;
        Assert.Equal(1, await read);
        Assert.False(Directory.Exists(folder));
    }
}
