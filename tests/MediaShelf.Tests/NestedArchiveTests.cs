using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;
using static MediaShelf.Tests.TestArchives;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-29: 巻ごとの書庫をまとめた書庫（書庫の中の書庫）を 1 冊として読む（ADR 0010。ユーザー「これを開けない」:
/// 第01〜04巻の RAR を無圧縮で 1 つにまとめた RAR）。外側に画像がなく中に書庫があるときだけ、中の書庫を一時フォルダーに取り出して読む。
/// 書庫は <see cref="TestArchives"/> と System.IO.Compression で作る架空のもの。
/// </summary>
public sealed class NestedArchiveTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static byte[] Png(int width, int height)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, new byte[width * height], width);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Text8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static string Slashed(string path) => path.Replace('\\', '/');

    private static string Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>書いた書庫のバイト列（書いたファイルは消す。外側の書庫に入れる巻に使う）。</summary>
    private static byte[] Take(string path)
    {
        var bytes = File.ReadAllBytes(path);
        File.Delete(path);
        return bytes;
    }

    private string Part(string extension) => _temp.Combine("parts", Guid.NewGuid().ToString("N") + extension);

    /// <summary>第 volume 巻の RAR（「第n巻/1.png」…。中身は「v巻pページ」の文字列）。</summary>
    private byte[] RarVolume(int volume, int pages, bool rar5 = false)
    {
        var entries = Enumerable.Range(1, pages).Select(p => Text($@"第{volume}巻\{p}.png", $"v{volume}p{p}")).ToList();
        return Take(rar5 ? Rar5(Part(".rar"), entries) : Rar(Part(".rar"), entries));
    }

    private static byte[] Zip(params (string Name, byte[] Data)[] files)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, data) in files)
            {
                using var entry = zip.CreateEntry(name).Open();
                entry.Write(data);
            }
        }
        return memory.ToArray();
    }

    // ---- ビューアのページ ----

    [Fact]
    public void Bundle_IsReadAsOneBook_InTheNaturalOrderOfTheVolumes_AndTheCopiesAreRemovedWhenClosed()
    {
        var bundle = Rar(_temp.Combine("架空の本 1-10巻.rar"),
        [
            new("架空の本 第10巻.rar", RarVolume(10, 1)),
            new("架空の本 第2巻.rar", RarVolume(2, 2, rar5: true)),
            Text("読んでね.txt", "x"),
            new("架空の本 第1巻.cbz", Zip(("2.png", Bytes("v1p2")), ("1.png", Bytes("v1p1")))),
            new("架空の本 第3巻.7z", Take(SevenZip(Part(".7z"), SevenZipFixture.Solid))),
        ]);
        var original = File.ReadAllBytes(bundle);
        var cache = _temp.Combine("cache");

        var source = Assert.IsType<NestedArchivePageSource>(BookArchive.Open(bundle, cacheRoot: cache));
        Assert.Equal(4, source.Volumes);
        Assert.Equal(
        [
            "架空の本 第1巻.cbz › 1.png",
            "架空の本 第1巻.cbz › 2.png",
            "架空の本 第2巻.rar › 第2巻/1.png",
            "架空の本 第2巻.rar › 第2巻/2.png",
            "架空の本 第3巻.7z › 架空の本/1.png",
            "架空の本 第3巻.7z › 架空の本/2.png",
            "架空の本 第3巻.7z › 架空の本/3.jpg",
            "架空の本 第3巻.7z › 架空の本/10.png",
            "架空の本 第10巻.rar › 第10巻/1.png",
        ], source.Pages.Select(Slashed));
        Assert.Equal("v10p1", Text8(source.ReadPage(8))); // 後ろから
        Assert.Equal("v1p1", Text8(source.ReadPage(0)));
        Assert.Equal("v2p2", Text8(source.ReadPage(3)));
        Assert.Equal(Repeat("page 3|", 24), source.ReadPage(6)); // ソリッドの 7z の巻も
        Assert.Equal(Repeat("page 1|", 24), source.ReadPage(4));
        Assert.NotEmpty(Directory.GetFileSystemEntries(cache)); // 開いている間は、取り出した巻を一時フォルダーに置く

        source.Dispose();
        Assert.Empty(Directory.GetFileSystemEntries(cache));
        Assert.Throws<ObjectDisposedException>(() => source.ReadPage(0));
        Assert.Equal(original, File.ReadAllBytes(bundle)); // 元のファイルは変えない
    }

    public static TheoryData<string> Outers => ["zip", "rar4-solid", "rar5", "rar5-solid"];

    [Theory]
    [MemberData(nameof(Outers))]
    public void BundlesInZipAndRar5_AndSolidBundles_AreReadToo(string outer)
    {
        RarEntry[] volumes = [new("第2巻.zip", Zip(("1.png", Bytes("v2p1")))), new("第1巻.rar", RarVolume(1, 2, rar5: true))];
        var path = _temp.Combine(outer, outer == "zip" ? "まとめ.zip" : "まとめ.rar");
        var bundle = outer switch
        {
            "zip" => Write(path, Zip(volumes.Select(v => (v.Name, v.Data)).ToArray())),
            "rar4-solid" => Rar(path, volumes, solid: true),
            "rar5" => Rar5(path, volumes),
            _ => Rar5(path, volumes, solid: true),
        };
        var cache = _temp.Combine("cache");

        using (var source = BookArchive.Open(bundle, cacheRoot: cache))
            Assert.Equal(["v1p1", "v1p2", "v2p1"], Enumerable.Range(0, source.Pages.Count).Select(i => Text8(source.ReadPage(i))));
        Assert.Empty(Directory.GetFileSystemEntries(cache));
    }

    [Fact]
    public void UnreadableVolumes_AreSkipped_AndAnArchiveInsideAVolumeIsNotRead()
    {
        var onlyAnArchive = Take(Rar(Part(".rar"), [new("中の中.rar", RarVolume(9, 1))]));
        var cache = _temp.Combine("cache");
        var bundle = Rar(_temp.Combine("いろいろ.rar"),
        [
            new("1 鍵.rar", RarVolume(1, 1), Encrypted: true), // パスワード付き（外側の目録で分かる）: 取り出さない
            new("2 隠す.rar", Take(Rar(Part(".rar"), [Text("1.png", "a")], encryptedHeaders: true))), // 名前まで隠した巻
            new("3 壊れた.rar", Bytes("not an archive")),
            new("4 書庫だけ.rar", onlyAnArchive), // 巻の中の書庫は読まない（1 段だけ）
            new("5 読める.rar", RarVolume(5, 2)),
            new("6 空.zip", []),
        ]);

        using (var source = Assert.IsType<NestedArchivePageSource>(BookArchive.Open(bundle, cacheRoot: cache)))
        {
            Assert.Equal(1, source.Volumes);
            Assert.Equal(["5 読める.rar › 第5巻/1.png", "5 読める.rar › 第5巻/2.png"], source.Pages.Select(Slashed));
        }

        // 読める巻が 1 つもない: 最初の理由を添えて知らせる
        var none = Rar(_temp.Combine("読めない.rar"), [new("1 壊れた.rar", Bytes("not an archive")), new("2 書庫だけ.rar", onlyAnArchive)]);
        Assert.Equal("RAR の中の書庫を読めません（「1 壊れた.rar」: RAR が壊れているため読めません）",
            Assert.Throws<ReadingException>(() => BookArchive.Open(none, cacheRoot: cache)).Message);
        Assert.Empty(Directory.GetFileSystemEntries(cache));
    }

    [Fact]
    public void ArchivesWithImages_AndBundlesOfOtherThings_AreTreatedAsBefore()
    {
        var cache = _temp.Combine("cache");

        // 画像の入った書庫は今までどおり（中の書庫は見ない）
        var withImage = Rar(_temp.Combine("画像もある.rar"), [Text("表紙.png", "cover"), new("おまけ.rar", RarVolume(1, 3))]);
        using (var source = BookArchive.Open(withImage, cacheRoot: cache))
        {
            Assert.IsType<ArchivePageSource>(source);
            Assert.Equal(["表紙.png"], source.Pages);
        }

        // 音声の書庫をまとめた書庫: 最初の巻に画像がないので、今までどおりの理由で開かない（既定のアプリで開く）
        var voices = Rar(_temp.Combine("架空の音声集.rar"),
            [new("1.zip", Zip(("01.mp3", Bytes("a")))), new("2.rar", Take(Rar(Part(".rar"), [Text("01.mp3", "b")])))]);
        Assert.Equal("RAR の中に画像がありません", Assert.Throws<ReadingException>(() => BookArchive.Open(voices, cacheRoot: cache)).Message);
        var zipped = Write(_temp.Combine("架空の音声集.zip"), Zip(("1.zip", Zip(("01.mp3", Bytes("a"))))));
        Assert.Equal("ZIP の中に画像がありません", Assert.Throws<ReadingException>(() => BookArchive.Open(zipped, cacheRoot: cache)).Message);
        Assert.Empty(Directory.GetFileSystemEntries(cache));
    }

    [Fact]
    public void Cover_IsTheFirstImageOfTheFirstVolume()
    {
        var cache = _temp.Combine("cache");
        var bundle = Rar(_temp.Combine("まとめ.rar"),
            [new("第2巻.rar", RarVolume(2, 1)), new("第1巻.zip", Zip(("02.png", Bytes("v1p2")), ("01.png", Bytes("v1p1"))))]);

        Assert.Equal("v1p1", Text8(BookArchive.ReadFirstImage(bundle, 1024, cache)!));
        Assert.Empty(Directory.GetFileSystemEntries(cache)); // 取り出した巻はすぐ消す
        var noImages = Rar(_temp.Combine("文字だけ.rar"), [new("a.rar", Take(Rar(Part(".rar"), [Text("a.txt", "x")])))]);
        Assert.Null(BookArchive.ReadFirstImage(noImages, 1024, cache));

        // 最初の巻が壊れていれば次の巻の表紙（走査と同じ）。どの巻も壊れていれば読めない
        var broken = Rar(_temp.Combine("壊れた巻.rar"), [new("第1巻.rar", Bytes("not an archive")), new("第2巻.rar", RarVolume(2, 1))]);
        Assert.Equal("v2p1", Text8(BookArchive.ReadFirstImage(broken, 1024, cache)!));
        var allBroken = Rar(_temp.Combine("全部壊れた.rar"), [new("第1巻.rar", Bytes("not an archive")), new("第2巻.rar", Bytes("not either"))]);
        Assert.Throws<InvalidDataException>(() => BookArchive.ReadFirstImage(allBroken, 1024, cache));
        Assert.Empty(Directory.GetFileSystemEntries(cache));
    }

    // ---- 走査 ----

    [Fact]
    public void Inspector_LooksIntoTheFirstVolume_OnlyWhenThereAreNoImages_AndRemembersIt()
    {
        var temp = _temp.Combine("inspect");
        var inspector = new ZipInspector(temp);
        var bundle = Rar(_temp.Combine("まとめ.rar"),
        [
            new("第2巻.rar", RarVolume(2, 3)), new("第1巻.zip", Zip(("1.png", Bytes("a")), ("説明.txt", Bytes("b")))), Text("読んでね.txt", "x"),
        ]);

        var summary = inspector.Inspect(bundle);
        Assert.Equal((3, 0), (summary.Total, summary.Images));
        Assert.Equal((2, 1), (summary.Inner!.Total, summary.Inner.Images)); // 名前の自然順で最初の巻（第1巻）
        Assert.Equal(1, inspector.InnerReads);
        Assert.Empty(Directory.GetFileSystemEntries(temp));

        // 2 回目の走査では取り出し直さない。ファイルが変わったら見直す
        Assert.Equal(summary, inspector.Inspect(bundle));
        Assert.Equal(1, inspector.InnerReads);
        File.SetLastWriteTimeUtc(bundle, DateTime.UtcNow.AddMinutes(-5));
        Assert.Equal(summary, inspector.Inspect(bundle));
        Assert.Equal(2, inspector.InnerReads);

        // 画像の入った書庫・中に書庫のない書庫は中を見ない
        Assert.Null(inspector.Inspect(Rar(_temp.Combine("画像もある.rar"), [Text("1.png", "a"), new("おまけ.rar", RarVolume(1, 1))])).Inner);
        Assert.Null(inspector.Inspect(Rar(_temp.Combine("音声.rar"), [Text("01.mp3", "a")])).Inner);
        Assert.Equal(2, inspector.InnerReads);

        // 最初の巻が壊れていれば次の巻を見る
        var broken = Rar(_temp.Combine("壊れた巻.rar"), [new("第1巻.rar", Bytes("not an archive")), new("第2巻.rar", RarVolume(2, 2))]);
        Assert.Equal(2, inspector.Inspect(broken).Inner!.Images);
        Assert.Empty(Directory.GetFileSystemEntries(temp));
    }

    /// <summary>画像の巻をまとめた RAR と、ゲームの ZIP をまとめた RAR を置いて走査する。</summary>
    private (LibraryService Library, string Root) ScannedLibrary()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var root = _temp.Combine("E", "Library");
        Rar(Path.Combine(root, @"30_manga\架空の本 1-2巻.rar"),
        [
            new("架空の本 第2巻.rar", Take(Rar(Part(".rar"), [new(@"第2巻\1.png", Png(12, 8))]))),
            new("架空の本 第1巻.rar", Take(Rar(Part(".rar"), [new(@"第1巻\1.png", Png(8, 12)), new(@"第1巻\2.png", Png(12, 8))]))),
        ]);
        Rar(Path.Combine(root, @"50_game\架空のゲーム集.rar"),
        [
            new("ゲーム1.zip", Zip(("Game.exe", Bytes("NOT-A-REAL-EXE")), ("data.bin", Bytes("x")))),
            new("ゲーム2.zip", Zip(("Game.exe", Bytes("NOT-A-REAL-EXE")))),
        ]);
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector(_temp.Combine("inspect"))));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        return (library, root);
    }

    [Fact]
    public void Scan_MakesABookOfABundleOfImageVolumes_WithTheCoverOfTheFirstVolume()
    {
        var (library, root) = ScannedLibrary();
        var works = library.ListWorks().ToDictionary(w => w.SourcePath);

        var book = works[@"30_manga\架空の本 1-2巻.rar"];
        Assert.Equal((MediaKind.Manga, "画像中心の書庫をまとめた RAR", ThumbnailMode.ZipFirstImage, false),
            (book.Kind, book.Reason, book.ThumbnailMode, book.NeedsReview));
        // ゲームの書庫をまとめた書庫は今までどおり（要確認）
        var games = works[@"50_game\架空のゲーム集.rar"];
        Assert.Equal(("中身が画像中心でない RAR", true), (games.Reason, games.NeedsReview));

        // サムネイルは第 1 巻の 1 ページ目（縦長）
        var thumbnail = new ThumbnailService(_temp.Combine("thumbs"), new NoShell()).Load(book, root);
        Assert.NotNull(thumbnail);
        Assert.True(thumbnail.PixelHeight > thumbnail.PixelWidth);
    }

    // ---- アプリ ----

    [Fact]
    public void FromTheLibrary_AndFromExplorer_ABundleOpensInTheViewerAsOneBook() => UiThread.Run(async () =>
    {
        var (library, _) = ScannedLibrary();
        var opener = new Opener(OpenResult.SelfAssociated); // 既定のアプリが MediaShelf
        var shell = TestShell.Flat(new ShellViewModel(library, opener, new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell = TestShell.ShowAllMedia(shell);
        await shell.AddArchiveFormatsOnceAsync();
        shell.Reload();

        var book = shell.Works.Single(w => w.Title == "架空の本 1-2巻");
        Assert.True(ShellViewModel.CanOpenInApp(book.Work));
        await shell.OpenCommand.ExecuteAsync(book);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.Equal(3, viewer.PageCount);
        shell.CloseViewerCommand.Execute(null);

        // ライブラリの外のファイル（ユーザーのファイルと同じ形: 巻の RAR を無圧縮でまとめた RAR）
        var loose = Rar(_temp.Combine("外", "架空の本 01-04巻.rar"),
            [.. Enumerable.Range(1, 4).Select(v => new RarEntry($"架空の本 第{v:00}巻.rar", Take(Rar(Part(".rar"), [new($@"第{v:00}巻\001.png", Png(4, 6))]))))]);
        await shell.OpenFileAsync(loose);
        viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.Equal(4, viewer.PageCount);
        shell.CloseViewerCommand.Execute(null);
        Assert.Empty(opener.Opened); // 既定のアプリには回さない
    });

    private sealed class NoShell : IShellThumbnailProvider
    {
        public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly) => null;
    }

    private sealed class Opener(OpenResult result = OpenResult.Opened) : IFileOpener
    {
        public List<string> Opened { get; } = [];

        public OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return result;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
