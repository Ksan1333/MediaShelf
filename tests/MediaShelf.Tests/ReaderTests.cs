using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Reading;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>P2-1: マンガ（ZIP/CBZ）・画像のアプリ内ビューア。ページ順・見開き・綴じ方向・続きから・壊れたファイル。</summary>
public sealed class ReaderTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static byte[] Png(int width = 4, int height = 6)
    {
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, new byte[width * height], width);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private string Zip(string name, params (string Entry, byte[]? Data)[] entries)
    {
        var path = _temp.Combine(name);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (entry, data) in entries)
        {
            var item = archive.CreateEntry(entry);
            if (data is not null)
            {
                using var output = item.Open();
                output.Write(data);
            }
        }
        return path;
    }

    // ---- ファンサイトの投稿のページ（2026-11-13 ユーザー決定「展開せずアプリで中を読む」「投稿のビューアのページ」） ----

    [Fact]
    public void Post_PagesAreImagesZipContentsAndVideosInOrder_WithoutExtractingTheZip()
    {
        var png = Png();
        var first = _temp.Combine("2025-01-01_架空の投稿_1.png");
        File.WriteAllBytes(first, png);
        var zip = Zip("2025-01-01_架空の投稿_2.zip", ("差分/10.png", png), ("差分/2.png", png), ("差分/3.mp4", [1, 2, 3]), ("説明.txt", [1]));
        var broken = _temp.Combine("2025-01-01_架空の投稿_3.zip");
        File.WriteAllBytes(broken, [1, 2, 3]); // 壊れた ZIP は飛ばす
        var video = _temp.Combine("2025-01-01_架空の投稿_4.mp4");
        File.WriteAllBytes(video, [9]);
        var zipBytes = File.ReadAllBytes(zip);
        var cache = _temp.Combine("cache");

        using (var post = PostPageSource.Open([first, zip, broken, video]))
        {
            Assert.Equal(["2025-01-01_架空の投稿_1.png", "2025-01-01_架空の投稿_2.zip › 差分/2.png", "2025-01-01_架空の投稿_2.zip › 差分/3.mp4",
                "2025-01-01_架空の投稿_2.zip › 差分/10.png", "2025-01-01_架空の投稿_4.mp4"], post.Pages);
            Assert.Equal([false, false, true, false, true], Enumerable.Range(0, 5).Select(post.IsVideo));
            Assert.Equal(png, post.ReadPage(1)); // ZIP の中の画像
            Assert.Equal(video, post.VideoFile(4, cache)); // ふつうの動画はそのまま
            var inner = post.VideoFile(2, cache); // ZIP の中の動画は作業用の場所に書き出して再生する
            Assert.StartsWith(cache, inner);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(inner));
            Assert.Equal(inner, post.VideoFile(2, cache));
            Assert.Throws<ReadingException>(() => post.ReadPage(4));
        }
        Assert.Equal(zipBytes, File.ReadAllBytes(zip)); // ZIP は変えない・展開しない
        Assert.Equal(["2025-01-01_架空の投稿_1.png", "2025-01-01_架空の投稿_2.zip", "2025-01-01_架空の投稿_3.zip", "2025-01-01_架空の投稿_4.mp4"],
            Directory.GetFiles(_temp.Path).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Throws<ReadingException>(() => PostPageSource.Open([broken]));
    }

    [Fact]
    public async Task Viewer_ShowsVideoPagesWithoutDecoding_AndOneByOne()
    {
        var png = Png();
        var image = _temp.Combine("a_1.png");
        File.WriteAllBytes(image, png);
        var video = _temp.Combine("a_2.mp4");
        File.WriteAllBytes(video, [9]);
        using var viewer = new ViewerViewModel("投稿", PostPageSource.Open([image, video]), isBook: true, new ReaderOptions(Spread: true, RightToLeft: true, CoverAlone: false));
        await viewer.LoadTask;

        Assert.True(viewer.HasVideoPages);
        Assert.False(viewer.ShowsBookLayout);
        Assert.False(viewer.IsSpread); // 動画を見開きに並べない
        Assert.True(viewer.Options.Spread); // 見開きの設定は変えない
        Assert.NotNull(Assert.Single(viewer.DisplayedPages).Image);
        viewer.Next();
        await viewer.LoadTask;
        var page = Assert.Single(viewer.DisplayedPages);
        Assert.Equal((video, (string?)null, (System.Windows.Media.ImageSource?)null), (page.VideoPath, page.Error, page.Image));
    }

    // ---- ZIP の読み方 ----

    [Fact]
    public void Zip_PagesAreImagesInNaturalOrder()
    {
        var png = Png();
        var path = Zip("book.cbz", ("10.png", png), ("2.png", png), ("1.png", png), ("readme.txt", [1]), ("extra/", null), ("extra/3.jpg", png));

        using var book = ZipPageSource.Open(path);

        Assert.Equal(["1.png", "2.png", "10.png", "extra/3.jpg"], book.Pages);
        Assert.Equal(png, book.ReadPage(2));
    }

    [Fact]
    public void Zip_BrokenOrEmptyOrMissing_GivesReason()
    {
        File.WriteAllText(_temp.Combine("broken.zip"), "not a zip");
        Assert.Contains("壊れて", Assert.Throws<ReadingException>(() => ZipPageSource.Open(_temp.Combine("broken.zip"))).Message);
        Assert.Contains("画像がありません", Assert.Throws<ReadingException>(() => ZipPageSource.Open(Zip("text.zip", ("a.txt", [1])))).Message);
        Assert.Contains("見つかりません", Assert.Throws<ReadingException>(() => ZipPageSource.Open(_temp.Combine("none.zip"))).Message);
    }

    [Fact]
    public void Zip_LimitsHugePagesAndBombs()
    {
        var path = Zip("big.zip", ("1.png", new byte[1000]), ("2.png", new byte[20 * 1024 * 1024]));

        using (var limited = ZipPageSource.Open(path, new ReadingLimits(MaxPageBytes: 100)))
            Assert.Contains("大きすぎる", Assert.Throws<ReadingException>(() => limited.ReadPage(0)).Message);
        // 0 が 20 MB 続くページは極端に縮むので、展開爆弾として読まない
        using var book = ZipPageSource.Open(path);
        Assert.Contains("圧縮率", Assert.Throws<ReadingException>(() => book.ReadPage(1)).Message);
        Assert.Equal(1000, book.ReadPage(0).Length);
    }

    [Fact]
    public void Zip_IsOpenedReadOnly_AndTheFileIsUnchanged()
    {
        var path = Zip("book.zip", ("1.png", Png()));
        var before = File.ReadAllBytes(path);
        var stamp = File.GetLastWriteTimeUtc(path);

        using (var book = ZipPageSource.Open(path))
        {
            book.ReadPage(0);
            using var other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); // ほかのアプリも読める
        }

        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));
    }

    // ---- PDF（P2-2） ----

    private string WritePdf(string name, int pages)
    {
        var path = _temp.Combine("日本語のフォルダー", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, DemoLibrary.Pdf(pages, seed: 3));
        return path;
    }

    [Fact]
    public void Pdf_RendersPages_AtTheRequestedSize_FromAJapanesePath()
    {
        using var book = PdfPageSource.Open(WritePdf("架空の画集.pdf", 3));

        Assert.Equal(3, book.Pages.Count);
        var page = book.RenderPage(1, 1000); // 360×500pt のページ → 長辺 1000px
        Assert.Equal((720, 1000), (page.Width, page.Height));
        Assert.Equal(720 * 1000 * 4, page.Bgra.Length);
        Assert.Contains(Enumerable.Range(0, page.Bgra.Length / 4), i => page.Bgra[i * 4] != 0xFF || page.Bgra[i * 4 + 1] != 0xFF); // 白紙ではない
        Assert.All(Enumerable.Range(0, 100), i => Assert.Equal(0xFF, page.Bgra[i * 4 + 3])); // 不透明
    }

    [Fact]
    public void Pdf_BrokenOrMissing_GivesReason()
    {
        var broken = _temp.Combine("broken.pdf");
        File.WriteAllText(broken, "%PDF-1.4 not really");
        Assert.Contains("壊れて", Assert.Throws<ReadingException>(() => PdfPageSource.Open(broken)).Message);
        Assert.Contains("見つかりません", Assert.Throws<ReadingException>(() => PdfPageSource.Open(_temp.Combine("none.pdf"))).Message);
    }

    [Fact]
    public void Pdf_IsReadOnly_AndSafeFromManyThreads()
    {
        var path = WritePdf("並列.pdf", 6);
        var before = File.ReadAllBytes(path);

        using (var book = PdfPageSource.Open(path))
        {
            var sizes = Enumerable.Range(0, 24).AsParallel().Select(i => book.RenderPage(i % 6, 300).Height).ToList();
            Assert.All(sizes, h => Assert.Equal(300, h));
            using var other = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); // ほかのアプリも読める
        }

        Assert.Equal(before, File.ReadAllBytes(path));
        File.Delete(path); // 閉じたあとはファイルを手放している
    }

    [Fact]
    public async Task Pdf_OpensInTheViewer_AndResumes()
    {
        var (library, shell, _) = DemoShell();
        var row = Row(shell, "架空の画集");
        Assert.True(ShellViewModel.CanOpenInApp(row.Work));

        await shell.OpenCommand.ExecuteAsync(row);

        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal("1 / 4", viewer.PageText);
        await viewer.LoadTask;
        var image = Assert.IsAssignableFrom<BitmapSource>(Assert.Single(viewer.DisplayedPages).Image);
        Assert.Equal(ViewerViewModel.RenderLongSide, image.PixelHeight);
        viewer.Next();
        await viewer.LoadTask;
        Assert.Equal(2, viewer.DisplayedPages.Count);
        shell.CloseViewerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Equal(1, library.GetProgress(row.Work)!.Page);
    }

    // ---- PDF の目次と拡大の描き直し（v0.36.0） ----

    [Fact]
    public void Pdf_ReadsTheOutline_WithDepthAndPages()
    {
        var path = _temp.Combine("目次.pdf");
        File.WriteAllBytes(path, DemoLibrary.Pdf(5, seed: 3, outline:
            [("第一章 架空の朝", 0, 0), ("扉", 1, 1), ("本文", 2, 1), ("サイト", -1, 1), ("第二章", 4, 0), ("あとがき 🌙", 3, 1)]));

        using (var book = PdfPageSource.Open(path))
        {
            Assert.Equal(
                [new("第一章 架空の朝", 0, 0), new("扉", 1, 1), new("本文", 2, 1), new("サイト", -1, 1), new("第二章", 4, 0), new("あとがき 🌙", 3, 1)],
                book.Outline);
        }
        // 開ける範囲の外のページへの項目は、押せない（-1）
        using (var limited = PdfPageSource.Open(path, new ReadingLimits(MaxPages: 3)))
            Assert.Equal([0, 1, 2, -1, -1, -1], limited.Outline.Select(i => i.Page));

        using var plain = PdfPageSource.Open(WritePdf("目次なし.pdf", 2));
        Assert.Empty(plain.Outline);
    }

    [Fact]
    public async Task Pdf_Outline_IsShownInTheViewer_AndMovesToThePage()
    {
        var (_, shell, _) = DemoShell();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空の画集"));
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.OutlineTask;

        Assert.True(viewer.HasOutline);
        Assert.Equal(["表紙", "第 1 章 架空の朝", "　扉絵", "　見開き", "第 2 章 架空の夜"], viewer.OutlineItems.Select(i => i.Label));
        Assert.Equal(["1", "2", "2", "3", "4"], viewer.OutlineItems.Select(i => i.PageLabel));
        viewer.GoToOutlineCommand.Execute(3);
        Assert.Equal("4 / 4", viewer.PageText);
        viewer.GoToOutlineCommand.Execute(-1); // 飛び先がページでない項目: 動かない
        Assert.Equal("4 / 4", viewer.PageText);
    }

    [Fact]
    public async Task Pdf_IsRenderedAgain_WhenZoomedIn_AndBackOnTheNextPage()
    {
        var (_, shell, _) = DemoShell();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空の画集"));
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        int Shown() => Assert.IsAssignableFrom<BitmapSource>(viewer.DisplayedPages[0].Image).PixelHeight;
        Assert.Equal(ViewerViewModel.RenderLongSide, Shown());

        // 続けて拡大したときは、最後の倍率（200%）だけを描く
        viewer.ZoomInCommand.Execute(null);
        viewer.ZoomInCommand.Execute(null);
        viewer.ZoomInCommand.Execute(null);
        Assert.Equal(2, viewer.Zoom);
        await viewer.DetailTask;
        Assert.Equal(4800, Shown());
        Assert.Equal(4800, viewer.DetailLongSide);

        // 上限より大きくはしない・縮めたときは描き直さない
        viewer.ZoomInCommand.Execute(null);
        viewer.ZoomInCommand.Execute(null);
        await viewer.DetailTask;
        Assert.Equal(ViewerViewModel.MaxDetailLongSide, Shown());
        viewer.ResetZoomCommand.Execute(null);
        await viewer.DetailTask;
        Assert.Equal(ViewerViewModel.MaxDetailLongSide, Shown());

        // ページを移ると元の大きさ
        viewer.Next();
        await viewer.LoadTask;
        Assert.All(viewer.DisplayedPages, p => Assert.Equal(ViewerViewModel.RenderLongSide, ((BitmapSource)p.Image!).PixelHeight));
        Assert.Equal(ViewerViewModel.RenderLongSide, viewer.DetailLongSide);
    }

    [Fact]
    public async Task Pdf_ZoomRender_IsDropped_WhenThePageChangesFirst()
    {
        var (_, shell, _) = DemoShell();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空の画集"));
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;

        viewer.ZoomInCommand.Execute(null);
        var detail = viewer.DetailTask;
        viewer.Next(); // 描き直す前にページを移る
        await detail;
        await viewer.LoadTask;
        Assert.All(viewer.DisplayedPages, p => Assert.Equal(ViewerViewModel.RenderLongSide, ((BitmapSource)p.Image!).PixelHeight));
    }

    [Fact]
    public void Images_AreNotRenderedAgain_WhenZoomedIn()
    {
        using var viewer = new ViewerViewModel("架空", new FakeBook(2), isBook: true, new ReaderOptions(false, false, true));
        viewer.ZoomInCommand.Execute(null);
        Assert.Same(Task.CompletedTask, viewer.DetailTask);
        Assert.False(viewer.HasOutline);
    }

    // ---- 見開き ----

    [Fact]
    public void Spreads_CoverAloneThenPairs()
    {
        Assert.Equal([[0], [1, 2], [3, 4]], SpreadLayout.Build(5, spread: true, coverAlone: true));
        Assert.Equal([[0], [1, 2], [3]], SpreadLayout.Build(4, spread: true, coverAlone: true));
        Assert.Equal([[0, 1], [2, 3]], SpreadLayout.Build(4, spread: true, coverAlone: false));
        Assert.Equal([[0], [1], [2]], SpreadLayout.Build(3, spread: false, coverAlone: true));
        Assert.Empty(SpreadLayout.Build(0, spread: true, coverAlone: true));
        Assert.Equal(1, SpreadLayout.IndexOfPage(SpreadLayout.Build(5, true, true), 2));
    }

    // ---- ビューア ----

    private sealed class FakeBook(int pages, int? broken = null) : IPageSource
    {
        private static readonly byte[] Image = Png();

        public IReadOnlyList<string> Pages { get; } = Enumerable.Range(1, pages).Select(i => $"{i:000}.png").ToList();

        public bool Disposed { get; private set; }

        public byte[] ReadPage(int index) => index == broken ? [1, 2, 3] : Image;

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task Viewer_RightToLeftSpread_ShowsFirstPageOnTheRight_AndLeftArrowGoesForward()
    {
        using var viewer = new ViewerViewModel("本", new FakeBook(5), isBook: true, new ReaderOptions(Spread: true, RightToLeft: true, CoverAlone: true));
        await viewer.LoadTask;
        Assert.Equal("1 / 5", viewer.PageText);
        Assert.Equal(System.Windows.HorizontalAlignment.Center, Assert.Single(viewer.DisplayedPages).Align); // 1 枚は中央

        viewer.Left(); // 右綴じでは ← が次
        await viewer.LoadTask;

        Assert.Equal("2-3 / 5", viewer.PageText);
        Assert.Equal([2, 1], viewer.DisplayedPages.Select(p => p.Index)); // 読む順の 1 枚目（2 ページ目）が右
        Assert.All(viewer.DisplayedPages, p => Assert.NotNull(p.Image));
        // 見開きは中央に寄せ、間にすき間を空ける
        Assert.Equal([System.Windows.HorizontalAlignment.Right, System.Windows.HorizontalAlignment.Left], viewer.DisplayedPages.Select(p => p.Align));
        Assert.Equal(PageView.SpreadGap, viewer.DisplayedPages[0].Gap.Right + viewer.DisplayedPages[1].Gap.Left);

        viewer.IsRightToLeft = false;
        await viewer.LoadTask;
        Assert.Equal([1, 2], viewer.DisplayedPages.Select(p => p.Index));
        viewer.Right(); // 左綴じでは → が次
        Assert.Equal("4-5 / 5", viewer.PageText);
    }

    [Fact]
    public async Task Viewer_ChangingLayout_KeepsTheCurrentPage()
    {
        using var viewer = new ViewerViewModel("本", new FakeBook(8), isBook: true, new ReaderOptions(true, true, true), startPage: 5);
        Assert.Equal("6-7 / 8", viewer.PageText);
        ReaderOptions? saved = null;
        viewer.OptionsChanged += o => saved = o;

        viewer.IsSpread = false;

        Assert.Equal("6 / 8", viewer.PageText);
        Assert.Equal(new ReaderOptions(false, true, true), saved);
        viewer.CoverAlone = false;
        viewer.IsSpread = true;
        Assert.Equal("5-6 / 8", viewer.PageText);
        await viewer.LoadTask;
    }

    [Fact]
    public async Task Viewer_BrokenPage_ShowsReason_AndOtherPagesStillWork()
    {
        using var viewer = new ViewerViewModel("本", new FakeBook(3, broken: 1), isBook: true, new ReaderOptions(false, true, true));
        viewer.Next();
        await viewer.LoadTask;

        var page = Assert.Single(viewer.DisplayedPages);
        Assert.Null(page.Image);
        Assert.Contains("画像として読めません", page.Error);

        viewer.Next();
        await viewer.LoadTask;
        Assert.NotNull(Assert.Single(viewer.DisplayedPages).Image);
    }

    [Fact]
    public void Viewer_DecodesHugeImagesSmaller()
    {
        var image = ViewerViewModel.DecodeImage(Png(ViewerViewModel.MaxDecodeSide + 808, 10));
        Assert.Equal(ViewerViewModel.MaxDecodeSide, image.PixelWidth);
    }

    [Fact]
    public void Viewer_ZoomAndRotate_ResetOnPageChange()
    {
        using var viewer = new ViewerViewModel("画像", new FakeBook(2), isBook: false, new ReaderOptions(true, true, true));
        Assert.False(viewer.IsSpread); // 画像は 1 枚ずつ、左から右
        Assert.False(viewer.IsRightToLeft);
        viewer.ZoomInCommand.Execute(null);
        viewer.ZoomInCommand.Execute(null);
        viewer.RotateCommand.Execute(null);
        Assert.Equal(1.5, viewer.Zoom);
        Assert.Equal(90, viewer.Rotation);

        viewer.Next();

        Assert.Equal(1, viewer.Zoom);
        Assert.Equal(0, viewer.Rotation);
        Assert.Equal("002.png", viewer.Title); // 画像はページの名前（作品のタイトル）を出す
    }

    // ---- GIF・スライドショー・しおり（v0.31.0） ----

    private static byte[] Gif(int frames, int width = 6, int height = 4)
    {
        var encoder = new GifBitmapEncoder();
        for (var i = 0; i < frames; i++)
        {
            var pixels = Enumerable.Repeat((byte)(i * 60), width * height).ToArray();
            encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width)));
        }
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    private sealed class BytesSource(params byte[][] pages) : IPageSource
    {
        public IReadOnlyList<string> Pages { get; } = pages.Select((_, i) => $"{i + 1}.gif").ToList();

        public byte[] ReadPage(int index) => pages[index];

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task Gif_IsDrawnFrameByFrame_StillOnesAreOrdinaryImages()
    {
        var gif = AnimatedImage.Decode(Gif(3), ViewerViewModel.MaxDecodeSide);
        Assert.IsType<GifAnimation>(gif);
        Assert.Equal(3, gif.FrameCount);
        Assert.Equal((6, 4), (gif.Width, gif.Height));
        Assert.All(gif.Delays, d => Assert.True(d >= TimeSpan.FromMilliseconds(20)));
        Assert.True(gif.First.IsFrozen);
        Assert.Equal((6, 4), (gif.First.PixelWidth, gif.First.PixelHeight));
        using (var cursor = gif.CreateCursor())
        {
            var shown = new List<uint> { cursor.Canvas[0] };
            for (var i = 0; i < 3; i++)
            {
                cursor.Advance();
                shown.Add(cursor.Canvas[0]);
            }
            Assert.Equal(3, shown.Take(3).Distinct().Count()); // コマごとに違う絵
            Assert.Equal(shown[0], shown[3]); // 最後の次は最初に戻る
            Assert.Equal(0, cursor.Index);
            Assert.All(shown, c => Assert.Equal(0xFFu, c >> 24)); // 不透明
        }
        Assert.Null(AnimatedImage.Decode(Gif(1), ViewerViewModel.MaxDecodeSide)); // 1 コマは動かさない
        Assert.Null(AnimatedImage.Decode(Png(), ViewerViewModel.MaxDecodeSide));
        Assert.Null(AnimatedImage.Decode([(byte)'G', (byte)'I', (byte)'F', (byte)'8', 9, 9, 9], ViewerViewModel.MaxDecodeSide)); // 壊れた GIF
        Assert.Null(AnimatedImage.Decode(Gif(2, width: 40), maxSide: 20)); // 大きすぎるものは動かさない

        using var viewer = new ViewerViewModel("画像", new BytesSource(Gif(2), Gif(1)), isBook: false, new ReaderOptions(false, false, true));
        await viewer.LoadTask;
        var page = Assert.Single(viewer.DisplayedPages);
        Assert.Equal(2, page.Animation?.FrameCount);
        Assert.Same(page.Animation!.First, page.Image); // 動かないときは最初のコマを出す
        viewer.Next();
        await viewer.LoadTask;
        Assert.Null(Assert.Single(viewer.DisplayedPages).Animation);
        Assert.NotNull(viewer.DisplayedPages[0].Image);
    }

    /// <summary>1 コマの WebP（RIFF の中の VP8 / VP8L のチャンク）を並べて、動く WebP を作る。</summary>
    private static byte[] AnimatedWebp(IReadOnlyList<byte[]> stillWebps, int width, int height, int durationMs)
    {
        using var body = new MemoryStream();
        void Chunk(string id, ReadOnlySpan<byte> payload)
        {
            body.Write(System.Text.Encoding.ASCII.GetBytes(id));
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(size, (uint)payload.Length);
            body.Write(size);
            body.Write(payload);
            if (payload.Length % 2 == 1)
                body.WriteByte(0);
        }
        static byte[] U24(int value) => [(byte)value, (byte)(value >> 8), (byte)(value >> 16)];

        Chunk("VP8X", [0x12, 0, 0, 0, .. U24(width - 1), .. U24(height - 1)]); // 動く・透過あり
        Chunk("ANIM", [0, 0, 0, 0, 0, 0]); // 背景色・繰り返し回数（0 = ずっと）
        foreach (var still in stillWebps)
        {
            // 1 コマの WebP の "RIFF....WEBP" の後ろ（VP8 / VP8L / ALPH のチャンク）をそのまま入れる
            byte[] frame = [.. U24(0), .. U24(0), .. U24(width - 1), .. U24(height - 1), .. U24(durationMs), 0x02, .. still.AsSpan(12)];
            Chunk("ANMF", frame);
        }
        var bytes = body.ToArray();
        var output = new byte[12 + bytes.Length];
        "RIFF"u8.CopyTo(output);
        BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(4), (uint)(4 + bytes.Length));
        "WEBP"u8.CopyTo(output.AsSpan(8));
        bytes.CopyTo(output, 12);
        return output;
    }

    private static byte[] StillWebp(byte gray, int width = 6, int height = 4)
    {
        using var bitmap = new SkiaSharp.SKBitmap(width, height);
        bitmap.Erase(new SkiaSharp.SKColor(gray, gray, gray));
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Webp, 100);
        return data.ToArray();
    }

    [Fact]
    public void Animator_ChangesWhatTheImageShows()
    {
        // 2026-10-30 ユーザー指摘（v0.33.0）: 画面の GIF が動かない。描き替えた絵が Image に出ているかを確かめる
        var shown = StaRunner.Run(() =>
        {
            var gif = AnimatedImage.Decode(Gif(3), ViewerViewModel.MaxDecodeSide)!;
            var image = new System.Windows.Controls.Image { Width = 6, Height = 4, Stretch = Stretch.Fill };
            MediaShelf.App.Views.ImageAnimator.SetAnimation(image, gif);
            var pixels = new List<uint>();
            for (var i = 0; i < 4; i++)
            {
                // 画面に描かれる絵（ウィンドウを出さずに描いたもの）で確かめる
                image.Measure(new System.Windows.Size(6, 4));
                image.Arrange(new System.Windows.Rect(0, 0, 6, 4));
                var rendered = new RenderTargetBitmap(6, 4, 96, 96, PixelFormats.Pbgra32);
                rendered.Render(image);
                pixels.Add(Pixel(rendered));
                MediaShelf.App.Views.ImageAnimator.Step(image);
            }
            MediaShelf.App.Views.ImageAnimator.SetAnimation(image, null);
            return (pixels, image.Source);
        });
        Assert.Equal(3, shown.pixels.Take(3).Distinct().Count());
        Assert.Equal(shown.pixels[0], shown.pixels[3]);
        Assert.Null(shown.Source); // 止めると何も出さない（下の最初のコマの Image が見える）
    }

    [Fact]
    public void Pacer_KeepsTheRealSpeed_EvenWhenTheScreenIsRedrawnLessOften()
    {
        // 2026-10-30 ユーザー指摘（v0.34.0）: 少し遅い。20ms ごとの GIF を、画面の描き直し（約 16.7ms ごと・ときどき 31ms）で進める
        var pacer = new FramePacer(Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 135).ToList());
        Assert.Equal(0, pacer.Advance(TimeSpan.Zero)); // 数え始め
        var steps = 0;
        var now = TimeSpan.Zero;
        for (var i = 1; now < TimeSpan.FromSeconds(2); i++)
        {
            now += TimeSpan.FromMilliseconds(i % 3 == 0 ? 31.25 : 16.7);
            steps += pacer.Advance(now);
        }
        var expected = (int)(now.TotalMilliseconds / 20);
        Assert.InRange(steps, expected - 1, expected); // 描き直しが遅れてもコマを飛ばして追いつく
        Assert.Equal(steps % 135, pacer.Index);

        // 画面から外れて長く止まっていたら、追いつかずに今から数え直す
        Assert.Equal(0, pacer.Advance(now + TimeSpan.FromSeconds(5)));
        pacer.Pause();
        Assert.Equal(0, pacer.Advance(now + TimeSpan.FromSeconds(9)));
        Assert.Equal(1, pacer.Advance(now + TimeSpan.FromSeconds(9) + TimeSpan.FromMilliseconds(20)));
    }

    [Fact]
    public void Gif_LongAnimationsArePlayedToo()
    {
        // 2026-10-30 ユーザー指摘: 480×480・135 コマの GIF が動かなかった（全部のコマを先に作ると 119 MB で上限を超えていた）
        var gif = AnimatedImage.Decode(Gif(135, width: 480, height: 480), ViewerViewModel.MaxDecodeSide);
        Assert.NotNull(gif);
        Assert.Equal(135, gif.FrameCount);
        using var cursor = gif.CreateCursor();
        for (var i = 0; i < 135; i++)
            cursor.Advance();
        Assert.Equal(0, cursor.Index);
    }

    [Fact]
    public async Task Webp_IsDrawnFrameByFrame_StillOnesAreOrdinaryImages()
    {
        var animated = AnimatedWebp([StillWebp(10), StillWebp(120), StillWebp(250)], 6, 4, 80);
        Assert.True(WebpAnimation.IsAnimatedWebp(animated));
        var webp = AnimatedImage.Decode(animated, ViewerViewModel.MaxDecodeSide);
        Assert.IsType<WebpAnimation>(webp);
        Assert.Equal(3, webp.FrameCount);
        Assert.Equal((6, 4), (webp.First.PixelWidth, webp.First.PixelHeight));
        Assert.All(webp.Delays, d => Assert.Equal(TimeSpan.FromMilliseconds(80), d));
        using (var cursor = webp.CreateCursor())
        {
            var first = cursor.Canvas[0];
            Assert.Equal(first, Pixel(webp.First));
            cursor.Advance();
            cursor.Advance();
            Assert.Equal(2, cursor.Index);
            Assert.NotEqual(first, cursor.Canvas[0]); // コマごとに違う絵
            cursor.Advance();
            Assert.Equal((0, first), (cursor.Index, cursor.Canvas[0])); // 最初に戻る
        }
        Assert.Null(AnimatedImage.Decode(StillWebp(10), ViewerViewModel.MaxDecodeSide)); // 動かないものは null
        Assert.Null(AnimatedImage.Decode(animated, maxSide: 3)); // 大きすぎるものは動かさない
        Assert.Null(AnimatedImage.Decode([.. animated.AsSpan(0, 40)], ViewerViewModel.MaxDecodeSide)); // 途中で切れたもの

        using var viewer = new ViewerViewModel("画像", new BytesSource(animated), isBook: false, new ReaderOptions(false, false, true));
        await viewer.LoadTask;
        Assert.Equal(3, Assert.Single(viewer.DisplayedPages).Animation?.FrameCount);
    }

    private static uint Pixel(BitmapSource image)
    {
        var pixels = new uint[image.PixelWidth * image.PixelHeight];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        return pixels[0];
    }

    [Fact]
    public async Task Slideshow_AdvancesAndStopsAtTheEnd_AndTheIntervalIsRemembered()
    {
        using var viewer = new ViewerViewModel("画像", new FakeBook(3), isBook: false, new ReaderOptions(false, false, true, SlideshowSeconds: 10), startPage: 2);
        Assert.Equal(10, viewer.SlideshowSeconds);
        ReaderOptions? saved = null;
        viewer.OptionsChanged += o => saved = o;

        viewer.ToggleSlideshow(); // 最後のページからなら最初から
        Assert.True(viewer.IsSlideshow);
        Assert.Equal(0, viewer.CurrentPage);
        viewer.AdvanceSlideshow();
        Assert.Equal(1, viewer.CurrentPage);
        viewer.AdvanceSlideshow();
        Assert.Equal(2, viewer.CurrentPage);
        Assert.False(viewer.IsSlideshow); // 最後のページで止まる
        viewer.AdvanceSlideshow();
        Assert.Equal(2, viewer.CurrentPage);

        viewer.SetSlideshowSecondsCommand.Execute("3");
        Assert.Equal(3, saved?.SlideshowSeconds);
        viewer.SetSlideshowSecondsCommand.Execute("7"); // 選択肢にない
        Assert.Equal(3, viewer.SlideshowSeconds);
        await viewer.LoadTask;

        using var one = new ViewerViewModel("画像", new FakeBook(1), isBook: false, new ReaderOptions(false, false, true, SlideshowSeconds: 4));
        Assert.Equal(5, one.SlideshowSeconds); // 選択肢にない間隔は既定に
        one.ToggleSlideshow();
        Assert.False(one.IsSlideshow); // 1 枚では始めない
    }

    [Fact]
    public async Task Bookmarks_ToggleOnTheShownPages()
    {
        using var viewer = new ViewerViewModel("本", new FakeBook(6), isBook: true, new ReaderOptions(Spread: true, RightToLeft: true, CoverAlone: true), startPage: 1);
        var changes = new List<(int, bool)>();
        viewer.BookmarkChanged += (page, on) => changes.Add((page, on));
        viewer.LoadBookmarks([4, 99, -1, 4]);
        Assert.Equal([4], viewer.Bookmarks); // 範囲外・重なりは捨てる
        Assert.False(viewer.IsBookmarked); // 2-3 ページ

        viewer.ToggleBookmark();
        Assert.Equal([1, 4], viewer.Bookmarks);
        Assert.True(viewer.IsBookmarked);
        Assert.Equal(["2 ページ", "5 ページ"], viewer.BookmarkItems.Select(b => b.Label));

        viewer.GoToBookmarkCommand.Execute(4);
        Assert.Equal("4-5 / 6", viewer.PageText);
        Assert.True(viewer.IsBookmarked); // 見開きのどちらかにある
        viewer.ToggleBookmark();
        Assert.Equal([1], viewer.Bookmarks);
        Assert.Equal([(1, true), (4, false)], changes);
        await viewer.LoadTask;

        using var images = new ViewerViewModel("画像", new FakeBook(2), isBook: false, new ReaderOptions(false, false, true));
        images.ToggleBookmark(); // 画像には付けない
        Assert.Empty(images.Bookmarks);
    }

    [Fact]
    public async Task Bookmarks_AreSavedPerWork_AndComeBackWhenReopened()
    {
        var (library, shell, settings) = DemoShell();
        var row = Row(shell, "架空のまんが 第1巻");
        await shell.OpenCommand.ExecuteAsync(row);
        shell.Viewer!.Left(); // 2-3 ページ
        shell.Viewer.ToggleBookmark();
        shell.Viewer.SetSlideshowSecondsCommand.Execute("10");
        shell.CloseViewerCommand.Execute(null);
        await shell.WhenProgressSaved();
        Assert.Equal([1], library.GetBookmarks(row.Work));

        var again = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(settings)));
        again.Reload();
        await again.OpenCommand.ExecuteAsync(Row(again, "架空のまんが 第1巻"));
        Assert.Equal([1], again.Viewer!.Bookmarks);
        Assert.Equal(10, again.Viewer.SlideshowSeconds);
        again.Viewer.ToggleBookmark();
        again.CloseViewerCommand.Execute(null);
        await again.WhenProgressSaved();
        Assert.Empty(library.GetBookmarks(row.Work));
        Assert.Empty(library.GetBookmarks(Row(again, "第2巻").Work)); // ほかの巻には付かない
    }

    // ---- 一覧から開く ----

    /// <param name="prepare">走査の前に架空のライブラリ（引数はそのフォルダー）へファイルを足す。</param>
    /// <summary>
    /// ビューアの上の帯の★（2026-12-16 ユーザー希望「ビュワーでも作品を評価できるようにしてほしい」）: 押すと付き、同じ★で外れる。
    /// 続けて押しても最後のものが残り、ほかの作品へ移って戻っても、開き直しても同じ。ライブラリの外のファイルには出さない。
    /// </summary>
    [Fact]
    public async Task Viewer_StarsRateTheViewedWork()
    {
        var (library, shell, _) = DemoShell();
        var row = Row(shell, "架空のまんが 第1巻");
        var id = row.Work.Id;
        int Saved() => library.ListWorks().Single(w => w.Id == id).Rating;
        Assert.False(shell.CanRateViewed);
        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal((5, 0), (shell.ViewedStars.Count, shell.ViewedRating));

        await shell.PressStarCommand.ExecuteAsync(shell.ViewedStars[3]);
        Assert.Equal((4, 4), (shell.ViewedRating, Saved()));
        Assert.Equal([true, true, true, true, false], shell.ViewedStars.Select(s => s.IsOn));
        Assert.EndsWith("★4にしました", shell.StatusText, StringComparison.Ordinal);

        var first = shell.RateViewedAsync(1);
        Assert.Equal(1, shell.ViewedRating); // 書き終わる前に、見た目が変わる
        await Task.WhenAll(first, shell.RateViewedAsync(5), shell.RateViewedAsync(2));
        Assert.Equal((2, 2), (shell.ViewedRating, Saved()));

        shell.ViewerCurrent = shell.ViewerItems.First(r => r.Title.Contains("第2巻", StringComparison.Ordinal));
        for (var i = 0; i < 200 && shell.ActionWork?.Work.Id == id; i++)
            await Task.Delay(20);
        Assert.Equal(0, shell.ViewedRating);
        shell.CloseViewerCommand.Execute(null);
        Assert.False(shell.CanRateViewed);
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        Assert.Equal(2, shell.ViewedRating);

        await shell.PressStarCommand.ExecuteAsync(shell.ViewedStars[1]); // 同じ★: 外す
        Assert.Equal((0, 0), (shell.ViewedRating, Saved()));
        shell.CloseViewerCommand.Execute(null);

        var outside = _temp.Combine("外の画像.png");
        File.WriteAllBytes(outside, Png());
        await shell.OpenFileAsync(outside);
        Assert.NotNull(shell.ActionWork);
        Assert.False(shell.CanRateViewed);
        await shell.RateViewedAsync(3);
        Assert.Equal("ライブラリに入っていないファイルには、評価を付けられません", shell.StatusText);
    }

    [Theory]
    [InlineData(System.Windows.Input.Key.D0, 0)]
    [InlineData(System.Windows.Input.Key.D5, 5)]
    [InlineData(System.Windows.Input.Key.NumPad6, 6)]
    [InlineData(System.Windows.Input.Key.D7, null)]
    [InlineData(System.Windows.Input.Key.I, null)]
    public void RatingKeys(System.Windows.Input.Key key, int? rating) => Assert.Equal(rating, MediaShelf.App.Views.ShellView.RatingOf(key));

    private (LibraryService Library, ShellViewModel Shell, string Settings) DemoShell(Action<string>? prepare = null)
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var root = DemoLibrary.Create(_temp.Combine("E"));
        prepare?.Invoke(root);
        library.AddRoot(root);
        library.ScanRoot(library.GetRoots().Single());
        var settings = _temp.Combine("data", "settings.json");
        var shell = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(settings)));
        shell.Reload();
        return (library, shell, settings);
    }

    private static WorkRow Row(ShellViewModel shell, string title) => shell.Works.First(w => w.Title.Contains(title, StringComparison.Ordinal));

    // ---- タブごとのビューア（2026-11-12 ユーザー希望「ビュワーもタブで管理できるようにしたい」） ----

    [Fact]
    public async Task Viewer_StaysInItsTab_AndComesBackWhenTheTabIsSelected()
    {
        var (library, shell, _) = DemoShell();
        var row = Row(shell, "架空のまんが 第1巻");
        await shell.OpenCommand.ExecuteAsync(row);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        viewer.Next();
        var bookTab = shell.ActiveTab;
        Assert.Equal(row.Title, bookTab.Title); // タブの名前は見ている作品

        shell.NewTabCommand.Execute(null);
        Assert.Null(shell.Viewer); // ほかのタブでは一覧
        Assert.True(shell.SelectedNav.IsHome);
        Assert.Equal(row.Title, bookTab.Title);

        shell.ActiveTab = bookTab;
        Assert.Same(viewer, shell.Viewer); // 閉じずに、同じページのまま戻る
        Assert.Equal(1, viewer.CurrentPage);
        Assert.Same(row, shell.ViewerCurrent);

        // ビューアのあるタブを閉じると、ビューアも閉じて続きからを残す
        shell.CloseTabCommand.Execute(bookTab);
        Assert.Null(shell.Viewer);
        Assert.Single(shell.ScreenTabs);
        await shell.WhenProgressSaved();
        Assert.Equal(1, library.GetProgress(row.Work)!.Page);
    }

    [Fact]
    public async Task OpenInNewTab_OpensTheViewerInANewTab_KeepingTheList()
    {
        var (_, shell, _) = DemoShell();
        var listTab = shell.ActiveTab;
        var row = Row(shell, "架空のまんが 第2巻");
        Assert.True(row.OpensInViewer);

        shell.OpenItemInNewTabCommand.Execute(row);
        for (var i = 0; i < 100 && shell.Viewer is null; i++)
            await Task.Delay(50); // 開くのは裏で読み込んでから

        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.NotSame(listTab, shell.ActiveTab);
        Assert.Equal(row.Title, shell.ActiveTab.Title);
        shell.ActiveTab = listTab;
        Assert.Null(shell.Viewer);
        Assert.Contains(shell.Works, w => w.Work.Id == row.Work.Id);
    }

    // ---- 情報の欄（v0.67.0） ----

    /// <summary>
    /// v0.67.0（2026-11-04 ユーザー希望「ビュワーを開いたときにファイルの情報も見れるように（タグとかファイル名とかサイズとか作成日時とか）」）:
    /// 情報の欄にファイル名・場所・種類・容量・作成/更新日時・作者・タグ、今のページのファイル名と画像の大きさを出す。出しているかは覚える。
    /// </summary>
    [Fact]
    public async Task WorkInfo_ShowsTheFileNameSizeDatesTagsAndThePage_AndIsRemembered()
    {
        var (library, shell, settings) = DemoShell();
        var work = Row(shell, "架空のまんが 第1巻").Work;
        library.SetWorkTags(work, ["ジャンル:SF"]);
        shell.Reload();
        var row = Row(shell, "架空のまんが 第1巻");
        var path = library.FullPathOf(row.Work, library.GetRoots())!;
        File.SetCreationTime(path, new DateTime(2024, 1, 2, 3, 4, 0));
        File.SetLastWriteTime(path, new DateTime(2024, 5, 6, 7, 8, 0));

        await shell.OpenCommand.ExecuteAsync(row);
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        await viewer.LoadTask;
        Assert.False(shell.IsWorkInfoVisible); // 既定はしまっている
        Assert.Empty(shell.WorkInfoRows);

        shell.ToggleWorkInfoCommand.Execute(null);
        await shell.WhenWorkInfoLoaded();
        Assert.True(shell.IsWorkInfoVisible);
        var info = shell.WorkInfoRows.ToDictionary(r => r.Label, r => r.Value);
        Assert.Equal("202401 架空のまんが 第1巻.zip", info["ファイル名"]);
        Assert.Equal(row.LocationLabel, info["場所"]);
        Assert.DoesNotContain(Path.GetPathRoot(path)!, info["場所"]); // 実際のパスは出さない（ルートの名前から）
        Assert.Equal("ドキュメント・ファイル・ZIP", info["種類"]);
        Assert.Contains($"{row.Work.SizeBytes:N0} バイト", info["容量"]);
        Assert.Equal("2024/01/02 03:04", info["作成日時"]);
        Assert.Equal("2024/05/06 07:08", info["更新日時"]);
        Assert.Equal("架空作者", info["作者"]);
        Assert.Equal([new WorkInfoTag("ジャンル:SF", null)], shell.WorkInfoTags);
        var page = shell.PartInfoRows.ToDictionary(r => r.Label, r => r.Value);
        Assert.Equal("1 / 3", page["ページ"]);
        Assert.Equal("001.png", page["ページのファイル"]);
        Assert.Equal("360 × 500 px", page["画像の大きさ"]);

        viewer.Next(); // ページを送ると、ページの行も変わる
        await viewer.LoadTask;
        Assert.Contains(shell.PartInfoRows, r => r.Value == "002.png");

        // 2026-11-23 ユーザー指摘「情報を出したのに次回開いたときは消える」: 開いている間の出し入れも覚え、次に開くと出したまま
        shell.CloseViewerCommand.Execute(null);
        Assert.False(shell.IsWorkInfoVisible); // 見ている作品がなければ出さない
        Assert.True(shell.ShowWorkInfoOnOpen);
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        Assert.True(shell.IsWorkInfoVisible);
        shell.ToggleWorkInfoCommand.Execute(null); // しまうと、次に開いたときもしまっている
        shell.CloseViewerCommand.Execute(null);
        Assert.False(shell.ShowWorkInfoOnOpen);
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        Assert.False(shell.IsWorkInfoVisible);
        shell.CloseViewerCommand.Execute(null);

        // 設定「開いたら情報の欄を出す」を入れると、開くたびに出す（次の起動にも残る）
        shell.ShowWorkInfoOnOpen = true;
        var again = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(settings)));
        again.Reload();
        Assert.True(again.ShowWorkInfoOnOpen);
        await again.OpenCommand.ExecuteAsync(Row(again, "架空のまんが 第1巻"));
        await again.WhenWorkInfoLoaded();
        Assert.True(again.IsWorkInfoVisible);
        Assert.NotEmpty(again.WorkInfoRows);
        again.ToggleWorkInfoCommand.Execute(null); // その場でしまえる（しまったことも覚える）
        Assert.False(again.IsWorkInfoVisible);
        Assert.Empty(again.WorkInfoRows);
        Assert.False(again.ShowWorkInfoOnOpen);
        again.CloseViewerCommand.Execute(null);
        await again.OpenCommand.ExecuteAsync(Row(again, "架空のまんが 第2巻"));
        Assert.False(again.IsWorkInfoVisible); // 開き直しても、しまったまま
    }

    /// <summary>
    /// v0.68.0（2026-11-05 ユーザー希望「タグをクリックしたらそのタグのギャラリーに飛ばしたい（同一メディアのすべてを対象）」、
    /// 「タグの背景色を信頼度でメーター」）: AI のタグは信頼率つきで前に並び、押すとビューアを閉じて、見ていた作品のメディアをそのタグだけで絞り込む。
    /// </summary>
    [Fact]
    public async Task WorkInfo_TagsCarryTheAiScore_AndClickingOneShowsThatTagInTheWorksMedia()
    {
        var (library, shell, _) = DemoShell();
        var first = Row(shell, "架空のまんが 第1巻").Work;
        var second = Row(shell, "架空のまんが 第2巻").Work;
        library.SetWorkTags(first, ["自分のタグ"]);
        library.ApplyAiTags(new Dictionary<string, IReadOnlyList<(string Name, double Score)>>
        {
            [first.Id] = [("長い髪", 0.913), ("笑顔", 0.62)],
            [second.Id] = [("長い髪", 0.8)],
        });
        shell.Reload();
        shell.ShowWorkInfoOnOpen = true;
        shell.SearchText = "第1巻"; // 検索の絞り込みは、タグを押すと外れる
        await shell.OpenCommand.ExecuteAsync(Row(shell, "架空のまんが 第1巻"));
        await shell.WhenWorkInfoLoaded();

        Assert.Equal([("長い髪", "91%"), ("笑顔", "62%"), ("自分のタグ", "")], shell.WorkInfoTags.Select(t => (t.Name, t.ScoreText)));
        Assert.Equal(0.913, shell.WorkInfoTags[0].Meter, 3);
        Assert.False(shell.WorkInfoTags[2].HasScore);

        shell.ShowTagGalleryCommand.Execute(shell.WorkInfoTags[0]);

        Assert.Null(shell.Viewer);
        Assert.Equal("", shell.SearchText);
        var nav = Assert.IsType<NavItem>(shell.SelectedNav);
        Assert.True(nav.Filter!(first));
        Assert.Equal(["長い髪"], shell.ActiveTagFilters.Select(t => t.Name));
        Assert.Equal(new[] { first.Id, second.Id }.Order(StringComparer.Ordinal), shell.Works.Select(w => w.Work.Id).Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// v0.68.1（2026-11-05 ユーザー報告「フォルダーA内の画像しかヒットしない」）: フォルダーにまとめたグループの中から開いても、
    /// タグを押したらグループから出て、同じメディアの別のフォルダーの作品も出す。
    /// </summary>
    [Fact]
    public async Task ShowTagGallery_FromInsideAGroup_LeavesTheGroupAndShowsTheWholeMedia()
    {
        var (library, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.First(n => n.IsMedia);
        shell.GroupBy = GroupBy.Folder; // メディアの画面で選ぶ（2026-11-22 からメディアの既定はフォルダーの階層）
        shell.GroupDisplay = GroupDisplay.Folders;
        var media = shell.SelectedNav;
        var rows = shell.Works.ToList();
        var first = rows[0];
        var other = rows.First(r => r.GroupLabel != first.GroupLabel); // 同じメディアの別のフォルダー
        library.SetWorkTags(first.Work, ["タグA"]);
        library.SetWorkTags(other.Work, ["タグA"]);
        shell.Reload();
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().First(c => c.Label == first.GroupLabel));
        Assert.True(shell.IsInGroup);
        shell.ShowWorkInfoOnOpen = true;
        await shell.OpenCommand.ExecuteAsync(shell.Works.First(r => r.Work.Id == first.Work.Id));
        await shell.WhenWorkInfoLoaded();

        shell.ShowTagGalleryCommand.Execute(shell.WorkInfoTags.Single(t => t.Name == "タグA"));

        Assert.Same(media, shell.SelectedNav);
        Assert.False(shell.IsInGroup);
        Assert.Equal(new[] { first.Work.Id, other.Work.Id }.Order(StringComparer.Ordinal), shell.Works.Select(w => w.Work.Id).Order(StringComparer.Ordinal));
        // v0.69.1（2026-11-05 ユーザー希望「タグクリックで出したメディアはフォルダ分けしないでほしい」）: フォルダーのカードにせず作品を平らに並べる
        Assert.True(shell.IsTagJump);
        Assert.Empty(shell.Items.OfType<GroupCard>());
        Assert.Equal(shell.Works.Select(w => w.Work.Id).Order(StringComparer.Ordinal),
            shell.Items.OfType<WorkRow>().Select(w => w.Work.Id).Order(StringComparer.Ordinal));
        Assert.DoesNotContain(shell.Rows, r => r is GroupHeaderRow);
        Assert.Equal(GroupDisplay.Folders, shell.GroupDisplay); // 表示の設定は変えない

        // そのタグの絞り込みを外したら、ふだんのフォルダーのカードに戻る
        shell.RemoveTagFilterCommand.Execute(shell.ActiveTagFilters.Single());
        Assert.False(shell.IsTagJump);
        Assert.NotEmpty(shell.Items.OfType<GroupCard>());
    }

    /// <summary>v0.69.1: 見出しで分ける表示でも、タグから来た一覧には見出しを入れない。項目を切り替えたらふだんに戻る。</summary>
    [Fact]
    public async Task ShowTagGallery_WithSectionHeaders_ShowsNoHeaders_UntilTheNavChanges()
    {
        var (library, shell, _) = DemoShell();
        shell.GroupBy = GroupBy.Folder;
        shell.GroupDisplay = GroupDisplay.Sections;
        shell.SelectedNav = shell.NavItems.First(n => n.IsMedia);
        var rows = shell.Works.ToList();
        var first = rows[0];
        var other = rows.First(r => r.GroupLabel != first.GroupLabel);
        library.SetWorkTags(first.Work, ["タグA"]);
        library.SetWorkTags(other.Work, ["タグA"]);
        shell.Reload();
        shell.ShowWorkInfoOnOpen = true;
        await shell.OpenCommand.ExecuteAsync(shell.Works.First(r => r.Work.Id == first.Work.Id));
        await shell.WhenWorkInfoLoaded();

        shell.ShowTagGalleryCommand.Execute(shell.WorkInfoTags.Single(t => t.Name == "タグA"));

        Assert.Equal(2, shell.Works.Count);
        Assert.DoesNotContain(shell.Rows, r => r is GroupHeaderRow);

        // 項目を切り替えたらタグから来た一覧ではなくなる（タグの絞り込みが残っていても見出しで分ける）
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        shell.SelectedNav = shell.NavItems.First(n => n.IsMedia);
        Assert.False(shell.IsTagJump);
    }

    /// <summary>v0.67.0: ドライブがつながっていない（ファイルが読めない）ときも、分かることだけ出す。</summary>
    [Fact]
    public void WorkInfo_WithoutTheFile_ShowsWhatIsKnown()
    {
        var (_, shell, _) = DemoShell();
        var row = Row(shell, "夜明けの記録");
        var rows = WorkInfo.Build(row, null, null).ToDictionary(r => r.Label, r => r.Value);
        Assert.Equal("星見サークル; 夜明けの記録.mp4", rows["ファイル名"]);
        Assert.Equal("ドライブがつながっていないので読めません", rows["日時"]);
        Assert.False(rows.ContainsKey("作成日時"));
        Assert.Null(WorkInfo.ReadStamp(_temp.Combine("ない.mp4")));
        Assert.Null(WorkInfo.ReadStamp(null));
    }

    [Fact]
    public async Task Manga_OpensInApp_AndResumesFromTheLastPage()
    {
        var (library, shell, _) = DemoShell();
        var row = Row(shell, "架空のまんが 第1巻");

        await shell.OpenCommand.ExecuteAsync(row);

        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.True(shell.IsViewerOpen);
        Assert.True(viewer.IsBook);
        Assert.Equal("1 / 3", viewer.PageText); // 表紙は単独
        viewer.Left();
        Assert.Equal("2-3 / 3", viewer.PageText);
        shell.CloseViewerCommand.Execute(null);
        await shell.WhenProgressSaved();

        Assert.Null(shell.Viewer);
        Assert.Same(row, shell.SelectedItem); // 見ていた作品を選ぶ
        Assert.Equal(1, library.GetProgress(row.Work)!.Page);

        await shell.OpenCommand.ExecuteAsync(row);
        Assert.Equal("2-3 / 3", shell.Viewer!.PageText);
        Assert.Contains("続きから", shell.StatusText);
        shell.CloseViewerCommand.Execute(null);
    }

    [Fact]
    public async Task Manga_CtrlArrow_OpensTheNextVolume()
    {
        var (_, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        await shell.OpenCommand.ExecuteAsync(Row(shell, "第1巻"));

        var first = shell.Viewer!;
        first.VolumeLeftCommand.Execute(null); // 右綴じでは Ctrl+← が次の巻
        for (var i = 0; i < 250 && ReferenceEquals(shell.Viewer, first); i++)
            await Task.Delay(20);

        Assert.Contains("第2巻", shell.Viewer!.Title);
        shell.CloseViewerCommand.Execute(null);
    }

    [Fact]
    public async Task ReaderSettings_AreRemembered()
    {
        var (library, shell, settings) = DemoShell();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "第1巻"));
        shell.Viewer!.IsRightToLeft = false;
        shell.Viewer.IsSpread = false;
        shell.CloseViewerCommand.Execute(null);

        var again = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(settings)));
        again.Reload();
        await again.OpenCommand.ExecuteAsync(Row(again, "第1巻"));

        Assert.False(again.Viewer!.IsRightToLeft);
        Assert.False(again.Viewer.IsSpread);
        again.CloseViewerCommand.Execute(null);
    }

    /// <summary>
    /// 一覧の画像を順に見る。2026-11-22: メディアはフォルダーの階層で開くので、今のフォルダーに並んでいない画像を開くと、その画像のフォルダーに入り、
    /// そのフォルダーの画像だけを順に見る（平らに並べたときは一覧の画像すべて）。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Image_OpensInApp_AndMovesThroughTheImagesInTheList(bool flat)
    {
        var (_, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        Assert.Equal(GroupBy.Tree, shell.GroupBy);
        if (flat)
            shell.SetGroupByCommand.Execute(GroupBy.None);
        var images = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        var listed = flat ? images : images.Where(r => r.GroupLabel == images[0].GroupLabel).ToList();
        Assert.True(listed.Count >= 2);
        Assert.Equal(flat, shell.Items.Contains(images[0]));

        await shell.OpenCommand.ExecuteAsync(images[0]);

        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.False(viewer.IsBook);
        Assert.Equal($"1 / {listed.Count}", viewer.PageText);
        Assert.Equal(!flat, shell.IsInGroup);
        await viewer.LoadTask;
        Assert.NotNull(Assert.Single(viewer.DisplayedPages).Image);
        viewer.Next();
        Assert.Equal(listed[1].DisplayName, viewer.Title);
        shell.CloseViewerCommand.Execute(null);
        Assert.Same(listed[1], shell.SelectedItem); // 最後に見ていた画像を選ぶ
    }

    // ---- 並べて表示（v0.23.0）----

    [Fact]
    public async Task Open_ShowsTheViewerOverTheList_WithTheMediaListInTheSidebar()
    {
        var (_, shell, _) = DemoShell();
        var row = Row(shell, "架空のまんが 第1巻");

        await shell.OpenItemCommand.ExecuteAsync(row);

        var viewer = Assert.IsType<ViewerViewModel>(shell.FullViewer);
        Assert.True(shell.IsViewerFull);
        Assert.False(shell.IsNavVisible);
        Assert.Contains(row, shell.ViewerItems);
        Assert.Same(row, shell.ViewerCurrent);

        // 同じ作品をもう一度開いても作り直さない
        viewer.Left();
        await shell.OpenItemCommand.ExecuteAsync(row);
        Assert.Same(viewer, shell.Viewer);
        Assert.Equal("2-3 / 3", viewer.PageText);

        // Esc（一覧に戻る）: 閉じて、見ていた作品を選ぶ
        shell.CloseViewerCommand.Execute(null);
        Assert.Null(shell.Viewer);
        Assert.True(shell.IsNavVisible);
        Assert.Same(row, shell.SelectedItem);
    }

    [Fact]
    public async Task FullViewer_SidebarListSwitchesTheWork()
    {
        var (_, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        await shell.OpenCommand.ExecuteAsync(Row(shell, "第1巻"));
        Assert.True(shell.IsViewerFull);
        var first = shell.Viewer!;

        shell.ViewerCurrent = shell.ViewerItems.First(r => r.Title.Contains("第2巻", StringComparison.Ordinal));
        for (var i = 0; i < 250 && ReferenceEquals(shell.Viewer, first); i++)
            await Task.Delay(20);

        Assert.Contains("第2巻", shell.Viewer!.Title);
        Assert.True(shell.IsViewerFull);
        shell.CloseViewerCommand.Execute(null);
        Assert.Null(shell.Viewer);
    }

    /// <summary>v1.9.0: 設定を触っていなければ、単クリックは選ぶだけ（小さいビューアを頼まない）。</summary>
    [Fact]
    public void Click_ByDefault_OnlySelects()
    {
        var (_, shell, _) = DemoShell();
        var asked = new List<WorkRow>();
        shell.ClickPreviewRequested += asked.Add;
        var row = Row(shell, "第1巻");

        shell.ClickCommand.Execute(row);

        Assert.Same(row, shell.SelectedItem);
        Assert.Empty(asked);
        Assert.False(shell.CanKeepHoverPreview);
        Assert.Null(shell.Viewer);
    }

    [Fact]
    public void ClickToPreview_Off_OnlySelects_AndIsRemembered()
    {
        var (library, shell, settings) = DemoShell();
        shell.ClickToPreview = false;

        var asked = new List<WorkRow>();
        shell.ClickPreviewRequested += asked.Add;
        shell.ClickCommand.Execute(Row(shell, "第1巻"));

        Assert.Empty(asked); // 小さいビューアを頼まない
        Assert.Null(shell.Viewer);
        var again = TestShell.Flat(new ShellViewModel(library, new NullOpener(), new NullDialogs(), settings: new ViewSettingsStore(settings)));
        Assert.False(again.ClickToPreview);
    }

    // ---- ビューアの下の操作の帯（v0.24.0）----

    [Fact]
    public async Task ActionBar_ActsOnTheViewedWorkOnly_EvenWithAMultiSelection()
    {
        var (library, shell, _) = DemoShell();
        var first = Row(shell, "第1巻");
        var second = Row(shell, "第2巻");
        shell.SelectCommand.Execute(first);
        shell.ToggleSelectCommand.Execute(second); // 2 件を選んだまま、第1巻だけを開く
        await shell.OpenCommand.ExecuteAsync(first);
        Assert.Same(first, shell.ActionWork);
        Assert.True(shell.HasActionWork);

        await shell.WorkActionCommand.ExecuteAsync("favorite");
        await shell.WorkActionCommand.ExecuteAsync("age:r15");

        var works = library.ListWorks();
        Assert.True(works.Single(w => w.Id == first.Work.Id).IsFavorite);
        Assert.False(works.Single(w => w.Id == second.Work.Id).IsFavorite);
        Assert.Equal(AgeRating.R15, works.Single(w => w.Id == first.Work.Id).AgeRating);
        Assert.NotEqual(AgeRating.R15, works.Single(w => w.Id == second.Work.Id).AgeRating);
        // 一覧を読み直しても、帯は見ている作品の新しい状態を出す（ビューアはそのまま）
        Assert.Equal("お気に入りから外す", shell.ActionFavoriteText);
        Assert.True(shell.ActionWork!.Work.IsFavorite);
        Assert.True(shell.IsViewerFull);
        shell.CloseViewerCommand.Execute(null);
    }

    [Fact]
    public async Task ActionBar_DeleteCancelled_KeepsTheViewerAsItIs()
    {
        var (_, shell, _) = DemoShell();
        await shell.OpenCommand.ExecuteAsync(Row(shell, "第1巻"));
        var before = shell.Viewer;

        await shell.WorkActionCommand.ExecuteAsync("delete"); // 確認の画面で「いいえ」（NullDialogs）

        // 2026-11-08 ユーザー希望「ビュワーにいたまま」: 確認の間も閉じない（読み直さない）
        Assert.Same(before, shell.Viewer);
        Assert.Contains(shell.Works, w => w.Title.Contains("第1巻", StringComparison.Ordinal));
        Assert.Contains("第1巻", shell.ActionWork!.Title, StringComparison.Ordinal);
        shell.CloseViewerCommand.Execute(null);
    }

    /// <summary>2026-11-08 ユーザー指摘「送りボタンが押しづらい」: 画面の左右の矢印は綴じ方向に合わせる。ページのスライダーで飛べる。</summary>
    [Fact]
    public async Task PageButtons_FollowTheBinding_AndTheSliderJumps()
    {
        using var viewer = new ViewerViewModel("本", new FakeBook(5), isBook: true, new ReaderOptions(Spread: false, RightToLeft: true, CoverAlone: false));
        await viewer.LoadTask;

        // 右綴じの 1 ページ目: 左の矢印が「次」、右の矢印は戻れない
        Assert.True(viewer.CanGoLeft);
        Assert.False(viewer.CanGoRight);
        Assert.Contains("次", viewer.LeftText, StringComparison.Ordinal);
        Assert.True(viewer.HasManyPages);
        Assert.Equal(4, viewer.PageMaximum);

        viewer.PagePosition = 3;
        await viewer.LoadTask;
        Assert.Equal(3, viewer.CurrentPage);
        Assert.Equal(3, viewer.PagePosition);
        Assert.True(viewer.CanGoRight);

        viewer.IsRightToLeft = false;
        Assert.Contains("前", viewer.LeftText, StringComparison.Ordinal);
        Assert.Contains("次", viewer.RightText, StringComparison.Ordinal);
    }

    /// <summary>
    /// 2026-11-13 ユーザー指摘「ビュワーでお気に入り推しても反映されない」: 一覧（Works）にない作品（エクスプローラーから開いたファイルの、同じフォルダーの作品など）でも、
    /// 帯のお気に入りを押したら帯の文字が変わる。
    /// </summary>
    [Fact]
    public async Task ActionBar_Favorite_ShowsForWorksOutsideTheList()
    {
        var (_, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        var images = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "音声"); // 一覧にはもう出ていない
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == images[0].Work.Id);
        await shell.OpenWithListAsync(images[0], images, "欄");
        Assert.Equal("お気に入り", shell.ActionFavoriteText);

        await shell.WorkActionCommand.ExecuteAsync("favorite");

        Assert.True(shell.ActionWork!.Work.IsFavorite);
        Assert.Equal("お気に入りから外す", shell.ActionFavoriteText);
        await shell.WorkActionCommand.ExecuteAsync("favorite"); // もう一度押すと外れる
        Assert.Equal("お気に入り", shell.ActionFavoriteText);
        Assert.False(shell.ActionIsFavorite);

        // 保存・読み直しを待たずに、押したらすぐ帯の表示が変わる（2026-11-13 ユーザー希望「即時見た目も反映されてほしい」）
        var saving = shell.WorkActionCommand.ExecuteAsync("favorite");
        Assert.True(shell.ActionIsFavorite);
        Assert.Equal("お気に入りから外す", shell.ActionFavoriteText);
        await saving;
        Assert.True(shell.ActionWork!.Work.IsFavorite);
        Assert.True(shell.ActionIsFavorite);
        shell.CloseViewerCommand.Execute(null);
    }

    /// <summary>2026-11-13 ユーザー指摘「ビュワーでお気に入り操作すると左側の一覧が一番上に戻っちゃう」: 左の一覧のスクロールの位置は動かさない。</summary>
    [Fact]
    public void ViewerList_KeepsItsScrollWhenFavoriting() => UiThread.Run(async () =>
    {
        var (_, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        var images = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        await shell.OpenCommand.ExecuteAsync(images[^1]);
        var list = new System.Windows.Controls.ListBox { ItemsSource = shell.ViewerItemsView, Height = 60 };
        System.Windows.Controls.VirtualizingPanel.SetIsVirtualizing(list, true);
        System.Windows.Controls.VirtualizingPanel.SetVirtualizationMode(list, System.Windows.Controls.VirtualizationMode.Recycling);
        list.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
            new System.Windows.Data.Binding(nameof(ShellViewModel.ViewerCurrent)) { Source = shell, Mode = System.Windows.Data.BindingMode.TwoWay });
        MediaShelf.App.Views.ViewerListScroll.Attach(list); // ShellView と同じ
        var window = new System.Windows.Window { Content = list, Left = -10000, Top = -10000, Width = 200, Height = 120, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            list.UpdateLayout();
            var scroller = Descendant<System.Windows.Controls.ScrollViewer>(list)!;
            scroller.ScrollToVerticalOffset(1);
            list.UpdateLayout();
            var before = scroller.VerticalOffset;
            Assert.True(before > 0);

            await shell.WorkActionCommand.ExecuteAsync("favorite");
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
            list.UpdateLayout();

            Assert.Equal(before, scroller.VerticalOffset);
        }
        finally
        {
            window.Close();
            shell.CloseViewerCommand.Execute(null);
        }
    });

    /// <summary>
    /// 2026-11-20 ユーザー指摘「ビュワーで一覧をクリックすると一覧が一番上に戻ってしまう」: 左の一覧で別の作品を選んで開いても、一覧のスクロールの位置は動かさない。
    /// 本物の ShellView で確かめる（サイドバーの列が Auto だと、下の行が Auto の Grid はビューアを開き直すたびにサイドバーを高さ無限で測り、一覧が一番上に戻っていた）。
    /// </summary>
    private void ViewerList_KeepsItsScrollWhenAnotherWorkIsPicked() => UiThread.Run(async () =>
    {
        var (_, shell, _) = DemoShell(root =>
        {
            // 左の一覧がスクロールするだけの数のマンガ（架空のマンガの ZIP を写す）
            var zip = Path.Combine(root, @"30_manga\架空作者 (架空サークル)\202401 架空のまんが 第1巻.zip");
            for (var i = 0; i < 30; i++)
                File.Copy(zip, Path.Combine(root, $"架空の写し {i:D2}.zip"));
        });
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "ドキュメント");
        var books = shell.Works.Where(w => w.Work.Kind == MediaKind.Manga).ToList();
        Assert.True(books.Count >= 30);
        await shell.OpenCommand.ExecuteAsync(books[^1]);

        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var window = new System.Windows.Window { Content = view, Left = -10000, Top = -10000, Width = 1280, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        var list = (System.Windows.Controls.ListBox)view.FindPart("ViewerItemList")!;
        window.Show();
        try
        {
            await Settle(view);
            var scroller = Descendant<System.Windows.Controls.ScrollViewer>(list)!;
            Assert.True(scroller.ScrollableHeight > 0);
            scroller.ScrollToVerticalOffset(scroller.ScrollableHeight / 2);
            await Settle(view);
            var before = scroller.VerticalOffset;
            Assert.True(before > 0);

            // 一覧の中で全部見えている、今は見ていない作品を選ぶ（押したのと同じ。見えていない作品は見える位置まで動かすので選ばない）
            var target = shell.ViewerItems.First(row =>
            {
                if (row == shell.ViewerCurrent || list.ItemContainerGenerator.ContainerFromItem(row) is not System.Windows.FrameworkElement item || !item.IsVisible)
                    return false;
                var bounds = item.TransformToAncestor(scroller).TransformBounds(new System.Windows.Rect(item.RenderSize));
                return bounds.Top >= 0 && bounds.Bottom <= scroller.ViewportHeight;
            });
            list.SelectedItem = target;
            for (var i = 0; i < 100 && shell.Viewer?.Title != target.DisplayName; i++)
                await Task.Delay(20);
            Assert.Equal(target.DisplayName, shell.Viewer?.Title);
            await Settle(view);

            Assert.Equal(before, scroller.VerticalOffset, 1);
            Assert.Same(target, list.SelectedItem);
        }
        finally
        {
            window.Close();
            shell.CloseViewerCommand.Execute(null);
        }
    });

    /// <summary>サイドバーの列は Auto でなくなったので、サイドバーを閉じたら列の幅も細く（2026-11-27 からはアイコンの列の 68。それまでは 0）し、開いたら戻す。</summary>
    private void SidebarColumn_FollowsTheSidebar() => UiThread.Run(async () =>
    {
        var (_, shell, _) = DemoShell();
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var window = new System.Windows.Window { Content = view, Left = -10000, Top = -10000, Width = 1280, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        var column = (System.Windows.Controls.ColumnDefinition)view.FindName("SidebarColumn");
        var sidebar = (System.Windows.FrameworkElement)view.FindPart("Sidebar")!;
        window.Show();
        try
        {
            await Settle(view);
            Assert.Equal(sidebar.ActualWidth + sidebar.Margin.Left + sidebar.Margin.Right, column.ActualWidth, 1);

            shell.ToggleSidebarCommand.Execute(null);
            await Settle(view);
            Assert.True(shell.IsSidebarCollapsed);
            Assert.Equal(68, column.ActualWidth, 1);
            Assert.Equal(sidebar.ActualWidth + sidebar.Margin.Left + sidebar.Margin.Right, column.ActualWidth, 1);

            shell.ToggleSidebarCommand.Execute(null);
            await Settle(view);
            Assert.Equal(232, column.ActualWidth, 1);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// 2026-12-15: 作品の多い一覧の奥を開いて閉じると、アプリが止まっていた（行を 1 つ消すたびに選択が隣の行へ移り、そのたびにスクロールしていた）。
    /// 閉じる・開く・読み直すときの選択の移り変わりと一覧への知らせの数が、行の数によらないことを、本物の ShellView で確かめる。
    /// </summary>
    private void ViewerList_DoesNotWalkThroughTheRows_WhenClosingOpeningOrReloading() => UiThread.Run(async () =>
    {
        const int Count = 300;
        var (_, shell, _) = DemoShell(root =>
        {
            var folder = Path.Combine(root, "架空の写真");
            Directory.CreateDirectory(folder);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(System.Windows.Media.Imaging.BitmapSource.Create(
                8, 8, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, new byte[64], 8)));
            using var png = new MemoryStream();
            encoder.Save(png);
            for (var i = 0; i < Count; i++)
                File.WriteAllBytes(Path.Combine(folder, $"架空の写真 {i:D3}.png"), png.ToArray());
        });
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        var picture = shell.Works.Single(w => w.Title.Contains("架空の写真 150", StringComparison.Ordinal));
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var window = new System.Windows.Window { Content = view, Left = -10000, Top = -10000, Width = 1280, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        var list = (System.Windows.Controls.ListBox)view.FindPart("ViewerItemList")!;
        var picks = 0;
        var notices = 0;
        list.SelectionChanged += (_, _) => picks++;
        ((System.Collections.Specialized.INotifyCollectionChanged)list.Items).CollectionChanged += (_, _) => notices++;
        void AssertFew(string what)
        {
            Assert.True(picks <= 3, $"{what}: 選択が {picks} 回変わった");
            Assert.True(notices <= 6, $"{what}: 一覧へ {notices} 回知らせた");
            (picks, notices) = (0, 0);
        }
        bool InView() => list.ItemContainerGenerator.ContainerFromItem(shell.ViewerCurrent) is System.Windows.FrameworkElement { IsVisible: true } item
            && item.TransformToAncestor(list).TransformBounds(new System.Windows.Rect(item.RenderSize)) is var box && box.Top >= -1 && box.Bottom <= list.ActualHeight + 1;
        window.Show();
        try
        {
            await Settle(view);
            (picks, notices) = (0, 0);
            await shell.OpenCommand.ExecuteAsync(picture);
            await Settle(view);
            Assert.True(shell.ViewerItems.Count >= Count);
            Assert.Equal(shell.ViewerItems, list.Items.Cast<WorkRow>());
            Assert.Same(shell.ViewerCurrent, list.SelectedItem);
            Assert.True(InView(), "開いた作品が左の一覧で見えない");
            AssertFew("開く");

            // ライブラリを読み直すと、全部の行が新しくなる。見ている作品とスクロールの位置は変わらない
            var scroller = Descendant<System.Windows.Controls.ScrollViewer>(list)!;
            var before = scroller.VerticalOffset;
            await shell.ReloadAsync();
            await Settle(view);
            Assert.Equal(shell.ViewerItems, list.Items.Cast<WorkRow>());
            Assert.Equal(picture.Work.Id, ((WorkRow)list.SelectedItem).Work.Id);
            Assert.Equal(before, scroller.VerticalOffset, 1);
            AssertFew("読み直す");

            shell.CloseViewerCommand.Execute(null);
            await Settle(view);
            Assert.Empty(list.Items);
            AssertFew("閉じる");

            await shell.OpenCommand.ExecuteAsync(shell.Works.Single(w => w.Title.Contains("架空の写真 290", StringComparison.Ordinal)));
            await Settle(view);
            Assert.Same(shell.ViewerCurrent, list.SelectedItem);
            Assert.True(InView(), "開き直した作品が左の一覧で見えない");
            AssertFew("開き直す");
        }
        finally
        {
            window.Close();
            shell.CloseViewerCommand.Execute(null);
        }
    });

    private static async Task Settle(System.Windows.FrameworkElement view)
    {
        for (var i = 0; i < 3; i++)
        {
            view.UpdateLayout();
            await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
        }
        view.UpdateLayout();
    }

    private static T? Descendant<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T found || Descendant<T>(child) is { } deeper && (found = deeper) is not null)
                return found;
        }
        return null;
    }

    /// <summary>2026-11-13 ユーザー指摘「1~3ページの時、2-3の画面でシークバーが端に到達しない」: 最後の組ではスライダーを端にする。</summary>
    [Fact]
    public async Task PageSlider_ReachesTheEndOnTheLastSpread()
    {
        using var viewer = new ViewerViewModel("本", new FakeBook(3), isBook: true, new ReaderOptions(Spread: true, RightToLeft: true, CoverAlone: true));
        await viewer.LoadTask;
        Assert.Equal(0, viewer.PagePosition);
        Assert.Equal(2, viewer.PageMaximum);

        viewer.Next(); // 2-3 ページの見開き
        await viewer.LoadTask;
        Assert.Equal(1, viewer.CurrentPage);
        Assert.Equal(viewer.PageMaximum, viewer.PagePosition);
    }

    [Fact]
    public async Task ActionBar_FollowsTheShownImage()
    {
        var (_, shell, _) = DemoShell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        var images = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        await shell.OpenCommand.ExecuteAsync(images[0]);
        var viewer = shell.Viewer!;

        viewer.Next();

        Assert.Same(images[1], shell.ActionWork);
        await shell.WorkActionCommand.ExecuteAsync("favorite");
        Assert.True(shell.ActionWork!.Work.IsFavorite);
        Assert.Equal(images[1].Work.Id, shell.ActionWork.Work.Id);
        Assert.Same(viewer, shell.Viewer); // 作り直さない
    }

    [Fact]
    public async Task OtherKinds_OpenWithTheDefaultApp()
    {
        var (_, shell, _) = DemoShell();
        var video = shell.Works.First(w => w.Work.Kind == MediaKind.Video);
        Assert.False(ShellViewModel.CanOpenInApp(video.Work));

        await shell.OpenCommand.ExecuteAsync(video);

        Assert.Null(shell.Viewer);
        Assert.Contains("開きました", shell.StatusText);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly ReaderTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void ViewerList_KeepsItsScrollWhenAnotherWorkIsPicked() => _tests.ViewerList_KeepsItsScrollWhenAnotherWorkIsPicked();

        [Fact]
        public void SidebarColumn_FollowsTheSidebar() => _tests.SidebarColumn_FollowsTheSidebar();

        [Fact]
        public void ViewerList_DoesNotWalkThroughTheRows_WhenClosingOpeningOrReloading() => _tests.ViewerList_DoesNotWalkThroughTheRows_WhenClosingOpeningOrReloading();
    }
}