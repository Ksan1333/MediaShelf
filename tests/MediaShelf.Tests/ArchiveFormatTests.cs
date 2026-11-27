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
/// 2026-11-28: RAR・7z の書庫を ZIP と同じに読む（ADR 0009。ユーザー「MediaShelfってrarひらけない？」→「すすめて」）。
/// 画像の書庫はアプリのビューアで読み、ゲーム・音声の RAR・7z は展開・再生せずに既定のアプリで開く。
/// 書庫は <see cref="TestArchives"/> の架空のもの。
/// </summary>
public sealed class ArchiveFormatTests : IDisposable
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

    private static byte[] ReadAll(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static string NameOf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string Slashed(string path) => path.Replace('\\', '/');

    // ---- 形式 ----

    [Theory]
    [InlineData("架空.zip", ArchiveFormat.Zip)]
    [InlineData("架空.CBZ", ArchiveFormat.Zip)]
    [InlineData("架空.rar", ArchiveFormat.Rar)]
    [InlineData("架空.cbr", ArchiveFormat.Rar)]
    [InlineData("架空.7z", ArchiveFormat.SevenZip)]
    [InlineData("架空.CB7", ArchiveFormat.SevenZip)]
    [InlineData("架空.part.rar", ArchiveFormat.Rar)]
    [InlineData("架空の第2部.rar", ArchiveFormat.Rar)]
    [InlineData("架空.part1.rar", ArchiveFormat.None)] // 分割された RAR の一部は、1 つだけでは中身がそろわない
    [InlineData("架空.PART02.cbr", ArchiveFormat.None)]
    [InlineData("架空.lzh", ArchiveFormat.None)]
    public void Format_ComesFromTheExtension_AndAPartOfASplitRarIsNotAnArchive(string name, ArchiveFormat expected)
    {
        Assert.Equal(expected, ArchiveFormats.Of(name));
        Assert.Equal(expected == ArchiveFormat.None ? FileCategory.Other : FileCategory.Archive, FileClassifier.Classify(name));
    }

    [Fact]
    public void Detect_ReadsTheContent_ForArchivesWithTheWrongExtension()
    {
        var rarAsCbz = Rar(_temp.Combine("RAR の中身.cbz"), [Text("1.png", "a")]);
        var zipAsCbr = _temp.Combine("ZIP の中身.cbr");
        using (var zip = ZipFile.Open(zipAsCbr, ZipArchiveMode.Create))
            zip.CreateEntry("1.png");
        var sevenZipAsRar = SevenZip(_temp.Combine("7z の中身.rar"), SevenZipFixture.NonSolid);
        var broken = _temp.WriteFile("壊れた.7z", "not an archive");
        var rarAsText = Rar(_temp.Combine("架空のメモ.txt"), [Text("1.png", "a")]);

        Assert.Equal(ArchiveFormat.Rar, ArchiveFormats.Detect(rarAsCbz));
        Assert.Equal(ArchiveFormat.Zip, ArchiveFormats.Detect(zipAsCbr));
        Assert.Equal(ArchiveFormat.SevenZip, ArchiveFormats.Detect(sevenZipAsRar));
        Assert.Equal(ArchiveFormat.SevenZip, ArchiveFormats.Detect(broken)); // 印が分からなければ拡張子で
        Assert.Equal(ArchiveFormat.Rar, ArchiveFormats.Detect(_temp.Combine("ない.rar")));
        Assert.Equal(ArchiveFormat.None, ArchiveFormats.Detect(rarAsText)); // 書庫の拡張子でなければ中身は見ない
        Assert.Equal(("RAR", "7z", "ZIP"), (ArchiveFormats.Label("a.CBR"), ArchiveFormats.Label("a.cb7"), ArchiveFormats.Label("a.zip")));
    }

    // ---- 読み取り ----

    public static TheoryData<string> Kinds => ["rar4", "rar4-solid", "rar5", "rar5-solid", "7z", "7z-solid"];

    /// <summary>架空の本/1.png・2.png（中身は Repeat("page 1|", 24) など）の入った書庫を、形式ごとに作る（7z のソリッドはほかのファイルも入る）。</summary>
    private string Book(string kind)
    {
        RarEntry[] entries = [new(@"架空の本\1.png", Repeat("page 1|", 24)), new(@"架空の本\2.png", Repeat("page 2|", 24))];
        var path = _temp.Combine(kind, "架空の本" + (kind.StartsWith("7z", StringComparison.Ordinal) ? ".7z" : ".rar"));
        return kind switch
        {
            "rar4" => Rar(path, entries),
            "rar4-solid" => Rar(path, entries, solid: true),
            "rar5" => Rar5(path, entries),
            "rar5-solid" => Rar5(path, entries, solid: true),
            "7z" => SevenZip(path, SevenZipFixture.NonSolid),
            _ => SevenZip(path, SevenZipFixture.Solid),
        };
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Reader_ListsTheFiles_AndReadsThemInAnyOrder(string kind)
    {
        using var reader = ArchiveReader.Open(Book(kind));

        Assert.Equal(kind.EndsWith("solid", StringComparison.Ordinal), reader.IsSolid);
        var one = reader.Items.Single(i => i.Name == "1.png");
        var two = reader.Items.Single(i => i.Name == "2.png");
        Assert.Equal(("架空の本/1.png", 168L), (Slashed(one.FullName), one.Length));
        Assert.DoesNotContain(reader.Items, i => i.Name == "架空の本"); // フォルダーは入れない
        Assert.All(reader.Items, i => Assert.False(i.Encrypted)); // 7z の空のファイルも「パスワード付き」にしない

        // 後ろから・同じものを 2 回（ソリッドの書庫は先頭から読み直す）
        foreach (var item in new[] { two, one, two })
        {
            using var stream = reader.OpenItem(item);
            Assert.Equal(Repeat(item == one ? "page 1|" : "page 2|", 24), ReadAll(stream));
        }

        // 並びの順に全部（読まずに次へ進んでもよい）
        var read = reader.InOrder().Select(x => (x.Item.Name, Bytes: x.Item.Name == "2.png" ? ReadAll(x.Content) : null)).ToList();
        Assert.Equal(reader.Items.Select(i => i.Name), read.Select(r => r.Name));
        Assert.Equal(Repeat("page 2|", 24), read.Single(r => r.Name == "2.png").Bytes);
    }

    [Theory]
    [InlineData("rar4-solid")]
    [InlineData("7z-solid")]
    public void InOrder_CanStopHalfway_AndClosingReleasesTheFile(string kind)
    {
        var path = Book(kind);
        using (var reader = ArchiveReader.Open(path))
        {
            foreach (var (item, content) in reader.InOrder())
            {
                if (item.Length == 0)
                    continue; // 7z の先頭は空のファイル
                Assert.Equal(1, content.Read(new byte[1]));
                break; // 読みかけでやめる
            }
            using var last = reader.OpenItem(reader.Items[^1]); // 続けて読める
            Assert.NotEmpty(ReadAll(last));
        }
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // 閉じたあとは、ほかのアプリがファイルを書き換えられる（開いたままにしない）
        }
    }

    [Fact]
    public void Names_UnicodeAndOldShiftJisRar4_Rar5_And7z()
    {
        var unicode = Rar(_temp.Combine("u.rar"), [Text(@"架空の本\第1話.png", "a")]);
        var legacy = Rar(_temp.Combine("l.rar"), [Text(@"架空の本\第1話.png", "a")], legacyNames: true); // 古い RAR の Shift_JIS の名前
        var rar5 = Rar5(_temp.Combine("5.rar"), [Text("架空の本/第1話.png", "a")]);
        foreach (var path in new[] { unicode, legacy, rar5 })
        {
            using var reader = ArchiveReader.Open(path);
            var item = Assert.Single(reader.Items);
            Assert.Equal(("架空の本/第1話.png", "第1話.png"), (Slashed(item.FullName), item.Name));
        }
        using var sevenZip = ArchiveReader.Open(SevenZip(_temp.Combine("s.7z"), SevenZipFixture.Solid));
        Assert.Contains(sevenZip.Items, i => Slashed(i.FullName) == "架空の本/動画.mp4");
    }

    [Fact]
    public void UnreadableArchives_AreInvalidData_WithAMessageForTheScreen()
    {
        string Message(string path) => Assert.Throws<InvalidDataException>(() => ArchiveReader.Open(path)).Message;

        Assert.Equal("RAR が壊れているため読めません", Message(_temp.WriteFile("壊れた.rar", "not an archive")));
        var whole = File.ReadAllBytes(Rar(_temp.Combine("元.rar"), [Text("1.png", "first"), Text("2.png", new string('x', 100))]));
        var cut = _temp.Combine("途中まで.rar");
        File.WriteAllBytes(cut, whole[..^60]); // ダウンロードの途中など（最後のファイルの中身の途中で切れている）
        Assert.Equal("RAR が壊れているため読めません", Message(cut));
        Assert.Equal("パスワード付きの RAR は読めません", Message(Rar(_temp.Combine("隠す.rar"), [Text("1.png", "a")], encryptedHeaders: true)));
        Assert.Equal("パスワード付きの 7z は読めません", Message(SevenZip(_temp.Combine("隠す.7z"), SevenZipFixture.EncryptedHeaders)));
        Assert.Equal("分割された RAR の一部なので読めません（すべての部分をそろえて展開してください）",
            Message(Rar(_temp.Combine("分割.rar"), [Text("1.png", "a"), Text("2.png", "b")], splitAfterLast: true)));
        Assert.Equal("「架空.txt」は読める書庫（ZIP・RAR・7z）ではありません", Message(_temp.WriteFile("架空.txt", "x")));
        Assert.Throws<FileNotFoundException>(() => ArchiveReader.Open(_temp.Combine("ない.rar")));

        // 名前は読めるがファイルがパスワード付き: 開けるが、そのファイルに印がある
        using var rar = ArchiveReader.Open(Rar(_temp.Combine("鍵.rar"), [new("1.png", [1, 2, 3], Encrypted: true)]));
        Assert.True(Assert.Single(rar.Items).Encrypted);
        using var sevenZip = ArchiveReader.Open(SevenZip(_temp.Combine("鍵.7z"), SevenZipFixture.EncryptedFiles));
        Assert.All(sevenZip.Items, i => Assert.True(i.Encrypted));
    }

    // ---- ビューアのページ ----

    [Fact]
    public void Pages_AreTheImagesInNaturalOrder()
    {
        var path = Rar(_temp.Combine("架空の本.cbr"),
        [
            Text(@"架空の本\10.png", "10"), Text(@"架空の本\2.jpg", "2"), Text(@"架空の本\説明.txt", "x"), Text(@"架空の本\1.webp", "1"),
        ]);
        using var source = ArchivePageSource.Open(path);

        Assert.False(source.IsSolid);
        Assert.Equal(["1.webp", "2.jpg", "10.png"], source.Pages.Select(NameOf));
        Assert.Equal(["1", "2", "10"], Enumerable.Range(0, 3).Select(i => Encoding.ASCII.GetString(source.ReadPage(i))));
    }

    [Fact]
    public void SolidArchive_KeepsThePagesItPassesInATemporaryFolder_AndRemovesItWhenClosed()
    {
        var cache = _temp.Combine("cache");
        var source = ArchivePageSource.Open(SevenZip(_temp.Combine("架空の本.7z"), SevenZipFixture.Solid), cacheRoot: cache);
        Assert.True(source.IsSolid);
        Assert.Equal(["1.png", "2.png", "3.jpg", "10.png"], source.Pages.Select(NameOf));

        // 書庫の並びでいちばん後ろの画像（3.jpg）を先に読むと、通り過ぎた画像（1.png・10.png・2.png）を一時フォルダーに置く
        Assert.Equal(Repeat("page 3|", 24), source.ReadPage(2));
        var folder = Assert.Single(Directory.GetDirectories(cache));
        Assert.Equal(4, Directory.GetFiles(folder, "*.page").Length); // 読んだ 3.jpg も
        Assert.Equal(Repeat("page 10|", 24), source.ReadPage(3));
        Assert.Equal(Repeat("page 1|", 24), source.ReadPage(0));
        Assert.Equal(Repeat("page 2|", 24), source.ReadPage(1));

        // 一時フォルダーのものを消されても、書庫から読み直す
        foreach (var file in Directory.GetFiles(folder))
            File.Delete(file);
        Assert.Equal(Repeat("page 1|", 24), source.ReadPage(0));
        Assert.Equal(Repeat("page 3|", 24), source.ReadPage(2));

        source.Dispose();
        Assert.Empty(Directory.GetFileSystemEntries(cache));
        Assert.Throws<ObjectDisposedException>(() => source.ReadPage(0));
    }

    [Fact]
    public void OldTemporaryFolders_AreRemoved_WhenASolidArchiveIsRead()
    {
        var cache = _temp.Combine("cache");
        var old = Directory.CreateDirectory(Path.Combine(cache, "落ちたときの残り"));
        File.WriteAllText(Path.Combine(old.FullName, "0.page"), "x");
        Directory.SetLastWriteTimeUtc(old.FullName, DateTime.UtcNow.AddHours(-13));
        var recent = Directory.CreateDirectory(Path.Combine(cache, "開いているほかのビューア"));

        using var source = ArchivePageSource.Open(SevenZip(_temp.Combine("架空の本.7z"), SevenZipFixture.Solid), cacheRoot: cache);
        source.ReadPage(2);

        Assert.False(Directory.Exists(old.FullName));
        Assert.True(Directory.Exists(recent.FullName));
    }

    [Fact]
    public void Limits_ThePageCount_ThePageSize_AndTheExpansion()
    {
        var images = Enumerable.Range(1, 5).Select(i => Text($"{i}.png", new string('x', 20))).ToList();
        using (var source = ArchivePageSource.Open(Rar(_temp.Combine("多い.rar"), images), new ReadingLimits(MaxPages: 3)))
            Assert.Equal(["1.png", "2.png", "3.png"], source.Pages);
        using (var source = ArchivePageSource.Open(Rar(_temp.Combine("大きい.rar"), images), new ReadingLimits(MaxPageBytes: 10)))
            Assert.StartsWith("ページ「1.png」が大きすぎるため表示しません", Assert.Throws<ReadingException>(() => source.ReadPage(0)).Message);

        // 1 ページの圧縮率が異常に高い（16 MB を超え、100 倍を超える）。書庫全体ではそこまでではない
        var dense = Rar(_temp.Combine("高圧縮.rar"), [new("1.png", new byte[100_000], DeclaredLength: 17L * 1024 * 1024), new("2.png", new byte[100_000])]);
        using (var source = ArchivePageSource.Open(dense))
        {
            Assert.Equal("ページ「1.png」は圧縮率が異常に高いため表示しません", Assert.Throws<ReadingException>(() => source.ReadPage(0)).Message);
            Assert.Equal(100_000, source.ReadPage(1).Length);
        }

        // 書庫全体を展開すると 16 MB を超え、書庫の 100 倍を超える（展開爆弾。7z は 1 つずつの圧縮後の大きさが分からないので書庫全体で見る）
        var bomb = Rar(_temp.Combine("爆弾.rar"), [new("1.png", [1, 2, 3], DeclaredLength: 64L * 1024 * 1024)]);
        Assert.Equal("RAR を展開すると大きくなりすぎるため読めません", Assert.Throws<ReadingException>(() => ArchivePageSource.Open(bomb)).Message);
        Assert.Throws<InvalidDataException>(() => BookArchive.ReadFirstImage(bomb, long.MaxValue));
    }

    [Fact]
    public void PasswordProtected_Imageless_Split_AndBrokenArchives_AreNotOpened()
    {
        string Message(string path) => Assert.Throws<ReadingException>(() => ArchivePageSource.Open(path)).Message;

        Assert.Equal("パスワード付きの RAR は読めません", Message(Rar(_temp.Combine("鍵.rar"), [new("1.png", [1, 2, 3], Encrypted: true)])));
        Assert.Equal("パスワード付きの RAR は読めません", Message(Rar(_temp.Combine("隠す.rar"), [Text("1.png", "a")], encryptedHeaders: true)));
        Assert.Equal("パスワード付きの 7z は読めません", Message(SevenZip(_temp.Combine("鍵.7z"), SevenZipFixture.EncryptedFiles)));
        Assert.Equal("パスワード付きの 7z は読めません", Message(SevenZip(_temp.Combine("隠す.7z"), SevenZipFixture.EncryptedHeaders)));
        Assert.Equal("RAR の中に画像がありません", Message(Rar(_temp.Combine("文字.rar"), [Text("a.txt", "a")])));
        Assert.Equal("分割された RAR の一部なので読めません（すべての部分をそろえて展開してください）",
            Message(Rar(_temp.Combine("分割.rar"), [Text("1.png", "a")], splitAfterLast: true)));
        Assert.Equal("「ない.rar」が見つかりません。再走査してください", Message(_temp.Combine("ない.rar")));

        // 目録は読めるが、中身が壊れている（ソリッドの 7z の圧縮したデータの途中が変わっている）: ページを開くと知らせる（落ちない）
        var damaged = SevenZip(_temp.Combine("傷.7z"), SevenZipFixture.Solid);
        var bytes = File.ReadAllBytes(damaged);
        bytes[40] ^= 0xFF; // 32 バイト目からが圧縮したデータ
        File.WriteAllBytes(damaged, bytes);
        using var source = ArchivePageSource.Open(damaged, cacheRoot: _temp.Combine("cache"));
        Assert.Equal("ページ「1.png」が壊れているため読めません", Assert.Throws<ReadingException>(() => source.ReadPage(0)).Message);
        Assert.Throws<ReadingException>(() => source.ReadPage(1)); // 後ろのページも（ソリッドなので前から展開する）
    }

    [Fact]
    public void BookArchive_ChoosesTheReaderByTheContent_AndFindsTheCover()
    {
        var zipAsCbr = _temp.Combine("ZIP の中身.cbr");
        using (var zip = ZipFile.Open(zipAsCbr, ZipArchiveMode.Create))
        using (var entry = zip.CreateEntry("1.png").Open())
            entry.Write([1, 2, 3]);
        var rarAsCbz = Rar(_temp.Combine("RAR の中身.cbz"), [Text("1.png", "rar")]);

        using (var zip = BookArchive.Open(zipAsCbr))
            Assert.IsType<ZipPageSource>(zip);
        using (var rar = BookArchive.Open(rarAsCbz))
        {
            Assert.IsType<ArchivePageSource>(rar);
            Assert.Equal("rar", Encoding.ASCII.GetString(rar.ReadPage(0)));
        }

        // 表紙（サムネイル）: 自然順で最初の画像。空のもの・大きすぎるものは飛ばす
        var covers = Rar(_temp.Combine("表紙.rar"),
        [
            Text("00_空.png", ""), Text("01_大きい.png", new string('x', 50)), Text("10.png", "later"), Text("02.png", "cover"), Text("00_文字.txt", "x"),
        ]);
        Assert.Equal("cover", Encoding.ASCII.GetString(BookArchive.ReadFirstImage(covers, maxBytes: 10)!));
        Assert.Equal("page 1|", Encoding.ASCII.GetString(BookArchive.ReadFirstImage(SevenZip(_temp.Combine("表紙.7z"), SevenZipFixture.Solid), 1024)![..7]));
        Assert.Null(BookArchive.ReadFirstImage(Rar(_temp.Combine("画像なし.rar"), [Text("a.txt", "x")]), 10));
    }

    [Fact]
    public void Post_PutsTheImagesAndVideosOfRarAnd7zInPlace()
    {
        var png = Png(4, 6);
        var first = _temp.Combine("2025-01-01_架空の投稿_1.png");
        File.WriteAllBytes(first, png);
        var rar = Rar(_temp.Combine("2025-01-01_架空の投稿_2.rar"), [new(@"差分\10.png", png), new(@"差分\2.png", png), Text("説明.txt", "x")]);
        var sevenZip = SevenZip(_temp.Combine("2025-01-01_架空の投稿_3.7z"), SevenZipFixture.Solid);
        var locked = SevenZip(_temp.Combine("2025-01-01_架空の投稿_4.7z"), SevenZipFixture.EncryptedHeaders); // 読めない書庫は飛ばす
        var cache = _temp.Combine("pages");

        using (var source = PostPageSource.Open([first, rar, sevenZip, locked], cacheRoot: cache))
        {
            Assert.Equal(
            [
                "2025-01-01_架空の投稿_1.png",
                "2025-01-01_架空の投稿_2.rar › 差分/2.png",
                "2025-01-01_架空の投稿_2.rar › 差分/10.png",
                "2025-01-01_架空の投稿_3.7z › 架空の本/1.png",
                "2025-01-01_架空の投稿_3.7z › 架空の本/2.png",
                "2025-01-01_架空の投稿_3.7z › 架空の本/3.jpg",
                "2025-01-01_架空の投稿_3.7z › 架空の本/10.png",
                "2025-01-01_架空の投稿_3.7z › 架空の本/動画.mp4",
            ], source.Pages.Select(Slashed));
            Assert.Equal(png, source.ReadPage(2));
            Assert.Equal(Repeat("page 10|", 24), source.ReadPage(6));
            Assert.True(source.IsVideo(7));
            var videos = _temp.Combine("videos");
            var video = source.VideoFile(7, videos);
            Assert.Equal(Repeat("video|", 24), File.ReadAllBytes(video));
            Assert.Equal(video, source.VideoFile(7, videos)); // 2 度目は書き出さない
            Assert.Empty(Directory.GetFiles(videos, "*.part"));
        }
        Assert.Empty(Directory.GetFileSystemEntries(cache)); // ソリッドの 7z の一時フォルダーも消す
    }

    // ---- 走査 ----

    [Fact]
    public void Inspector_CountsTheFilesOfRarAnd7z()
    {
        var rar = Rar(_temp.Combine("a.rar"), [Text(@"作品\1.png", "a"), Text(@"作品\Game.exe", "NOT-A-REAL-EXE"), Text(@"作品\01.mp3", "a")]);
        var summary = new ZipInspector().Inspect(rar);
        Assert.Equal((3, 1, 1, 1, "作品"), (summary.Total, summary.Images, summary.Executables, summary.Audio, summary.RootFolder));

        var sevenZip = new ZipInspector().Inspect(SevenZip(_temp.Combine("b.7z"), SevenZipFixture.Solid));
        Assert.Equal((7, 4, 1, "架空の本"), (sevenZip.Total, sevenZip.Images, sevenZip.Video, sevenZip.RootFolder));

        // 名前は .cbz でも中身が RAR のもの
        Assert.Equal(1, new ZipInspector().Inspect(Rar(_temp.Combine("c.cbz"), [Text("1.png", "a")])).Images);
        Assert.Throws<InvalidDataException>(() => new ZipInspector().Inspect(_temp.WriteFile("壊れた.rar", "x")));
    }

    private (LibraryService Library, string Root) Library()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var root = _temp.Combine("E", "Library");
        Directory.CreateDirectory(root);
        return (new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector())), root);
    }

    /// <summary>マンガの RAR・ソリッドの 7z、ゲームの RAR 5、音声の RAR、分割された RAR の一部、壊れた CBR を置いて走査する。</summary>
    private (LibraryService Library, string Root) ScannedLibrary()
    {
        var (library, root) = Library();
        var png = Png(8, 12);
        Rar(Path.Combine(root, @"30_manga\架空の本.rar"), [new(@"架空の本\1.png", png), new(@"架空の本\2.png", png)]);
        SevenZip(Path.Combine(root, @"30_manga\架空の本2.7z"), SevenZipFixture.Solid);
        Rar5(Path.Combine(root, @"50_game\架空のゲーム.rar"), [Text(@"架空のゲーム\Game.exe", "NOT-A-REAL-EXE"), Text(@"架空のゲーム\data.bin", "x")]);
        Rar(Path.Combine(root, @"40_voice\架空の音声.rar"), [Text("01.mp3", "a"), Text("02.mp3", "b"), Text("台本.png", "c")]);
        Rar(Path.Combine(root, @"30_manga\架空の大作.part1.rar"), [Text("1.png", "a")], splitAfterLast: true);
        File.WriteAllText(Path.Combine(root, @"30_manga\壊れた.cbr"), "not an archive");
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        return (library, root);
    }

    [Fact]
    public void Scan_MakesWorksOfRarAnd7z_WithTheFormatInTheReason()
    {
        var (library, _) = ScannedLibrary();
        var works = library.ListWorks().ToDictionary(w => w.SourcePath);

        var book = works[@"30_manga\架空の本.rar"];
        Assert.Equal((MediaKind.Manga, "画像中心の RAR", ThumbnailMode.ZipFirstImage), (book.Kind, book.Reason, book.ThumbnailMode));
        Assert.Equal((MediaKind.Manga, "画像中心の 7z"), (works[@"30_manga\架空の本2.7z"].Kind, works[@"30_manga\架空の本2.7z"].Reason));
        Assert.Equal((MediaKind.Game, "EXE を含む RAR（未展開）"), (works[@"50_game\架空のゲーム.rar"].Kind, works[@"50_game\架空のゲーム.rar"].Reason));
        Assert.Equal((MediaKind.Audio, "音声の RAR（既定のアプリで開く）"), (works[@"40_voice\架空の音声.rar"].Kind, works[@"40_voice\架空の音声.rar"].Reason));
        Assert.Equal(("RAR を読めなかった", true), (works[@"30_manga\壊れた.cbr"].Reason, works[@"30_manga\壊れた.cbr"].NeedsReview));
        Assert.DoesNotContain(@"30_manga\架空の大作.part1.rar", works.Keys); // 分割された RAR の一部は作品にしない
    }

    [Fact]
    public void Contents_ListsTheFilesOfRarAnd7z_AndReadsOneWithoutExtracting()
    {
        var (library, _) = ScannedLibrary();
        var works = library.ListWorks().ToDictionary(w => w.SourcePath);
        var roots = library.GetRoots();

        var (listed, error) = library.ListContents(works[@"30_manga\架空の本.rar"], roots);
        Assert.Null(error);
        var entries = Assert.IsAssignableFrom<IReadOnlyList<ContentEntry>>(listed);
        Assert.Equal(["1.png", "2.png"], entries.Select(e => e.RelativePath)); // 1 つのフォルダーに入っていれば省く
        Assert.Equal(Png(8, 12), LibraryService.ReadContent(entries[0], 1024 * 1024));

        var (packed, _) = library.ListContents(works[@"30_manga\架空の本2.7z"], roots);
        var video = packed!.Single(e => e.RelativePath == "動画.mp4");
        Assert.Equal(Repeat("video|", 24), LibraryService.ReadContent(video, 1024 * 1024)); // ソリッドの書庫も
        Assert.Null(LibraryService.ReadContent(video, 10)); // 大きすぎるものは読まない

        Assert.Equal("RAR を読めません（壊れているか、ほかのアプリが使っています）", library.ListContents(works[@"30_manga\壊れた.cbr"], roots).Error);
    }

    // ---- アプリ ----

    private ShellViewModel Shell(LibraryService library, IFileOpener opener)
    {
        var shell = TestShell.Flat(new ShellViewModel(library, opener, new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return TestShell.ShowAllMedia(shell);
    }

    [Fact]
    public void Library_ReadsRarAnd7zBooksInTheViewer_AndOpensGamesAndAudioWithTheDefaultApp() => UiThread.Run(async () =>
    {
        var (library, root) = ScannedLibrary();
        var opener = new Opener();
        var shell = Shell(library, opener);
        await shell.AddArchiveFormatsOnceAsync(); // 起動のとき（App）と同じく、組み込みのメディアに rar・7z を足す
        shell.Reload();
        var all = shell.SelectedNav;
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        Assert.Equal(["架空の本", "架空の本2"], shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal)); // 起動し直さなくても出る
        shell.SelectedNav = all;

        // ゲーム: アプリでは展開しない（「展開する…」は ZIP だけ）。未展開のまま、既定のアプリで開く
        var game = shell.Works.Single(w => w.Title == "架空のゲーム");
        Assert.Equal(("開く（既定のアプリ）", "未展開", false), (game.OpenMenuText, game.StateLabel, game.IsZipGame));
        Assert.Equal(AutoGrouping.ArchiveGames, AutoGrouping.GameGroup(game));
        await shell.OpenCommand.ExecuteAsync(game);
        Assert.Equal(Path.Combine(root, @"50_game\架空のゲーム.rar"), Assert.Single(opener.Opened));

        // 音声: 中の曲はアプリでは再生しない
        var audio = shell.Works.Single(w => w.Title == "架空の音声");
        Assert.False(ShellViewModel.IsPlayable(audio.Work));
        Assert.Equal("開く（既定のアプリ）", audio.OpenMenuText);
        await shell.OpenCommand.ExecuteAsync(audio);
        Assert.Equal(Path.Combine(root, @"40_voice\架空の音声.rar"), opener.Opened[^1]);

        // マンガ: アプリのビューアで読む（7z はソリッド）
        foreach (var (title, pages) in new[] { ("架空の本", 2), ("架空の本2", 4) })
        {
            var book = shell.Works.Single(w => w.Title == title);
            Assert.True(ShellViewModel.CanOpenInApp(book.Work));
            Assert.Equal("開く", book.OpenMenuText);
            await shell.OpenCommand.ExecuteAsync(book);
            var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
            await viewer.LoadTask;
            Assert.Equal(pages, viewer.PageCount);
            shell.CloseViewerCommand.Execute(null);
        }
        Assert.Equal(2, opener.Opened.Count);
    });

    [Fact]
    public void FromExplorer_ARarOpensInTheViewer_AndAnAudioRarDoesNotOpenMediaShelfAgain() => UiThread.Run(async () =>
    {
        var (library, _) = Library();
        var opener = new Opener(OpenResult.SelfAssociated); // 既定のアプリが MediaShelf
        var shell = Shell(library, opener);

        var book = Rar(_temp.Combine("外", "保存した本.cbr"), [new("1.png", Png(4, 6)), new("2.png", Png(4, 6))]);
        await shell.OpenFileAsync(book);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.Equal(2, viewer.PageCount);
        shell.CloseViewerCommand.Execute(null);

        var audio = Rar(_temp.Combine("外", "架空の音声.rar"), [Text("01.mp3", "a")]);
        await shell.OpenFileAsync(audio);
        Assert.Equal([audio], opener.Opened);
        Assert.Equal("「架空の音声.rar」をアプリ内で開けません（RAR の中に画像がありません）。既定のアプリが MediaShelf なので、右クリックの「プログラムから開く…」でほかのアプリを選んでください",
            shell.StatusText);
    });

    // ---- メディアの拡張子（最初の起動で一度だけ足す） ----

    [Theory]
    [InlineData("zip,cbz,pdf", "zip,cbz,rar,cbr,7z,cb7,pdf")]
    [InlineData("png,zip", "png,zip,rar,7z")]
    [InlineData("zip,rar,pdf", "zip,rar,7z,pdf")]
    [InlineData("exe,swf,zip,html", "exe,swf,zip,rar,7z,html")]
    [InlineData("png,jpg", "png,jpg")]
    [InlineData("zip,cbz,rar,cbr,7z,cb7", "zip,cbz,rar,cbr,7z,cb7")]
    public void ArchiveFormats_AreAddedRightAfterTheArchiveExtensions(string before, string after)
    {
        var extensions = before.Split(',');
        var added = MediaExtensions.WithArchiveFormats(extensions);
        Assert.Equal(after.Split(','), added);
        if (before == after)
            Assert.Same(extensions, added); // 足すものがなければ元のまま（保存しない）
    }

    [Fact]
    public void FirstStart_AddsRarAnd7zToTheMediaWithZip_OnlyOnce() => UiThread.Run(async () =>
    {
        var (library, _) = Library();
        MediaDefinition Media(string id) => library.GetMediaDefinitions().Single(m => m.Id == id);
        // 前の版のメディア: 組み込みのドキュメントは zip・cbz・pdf、自分で作ったものは zip・pdf
        var document = Media(BuiltinMedia.Document);
        library.SaveMediaDefinition(document.Id, document.Name, document.Icon, document.OpenAs, ["zip", "cbz", "pdf"], document.Folders, null);
        var manga = library.AddMediaDefinition("架空のマンガ", "book", MediaKind.Manga, ["zip", "pdf"], [], null);
        var pictures = library.AddMediaDefinition("架空の絵", "palette", MediaKind.Image, ["png"], [], null);

        var shell = Shell(library, new Opener());
        Assert.Equal(5, await shell.AddArchiveFormatsOnceAsync()); // ドキュメント・音声・ゲーム・ファンサイト・自分のマンガ
        Assert.Equal(["zip", "cbz", "rar", "cbr", "7z", "cb7", "pdf"], Media(document.Id).Extensions);
        Assert.Equal(["zip", "rar", "7z", "pdf"], Media(manga.Id).Extensions);
        Assert.Equal(["png"], Media(pictures.Id).Extensions);
        Assert.Equal(document.Folders, Media(document.Id).Folders); // 対象フォルダーには触れない
        // 組み込みのメディア（DB を作ったときは zip だけ）は、今の初期値と同じになる
        Assert.All(BuiltinMedia.Defaults, d => Assert.Equal(d.Extensions, Media(d.Key).Extensions));

        // 外した人には、次の起動で足し直さない（版は settings.json に残す）
        library.SaveMediaDefinition(manga.Id, manga.Name, manga.Icon, manga.OpenAs, ["zip", "pdf"], manga.Folders, null);
        Assert.Equal(0, await Shell(library, new Opener()).AddArchiveFormatsOnceAsync());
        Assert.Equal(["zip", "pdf"], Media(manga.Id).Extensions);
    });

    [Fact]
    public void FirstStart_RescansAllRootsOnce_SoRarAnd7zFilesFromBeforeBecomeWorks() => UiThread.Run(async () =>
    {
        // 前の版で走査したライブラリ: RAR・7z のファイルはあっても作品になっていない（ここでは走査のあとに置いて同じ状態にする）
        var (library, root) = Library();
        Directory.CreateDirectory(Path.Combine(root, "30_manga"));
        File.WriteAllBytes(Path.Combine(root, @"30_manga\1.png"), Png(8, 12));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        Rar(Path.Combine(root, @"30_manga\架空の本.rar"), [new(@"架空の本\1.png", Png(8, 12))]);
        SevenZip(Path.Combine(root, @"30_manga\架空の本2.7z"), SevenZipFixture.Solid);

        // Shell() は隠れているメディアを出して、その走査が RAR を先に見つけてしまうので、起動のときと同じく何も走査しない画面で試す
        ShellViewModel StartedShell()
        {
            var started = TestShell.Flat(new ShellViewModel(library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
            started.Reload();
            return started;
        }
        var shell = StartedShell();
        Assert.False(shell.IsScanning);
        Assert.DoesNotContain(library.ListWorks(), w => w.SourcePath.EndsWith(".rar", StringComparison.Ordinal) || w.SourcePath.EndsWith(".7z", StringComparison.Ordinal));
        Assert.Empty(shell.RootsNeedingRescan());
        await shell.AddArchiveFormatsOnceAsync();
        Assert.Equal([library.GetRoots().Single().Root.Id], shell.RootsNeedingRescan()); // 起動の最後に走査する印（settings.json に残る）

        await shell.ResumePendingRescansAsync(); // 起動の最後（App）と同じ
        var works = library.ListWorks().Select(w => w.SourcePath).ToList();
        Assert.Contains(@"30_manga\架空の本.rar", works);
        Assert.Contains(@"30_manga\架空の本2.7z", works);
        Assert.StartsWith("RAR・7z のファイルを作品にするため、「", shell.StatusText, StringComparison.Ordinal);
        Assert.Empty(shell.RootsNeedingRescan());
        // 2 回目の起動では印を付けない
        var again = StartedShell();
        Assert.Equal(0, await again.AddArchiveFormatsOnceAsync());
        Assert.Empty(again.RootsNeedingRescan());
    });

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
