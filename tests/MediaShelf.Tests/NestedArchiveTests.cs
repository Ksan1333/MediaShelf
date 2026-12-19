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

    /// <summary>
    /// 2026-12-02 ユーザー指摘「サイドバーのアイテムを右クリックすると、巻ではなく親が選択される」: 巻の枝の上の右クリックは、
    /// 作品の行の右クリック（親の作品を選んで作品のメニュー）にせず、巻のメニューに任せる。
    /// </summary>
    [Fact]
    public void RightClickOnVolumeBranch_IsLeftToTheVolumeMenu() => UiThread.Run(() =>
    {
        var label = new System.Windows.Controls.TextBlock();
        var branch = new System.Windows.Controls.Grid { DataContext = new BookVolumeItem(0, "Kakuu_Hon_v02.zip", "第2巻", 3, isLast: true) };
        branch.Children.Add(label);
        var title = new System.Windows.Controls.TextBlock();
        var row = new System.Windows.Controls.StackPanel();
        row.Children.Add(title);
        row.Children.Add(branch);
        var item = new System.Windows.Controls.ListBoxItem { Content = row };

        Assert.True(MediaShelf.App.Views.SidebarPane.IsOnVolumeBranch(label));
        Assert.False(MediaShelf.App.Views.SidebarPane.IsOnVolumeBranch(title)); // 作品の行の上は今までどおり作品のメニュー
        return Task.CompletedTask;
    });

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
        Assert.Equal(
        [
            new BookVolume("架空の本 第1巻.cbz", 0, 2),
            new BookVolume("架空の本 第2巻.rar", 2, 2),
            new BookVolume("架空の本 第3巻.7z", 4, 4),
            new BookVolume("架空の本 第10巻.rar", 8, 1),
        ], source.Volumes.Select(v => v with { Size = 0 }));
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

    /// <summary>2026-11-29（ADR 0012）: ビューアは 1 巻ずつ開く。巻を移るときは取り出し直さず、最後の巻を閉じたら取り出したものを消す。</summary>
    [Fact]
    public void AVolumeOpensAlone_AndTheCopiesStayUntilTheLastOpenedVolumeIsClosed()
    {
        var bundle = Rar(_temp.Combine("まとめ.rar"), [new("第2巻.zip", Zip(("1.png", Bytes("v2p1")))), new("第1巻.rar", RarVolume(1, 2, rar5: true))]);
        var cache = _temp.Combine("cache");
        var source = Assert.IsType<NestedArchivePageSource>(BookArchive.Open(bundle, cacheRoot: cache));
        Assert.Equal([new BookVolume("第1巻.rar", 0, 2), new BookVolume("第2巻.zip", 2, 1)], source.Volumes.Select(v => v with { Size = 0 }));
        Assert.Equal([0, 0, 0, 1, 1], new[] { -1, 0, 1, 2, 99 }.Select(source.VolumeOf));

        var second = source.OpenVolume(1);
        Assert.Equal(["1.png"], second.Pages);
        Assert.Equal("v2p1", Text8(second.ReadPage(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => second.ReadPage(1)); // ほかの巻のページは読めない
        source.Dispose(); // 開いた人が閉じても、巻を開いている間は取り出したものを残す
        Assert.Throws<ObjectDisposedException>(() => source.ReadPage(0));
        Assert.NotEmpty(Directory.GetFileSystemEntries(cache));

        var first = source.OpenVolume(0); // 巻を移る（取り出し直さない）
        second.Dispose();
        Assert.Throws<ObjectDisposedException>(() => second.ReadPage(0));
        Assert.Equal(["第1巻/1.png", "第1巻/2.png"], first.Pages.Select(Slashed));
        Assert.Equal("v1p2", Text8(first.ReadPage(1)));

        var again = source.OpenVolume(1);
        first.Dispose();
        first.Dispose(); // 2 度閉じても、使っている数は 1 つだけ減らす
        Assert.Equal("v2p1", Text8(again.ReadPage(0)));
        Assert.NotEmpty(Directory.GetFileSystemEntries(cache));

        again.Dispose();
        Assert.Empty(Directory.GetFileSystemEntries(cache)); // 最後の巻を閉じたら消す
        Assert.Throws<ObjectDisposedException>(() => source.OpenVolume(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => source.OpenVolume(2));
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
            Assert.Equal([new BookVolume("5 読める.rar", 0, 2)], source.Volumes.Select(v => v with { Size = 0 }));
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
    public void Inspector_RemembersAcrossStarts_AndRereadsChangedOrBrokenMemory()
    {
        var cache = _temp.Combine("archives.cache");
        var bundle = Rar(_temp.Combine("まとめ.rar"), [new("第1巻.rar", RarVolume(1, 2))]);
        var first = new ZipInspector(_temp.Combine("inspect"), cache);
        var summary = first.Inspect(bundle);
        first.Completed();
        Assert.Contains("まとめ.rar", File.ReadAllText(cache));

        var next = new ZipInspector(_temp.Combine("inspect"), cache);
        Assert.Equal(summary, next.Inspect(bundle));
        Assert.Equal((0, 0), (next.Reads, next.InnerReads));
        File.SetLastWriteTimeUtc(bundle, DateTime.UtcNow.AddMinutes(-5));
        next.Inspect(bundle);
        Assert.Equal(1, next.Reads);

        // 読めない書庫は覚えない
        var broken = _temp.Combine("壊れた.zip");
        File.WriteAllBytes(broken, Bytes("not an archive"));
        Assert.ThrowsAny<Exception>(() => next.Inspect(broken));
        Assert.ThrowsAny<Exception>(() => next.Inspect(broken));
        Assert.Equal(3, next.Reads);

        // 覚えたファイルが壊れていても、読み直すだけ
        File.WriteAllText(cache, "{");
        var again = new ZipInspector(_temp.Combine("inspect"), cache);
        Assert.Equal(summary, again.Inspect(bundle));
        Assert.Equal(1, again.Reads);
    }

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

    /// <summary>
    /// 2026-11-29 ユーザー希望「rar で複数入った書庫がある場合は、その巻だけビュワーを開いて残りはサイドバーで枝分かれさせて他の巻をひらけるようにして」（ADR 0012）。
    /// 続きのページを含む巻だけを開き、巻はサイドバーの作品の下の枝から開く。続きから・しおりは書庫の全体でのページ番号のまま。
    /// </summary>
    [Fact]
    public void FromTheLibrary_OnlyOneVolumeOpens_AndTheVolumesAreBranchesInTheSidebar() => UiThread.Run(async () =>
    {
        var (library, _) = ScannedLibrary();
        var opener = new Opener(OpenResult.SelfAssociated); // 既定のアプリが MediaShelf
        var shell = TestShell.Flat(new ShellViewModel(library, opener, new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell = TestShell.ShowAllMedia(shell);
        await shell.AddArchiveFormatsOnceAsync();
        shell.Reload();
        // 2026-12-02: メディアを出すと裏で走査することがあり、終わりの「走査完了」が下の状態欄の確かめを上書きしていた（ときどき落ちた）。終わるのを待つ
        for (var i = 0; i < 500 && shell.IsScanning; i++)
            await Task.Delay(20);

        var book = shell.Works.Single(w => w.Title == "架空の本 1-2巻");
        Assert.True(ShellViewModel.CanOpenInApp(book.Work));
        await shell.OpenCommand.ExecuteAsync(book);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.Equal((2, 0), (viewer.PageCount, viewer.PageOffset)); // 1 巻目（2 ページ）だけ
        Assert.EndsWith(" › 第1巻", viewer.Title);
        Assert.Equal(book.Work.Id, shell.ViewerVolumesOwner); // この作品の行の下にだけ枝を出す
        Assert.Equal(["第1巻", "第2巻"], shell.ViewerVolumes.Select(v => v.Label));
        Assert.Equal([true, false], shell.ViewerVolumes.Select(v => v.IsCurrent));
        Assert.Contains(shell.ViewerItems, r => r.Work.Id == book.Work.Id);
        viewer.Next(); // 1 巻目の 2 ページ目

        // 枝の 2 巻目を押す
        shell.OpenViewerVolumeCommand.Execute(shell.ViewerVolumes[1]);
        var second = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.NotSame(viewer, second);
        await second.LoadTask;
        Assert.Equal((1, 2), (second.PageCount, second.PageOffset));
        Assert.Equal([false, true], shell.ViewerVolumes.Select(v => v.IsCurrent));
        Assert.Equal(book.Work.Id, shell.ViewerCurrent?.Work.Id);
        Assert.Contains("第2巻（2 / 2 巻）", shell.StatusText);
        Assert.NotNull(second.DisplayedPages[0].Image);
        second.ToggleBookmark();
        await shell.WhenProgressSaved();
        Assert.Equal(2, library.GetProgress(book.Work)!.Page); // 書庫の全体でのページ
        Assert.Equal([2], library.GetBookmarks(book.Work));

        // Ctrl+← / →（右綴じでは → が前の巻）: 前の巻は、さっき見ていたページから
        second.VolumeRightCommand.Execute(null);
        var first = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal((0, 1), (first.PageOffset, first.CurrentPage));
        Assert.Empty(first.Bookmarks);
        first.VolumeLeftCommand.Execute(null);
        second = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal([0], second.Bookmarks); // しおりは巻を移っても残る（巻の中の番号で出す）
        shell.CloseViewerCommand.Execute(null);
        Assert.Null(shell.ViewerVolumesOwner);
        Assert.Empty(shell.ViewerVolumes);

        // 開き直すと、続きのページを含む 2 巻目から
        await shell.OpenCommand.ExecuteAsync(book);
        viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(2, viewer.PageOffset);
        Assert.Equal("「架空の本 1-2巻」の 第2巻（2 / 2 巻）を開きました（続きから）", shell.StatusText);
        // 最後の巻の次（右綴じの ←）は、今までどおり一覧の次の作品（ここではほかにマンガがない）
        viewer.VolumeLeftCommand.Execute(null);
        Assert.Same(viewer, shell.Viewer);
        shell.CloseViewerCommand.Execute(null);
        Assert.Empty(opener.Opened); // 既定のアプリには回さない
    });

    [Fact]
    public void FromExplorer_TheFirstVolumeOpens_AndOnlyTheVolumesOfTheBundleAreStepped() => UiThread.Run(async () =>
    {
        var opener = new Opener(OpenResult.SelfAssociated);
        var shell = TestShell.Flat(new ShellViewModel(ScannedLibrary().Library, opener, new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();

        // ユーザーのファイルと同じ形: 巻の RAR を無圧縮でまとめた RAR
        var loose = Rar(_temp.Combine("外", "架空の本 01-04巻.rar"),
            [.. Enumerable.Range(1, 4).Select(v => new RarEntry($"架空の本 第{v:00}巻.rar", Take(Rar(Part(".rar"), [new($@"第{v:00}巻\001.png", Png(4, 6))]))))]);
        await shell.OpenFileAsync(loose);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.Equal((1, 0), (viewer.PageCount, viewer.PageOffset));
        Assert.Equal(["第01巻", "第02巻", "第03巻", "第04巻"], shell.ViewerVolumes.Select(v => v.Label));
        Assert.Equal(shell.ViewerCurrent?.Work.Id, shell.ViewerVolumesOwner);
        Assert.Contains("の 第01巻（1 / 4 巻）を開きました（ライブラリの外のファイル）", shell.StatusText);

        // 枝の表紙を読む
        for (var i = 0; i < 100 && shell.ViewerVolumes.Any(v => v.Thumbnail is null); i++)
            await Task.Delay(50);
        Assert.All(shell.ViewerVolumes, v => Assert.NotNull(v.Thumbnail));

        shell.OpenViewerVolumeCommand.Execute(shell.ViewerVolumes[3]);
        viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(3, viewer.PageOffset);
        viewer.VolumeLeftCommand.Execute(null); // 右綴じの ← = 次の巻。最後の巻なので移らない（ライブラリの外では一覧の次の作品へも移らない）
        Assert.Same(viewer, shell.Viewer);
        Assert.Equal("最後の巻です", shell.StatusText);
        viewer.VolumeRightCommand.Execute(null);
        Assert.Equal(2, shell.Viewer?.PageOffset);
        shell.CloseViewerCommand.Execute(null);
        Assert.Empty(opener.Opened);
    });

    /// <summary>サイドバーの一覧を描くと、見ている作品の行の下にだけ巻の枝が出て、開いている巻に印が付き、押すとその巻を開く（ウィンドウは出さない）。</summary>
    private void Sidebar_DrawsTheVolumes_UnderTheViewedWorkOnly() => UiThread.Run(async () =>
    {
        var (library, _) = ScannedLibrary();
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell = TestShell.ShowAllMedia(shell);
        await shell.AddArchiveFormatsOnceAsync();
        shell.Reload();
        var book = shell.Works.Single(w => w.Title == "架空の本 1-2巻");
        await shell.OpenCommand.ExecuteAsync(book);
        shell.OpenViewerVolumeCommand.Execute(shell.ViewerVolumes[1]);

        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        MediaShelf.App.Diagnostics.SnapshotRenderer.Render(view, 1280, 800);
        var branches = Descendants(view).OfType<System.Windows.Controls.Button>().Where(b => b.DataContext is BookVolumeItem).ToList();
        Assert.Equal(["第1巻", "第2巻"], branches.Select(b => ((BookVolumeItem)b.DataContext).Label));
        Assert.Equal([null, "current"], branches.Select(b => b.Tag as string));
        Assert.All(branches, b => Assert.Equal(book.Work.Id, Assert.IsType<WorkRow>(Ancestor<System.Windows.Controls.ListBoxItem>(b)?.DataContext).Work.Id));

        branches[0].Command.Execute(branches[0].CommandParameter);
        Assert.Equal(0, shell.Viewer?.PageOffset);
        Assert.Equal("巻", shell.Viewer?.StepLabel); // 下の帯の前後のボタンは「巻」
        shell.CloseViewerCommand.Execute(null);
        MediaShelf.App.Diagnostics.SnapshotRenderer.Render(view, 1280, 800);
        Assert.DoesNotContain(Descendants(view), d => d is System.Windows.FrameworkElement { DataContext: BookVolumeItem });
    });

    /// <summary>
    /// 2026-12-19 ユーザー希望「漫画の巻数を複数選択できるようにしてほしい」: 巻を丸・Ctrl・Shift で選び、まとめてごみ箱へ移す。
    /// 選んでいる間の Delete の相手は巻だけ（作品ごと消さない）。
    /// </summary>
    private void Volumes_ArePickedAndDeletedTogether(string? snapshot) => UiThread.Run(async () =>
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var root = _temp.Combine("E", "Library");
        var bundle = Path.Combine(root, "30_manga", "架空の本.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        Write(bundle, Zip([.. Enumerable.Range(1, 6).Select(v => ($"架空の本 第{v}巻.zip", Zip(("1.png", Png(8, 12)), ("2.png", Png(8, 12)))))]));
        Write(Path.Combine(root, "30_manga", "べつの本.zip"), Zip(("1.png", Png(8, 12)), ("2.png", Png(8, 12)), ("3.png", Png(8, 12))));
        var bin = new FakeRecycleBin { Holding = _temp.Combine("bin") };
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector(_temp.Combine("inspect"))), bin,
            new MediaShelf.Organizing.OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell = TestShell.ShowAllMedia(shell);
        await shell.AddArchiveFormatsOnceAsync();
        shell.Reload();
        for (var i = 0; i < 500 && shell.IsScanning; i++)
            await Task.Delay(20);
        await shell.OpenCommand.ExecuteAsync(shell.Works.Single(w => w.Work.SourcePath.EndsWith("架空の本.zip", StringComparison.Ordinal)));
        var opened = shell.Viewer;
        string[] Picked() => [.. shell.ViewerVolumes.Where(v => v.IsPicked).Select(v => v.Label)];

        // Shift: 開いている巻から。Ctrl・丸: 足す・外す。開いている巻は変わらない
        shell.PickVolumeRange(shell.ViewerVolumes[2]);
        Assert.Equal(["第1巻", "第2巻", "第3巻"], Picked());
        shell.ToggleVolumePick(shell.ViewerVolumes[0]);
        shell.ToggleVolumePick(shell.ViewerVolumes[4]);
        Assert.Equal(["第2巻", "第3巻", "第5巻"], Picked());
        Assert.Same(opened, shell.Viewer);
        Assert.Equal(("3 巻を選択中", "3 巻を削除（ごみ箱へ）", false), (shell.SidebarPickText, shell.VolumeDeleteText, shell.CanRenameVolume));
        shell.PickVolumeForMenu(shell.ViewerVolumes[1]); // 選択の中の右クリックは、選択のまま
        Assert.Equal(3, Picked().Length);

        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        MediaShelf.App.Diagnostics.SnapshotRenderer.Render(view, 1280, 800);
        if (snapshot is not null)
        {
            MediaShelf.App.Diagnostics.SnapshotRenderer.RenderToPng(view, 1000, 640, 1.5, snapshot + "-dark.png");
            MediaShelf.App.Themes.Palette.Apply(new(MediaShelf.App.Themes.AppTheme.Light), null, [view]);
            MediaShelf.App.Diagnostics.SnapshotRenderer.RenderToPng(view, 1000, 640, 1.5, snapshot + "-light.png");
            MediaShelf.App.Themes.Palette.Apply(new(), null, [view]);
            MediaShelf.App.Diagnostics.SnapshotRenderer.Render(view, 1280, 800);
        }
        var branches = Descendants(view).OfType<System.Windows.Controls.Button>().Where(b => b.DataContext is BookVolumeItem).ToList();
        Assert.Equal(["current", "picked", "picked", null, "picked", null], branches.Select(b => b.Tag as string));
        var mark = Descendants(branches[3]).OfType<System.Windows.Controls.Border>().Single(b => b.Name == "VolumePickMark");
        Assert.Equal(1, mark.Opacity);
        Assert.Same(branches[3].DataContext, MediaShelf.App.Views.SidebarPane.VolumeAt(Descendants(mark).Last(), out var onMark));
        Assert.True(onMark);
        Assert.NotNull(MediaShelf.App.Views.SidebarPane.VolumeAt(branches[3], out onMark));
        Assert.False(onMark);

        // 作品を選んだら巻の選択は外れ、巻を選んだら作品の選択は外れる（Delete の相手は 1 つ）
        shell.TogglePickCommand.Execute(shell.ViewerItems.Single(r => r.Work.SourcePath.EndsWith("べつの本.zip", StringComparison.Ordinal)));
        Assert.Equal((true, false), (shell.HasPicks, shell.HasVolumePicks));
        shell.PickVolumeRange(shell.ViewerVolumes[1]);
        Assert.Equal((false, true), (shell.HasPicks, shell.HasVolumePicks));
        Assert.True(MediaShelf.App.Views.ShellView.OnViewedOrganizeKey(shell, System.Windows.Input.Key.Escape, System.Windows.Input.ModifierKeys.None, false));
        Assert.Empty(Picked());

        // すべての巻は消さない。確認でやめたら消さない。どちらも作品には触らない
        shell.ToggleVolumePick(shell.ViewerVolumes[5]);
        shell.PickAllCommand.Execute(null); // 巻を選んでいる間の Ctrl+A は巻
        Assert.Equal((6, false), (Picked().Length, shell.HasPicks));
        MediaShelf.App.Views.ShellView.OnViewedOrganizeKey(shell, System.Windows.Input.Key.Delete, System.Windows.Input.ModifierKeys.None, false);
        Assert.Contains("すべての巻は消せません", shell.StatusText);
        Assert.Empty(dialogs.Asked);
        shell.ClearPicksCommand.Execute(null);
        shell.PickVolumeRange(shell.ViewerVolumes[1]);
        shell.ToggleVolumePick(shell.ViewerVolumes[3]);
        MediaShelf.App.Views.ShellView.OnViewedOrganizeKey(shell, System.Windows.Input.Key.Delete, System.Windows.Input.ModifierKeys.None, false);
        await shell.WorkActionCommand.ExecuteAsync("delete"); // 下の帯のごみ箱のボタン
        Assert.Equal(["3 巻を削除しますか？", "3 巻を削除しますか？"], dialogs.Asked);
        Assert.Empty(bin.Recycled);
        Assert.Equal(6, MediaShelf.Organizing.VolumeBundles.EntryNames(bundle).Count);

        // 消す: 開いている第 1 巻も消えるので、次に残る第 3 巻を出す
        dialogs.Answer = true;
        await shell.DeleteViewerVolumeCommand.ExecuteAsync(null);
        Assert.Equal("3 巻をごみ箱へ移しました", shell.StatusText);
        Assert.Equal(["架空の本 第3巻.zip", "架空の本 第5巻.zip", "架空の本 第6巻.zip"], MediaShelf.Organizing.VolumeBundles.EntryNames(Path.ChangeExtension(bundle, null)));
        Assert.Equal(["第3巻", "第5巻", "第6巻"], shell.ViewerVolumes.Select(v => v.Label));
        Assert.Equal([true, false, false], shell.ViewerVolumes.Select(v => v.IsCurrent));
        Assert.False(shell.HasAnyPicks);
        Assert.Equal(3, bin.Recycled.Count);
        Assert.False(File.Exists(bundle)); // 前の形の zip は、フォルダーにほどいてから消す
        bundle = Path.ChangeExtension(bundle, null);

        // 選んでいない巻の右クリックの削除は、その巻だけ
        shell.ToggleVolumePick(shell.ViewerVolumes[0]);
        shell.PickVolumeForMenu(shell.ViewerVolumes[2]);
        Assert.Empty(Picked());
        await shell.DeleteViewerVolumeCommand.ExecuteAsync(shell.ViewerVolumes[2]);
        Assert.Equal("巻「第6巻」をごみ箱へ移しました", shell.StatusText); // 巻の zip を移すだけ
        Assert.Equal(["第3巻", "第5巻"], shell.ViewerVolumes.Select(v => v.Label));
        Assert.Equal((0, false), (shell.Viewer!.Volumes!.Current, shell.IsViewedHolding));

        // 見ていない巻を変えても、見ていた巻の見ていたページのまま。変えられなかったときも開き直す
        shell.OpenViewerVolumeCommand.Execute(shell.ViewerVolumes[1]);
        shell.Viewer!.PagePosition = 1;
        var shownPage = shell.Viewer.CurrentPage;
        dialogs.NewName = "架空の本 第1巻";
        await shell.RenameViewerVolumeCommand.ExecuteAsync(shell.ViewerVolumes[0]);
        Assert.Equal("巻の名前を「架空の本 第1巻」に変えました", shell.StatusText);
        Assert.Equal(["第1巻", "第5巻"], shell.ViewerVolumes.Select(v => v.Label));
        Assert.Equal((1, shownPage), (shell.Viewer!.Volumes!.Current, shell.Viewer.CurrentPage));
        using (new FileStream(Path.Combine(bundle, "架空の本 第1巻.zip"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            await shell.DeleteViewerVolumeCommand.ExecuteAsync(shell.ViewerVolumes[0]);
            Assert.StartsWith("巻を削除できませんでした", shell.StatusText);
        }
        Assert.Equal((1, shownPage, 2), (shell.Viewer!.Volumes!.Current, shell.Viewer.CurrentPage, shell.ViewerVolumes.Count));
        Assert.Equal([bundle, Path.Combine(root, "30_manga", "べつの本.zip")], Directory.GetFileSystemEntries(Path.GetDirectoryName(bundle)!).Order(StringComparer.Ordinal).OrderBy(f => f != bundle));
        shell.ToggleVolumePick(shell.ViewerVolumes[0]);
        shell.PickForMenu(shell.ViewerCurrent!); // 作品の行の右クリックは、作品が相手
        Assert.False(shell.HasVolumePicks);
        shell.ToggleVolumePick(shell.ViewerVolumes[0]);
        shell.CloseViewerCommand.Execute(null);
        Assert.False(shell.HasAnyPicks);
    });

    /// <summary>
    /// 2026-12-19 ユーザー指摘「zipの再編後に同じ漫画を開いたら、削除したはずの巻がのこっていた」: 書き直している間に同じ漫画を開いても、
    /// 古い zip を読まない（書き直しが済むのを待って開く）。開いた分が zip を掴んで、削除が失敗することもない。
    /// </summary>
    private void DeletedVolume_IsGoneWhenTheBookIsOpenedWhileRewriting() => UiThread.Run(async () =>
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var root = _temp.Combine("E", "Library");
        var bundle = Path.Combine(root, "30_manga", "架空の本.zip");
        Directory.CreateDirectory(Path.GetDirectoryName(bundle)!);
        using (var zip = ZipFile.Open(bundle, ZipArchiveMode.Create)) // まとめた zip は無圧縮（ビューアが開いたまま読む）
        {
            foreach (var v in Enumerable.Range(1, 4))
            {
                using var entry = zip.CreateEntry($"架空の本 第{v}巻.zip", CompressionLevel.NoCompression).Open();
                entry.Write(Zip(("1.png", Png(8, 12)), ("2.png", Png(8, 12))));
            }
        }
        var bin = new FakeRecycleBin { Holding = _temp.Combine("bin") };
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector(_temp.Combine("inspect"))), bin,
            new MediaShelf.Organizing.OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var dialogs = new Dialogs { Answer = true };
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), dialogs, settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell = TestShell.ShowAllMedia(shell);
        await shell.AddArchiveFormatsOnceAsync();
        shell.Reload();
        for (var i = 0; i < 500 && shell.IsScanning; i++)
            await Task.Delay(20);
        var book = shell.Works.Single();
        await shell.OpenCommand.ExecuteAsync(book);
        Assert.Equal(4, shell.ViewerVolumes.Count);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var go = new ManualResetEventSlim();
        bin.BeforeCheck = () =>
        {
            reached.TrySetResult();
            go.Wait(TimeSpan.FromSeconds(30));
        };
        var delete = shell.DeleteViewerVolumeCommand.ExecuteAsync(shell.ViewerVolumes[1]);
        await reached.Task;
        var open = shell.OpenCommand.ExecuteAsync(book);
        await Task.WhenAny(open, Task.Delay(1000)); // 直す前は、ここで古い zip を開く
        go.Set();
        await Task.WhenAll(delete, open);

        Assert.Equal(3, MediaShelf.Organizing.VolumeBundles.EntryNames(System.IO.Path.ChangeExtension(bundle, null)).Count);
        Assert.Single(bin.Recycled);
        Assert.Equal(["第1巻", "第3巻", "第4巻"], shell.ViewerVolumes.Select(v => v.Label));
        Assert.False(shell.IsViewedHolding);
        Assert.Empty(dialogs.Infos);
        var folder = Path.ChangeExtension(bundle, null); // 前の形の zip は、フォルダーにほどいてから消す
        Assert.Equal(MediaShelf.Organizing.VolumeBundles.VolumeFiles(folder).Sum(v => new FileInfo(v).Length), shell.Works.Single().Work.SizeBytes); // 一覧の容量も今の大きさ

        // 枝に巻の大きさを出す
        var size = shell.ViewerVolumes[0].Size;
        Assert.Equal(new FileInfo(Path.Combine(folder, "架空の本 第1巻.zip")).Length, size);
        Assert.Equal((WorkRow.FormatSize(size), $"2 ページ・{WorkRow.FormatSize(size)}"), (shell.ViewerVolumes[0].SizeText, shell.ViewerVolumes[0].Detail));

        // ほかのタブにしまった同じ漫画が、zip を掴んだまま・古い巻のままにならない
        bin.BeforeCheck = null;
        var parked = shell.Viewer;
        shell.OpenItemInNewTabCommand.Execute(shell.Works.Single());
        for (var i = 0; i < 500 && (shell.Viewer is null || shell.Viewer == parked); i++)
            await Task.Delay(20);
        Assert.Contains(shell.ScreenTabs, t => t.Viewer is not null);
        await shell.DeleteViewerVolumeCommand.ExecuteAsync(shell.ViewerVolumes[2]);
        Assert.Equal(["架空の本 第1巻.zip", "架空の本 第3巻.zip"], MediaShelf.Organizing.VolumeBundles.EntryNames(System.IO.Path.ChangeExtension(bundle, null)));
        Assert.DoesNotContain(shell.ScreenTabs, t => t.Viewer is not null);

        // 掴まれていて消せなかったら、状態欄だけでなく画面で知らせる
        using (new FileStream(Path.Combine(folder, "架空の本 第3巻.zip"), FileMode.Open, FileAccess.Read, FileShare.Read))
            await shell.DeleteViewerVolumeCommand.ExecuteAsync(shell.ViewerVolumes[1]);
        Assert.Contains("ほかのアプリが「架空の本 第3巻.zip」を開いているようです", Assert.Single(dialogs.Infos));
    });

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var below in Descendants(child))
                yield return below;
        }
    }

    private static T? Ancestor<T>(System.Windows.DependencyObject node) where T : System.Windows.DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(node); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is T found)
                return found;
        }
        return null;
    }

    [Fact]
    public void VolumeLabels_DropTheCommonHeadAtASeparator()
    {
        Assert.Equal(["第01巻", "第02巻"], BookVolumeItem.Labels(["架空の本 第01巻.rar", "架空の本 第02巻.rar"]));
        Assert.Equal(["第1巻", "第10巻"], BookVolumeItem.Labels(["架空の本 第1巻.rar", "架空の本 第10巻.zip"])); // 数字の途中で切らない
        Assert.Equal(["01w1", "02w1"], BookVolumeItem.Labels(["kakuu_01w1.rar", "kakuu_02w1.rar"]));
        Assert.Equal(["01", "02"], BookVolumeItem.Labels(["01.zip", "02.zip"]));
        Assert.Equal(["架空の本", "架空の本 おまけ"], BookVolumeItem.Labels(["架空の本.rar", "架空の本 おまけ.rar"])); // 除くと名前が残らない巻がある
        Assert.Equal(["上", "下"], BookVolumeItem.Labels(["架空の本 - 上.7z", "架空の本 - 下.7z"]));
        Assert.Equal(["架空の本 第1巻"], BookVolumeItem.Labels(["架空の本 第1巻.rar"]));
    }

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

        public string? NewName { get; set; }

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => NewName;

        public bool Answer { get; set; }

        public List<string> Asked { get; } = [];

        public List<string> Infos { get; } = [];

        public void ShowInfo(string heading, string message, IReadOnlyList<string> details) => Infos.Add(message);

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked.Add(heading);
            return Answer;
        }
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly NestedArchiveTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void Sidebar_DrawsTheVolumes_UnderTheViewedWorkOnly() => _tests.Sidebar_DrawsTheVolumes_UnderTheViewedWorkOnly();

        [Fact]
        public void DeletedVolume_IsGoneWhenTheBookIsOpenedWhileRewriting() => _tests.DeletedVolume_IsGoneWhenTheBookIsOpenedWhileRewriting();

        /// <summary>環境変数 MEDIASHELF_VOLUME_PICK_PNG にパスを入れると、選んでいる画面を書き出す。</summary>
        [Fact]
        public void Volumes_ArePickedAndDeletedTogether() => _tests.Volumes_ArePickedAndDeletedTogether(Environment.GetEnvironmentVariable("MEDIASHELF_VOLUME_PICK_PNG"));
    }
}
