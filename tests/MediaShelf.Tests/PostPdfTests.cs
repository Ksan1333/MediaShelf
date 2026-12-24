using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Services;
using MediaShelf.Collecting;
using MediaShelf.Reading;
using Microsoft.Web.WebView2.Core;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>2026-12-16 ユーザー希望「pdfにそろえよう。これは設定から有効にした人だけの機能にしよう」: 投稿を 1 つの PDF にまとめて保存する。</summary>
public sealed class PostPdfTests : IDisposable
{
    private const string PostId = "patreon.100.2001";
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private static readonly SKColor Red = new(220, 30, 30), Blue = new(30, 30, 220);

    /// <summary>左上の 4 分の 1 が赤、ほかが青の絵（向きが分かる）。clear なら青の代わりに透明。</summary>
    private static byte[] Picture(SKEncodedImageFormat format, int width = 80, int height = 120, bool clear = false, int quality = 95)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, clear ? SKAlphaType.Premul : SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(clear ? SKColors.Transparent : Blue);
            using var paint = new SKPaint { Color = Red };
            canvas.DrawRect(0, 0, width / 2, height / 2, paint);
        }
        using var data = bitmap.Encode(format, quality);
        return data.ToArray();
    }

    /// <summary>1×1 の絵 2 コマの GIF。</summary>
    private static byte[] MovingGif()
    {
        byte[] frame = [0x21, 0xF9, 4, 0, 10, 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x44, 1, 0];
        return [.. "GIF89a"u8, 1, 0, 1, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255, .. frame, .. frame, 0x3B];
    }

    /// <summary>JPEG に、写真の向き（EXIF）を書き足す。</summary>
    private static byte[] Turned(byte[] jpeg, byte orientation)
    {
        byte[] body = [.. "Exif\0\0"u8, .. "MM"u8, 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, orientation, 0, 0, 0, 0, 0, 0];
        return [.. jpeg[..2], 0xFF, 0xE1, 0, (byte)(body.Length + 2), .. body, .. jpeg[2..]];
    }

    private string Write(params byte[][] pages)
    {
        var path = _temp.Combine(Guid.NewGuid().ToString("N") + ".pdf");
        using var writer = new ImagePdfWriter(File.Create(path));
        foreach (var page in pages)
            Assert.True(writer.TryAdd(page));
        writer.Finish("架空の本（1）");
        return path;
    }

    private static SKColor ColorAt(PageBitmap page, double x, double y)
    {
        var i = ((int)(y * page.Height) * page.Width + (int)(x * page.Width)) * 4;
        return new SKColor(page.Bgra[i + 2], page.Bgra[i + 1], page.Bgra[i]);
    }

    private static void AssertNear(SKColor expected, SKColor actual) =>
        Assert.True(Math.Abs(expected.Red - actual.Red) + Math.Abs(expected.Green - actual.Green) + Math.Abs(expected.Blue - actual.Blue) < 24, $"{expected} のはずが {actual}");

    [Fact]
    public void EveryFormat_BecomesAReadablePage_WithTheSameColorsAndShape()
    {
        using var pdf = PdfPageSource.Open(Write(Picture(SKEncodedImageFormat.Jpeg), Picture(SKEncodedImageFormat.Png), Picture(SKEncodedImageFormat.Webp, quality: 90),
            Picture(SKEncodedImageFormat.Webp, quality: 100), Picture(SKEncodedImageFormat.Png, clear: true)));
        Assert.Equal(5, pdf.Pages.Count);
        for (var i = 0; i < 5; i++)
        {
            var page = pdf.RenderPage(i, 120);
            Assert.Equal((80, 120), (page.Width, page.Height));
            AssertNear(Red, ColorAt(page, 0.25, 0.25));
            AssertNear(i == 4 ? SKColors.White : Blue, ColorAt(page, 0.75, 0.25)); // 透明なところは白
            AssertNear(i == 4 ? SKColors.White : Blue, ColorAt(page, 0.25, 0.75));
        }
    }

    [Fact]
    public void JpegAndPng_AreKeptByteForByte()
    {
        var jpeg = Picture(SKEncodedImageFormat.Jpeg);
        Assert.True(File.ReadAllBytes(Write(jpeg)).AsSpan().IndexOf(jpeg) > 0);

        var png = Picture(SKEncodedImageFormat.Png);
        var at = png.AsSpan().IndexOf("IDAT"u8);
        var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at - 4));
        Assert.True(File.ReadAllBytes(Write(png)).AsSpan().IndexOf(png.AsSpan(at + 4, length)) > 0);
    }

    [Theory]
    [InlineData(1, 0.25, 0.25)]
    [InlineData(2, 0.75, 0.25)]
    [InlineData(3, 0.75, 0.75)]
    [InlineData(4, 0.25, 0.75)]
    [InlineData(5, 0.25, 0.25)]
    [InlineData(6, 0.75, 0.25)]
    [InlineData(7, 0.75, 0.75)]
    [InlineData(8, 0.25, 0.75)]
    public void PhotoOrientation_IsApplied(byte orientation, double x, double y)
    {
        using var pdf = PdfPageSource.Open(Write(Turned(Picture(SKEncodedImageFormat.Jpeg), orientation)));
        var page = pdf.RenderPage(0, 120);
        Assert.Equal(orientation >= 5 ? (120, 80) : (80, 120), (page.Width, page.Height));
        AssertNear(Red, ColorAt(page, x, y));
        AssertNear(Blue, ColorAt(page, 1 - x, y));
        AssertNear(Blue, ColorAt(page, x, 1 - y));
    }

    /// <summary>ビューアでも、縦に撮った写真を横倒しにしない（サムネイルと同じ向き）。</summary>
    [Theory]
    [InlineData(1, 0.25, 0.25)]
    [InlineData(2, 0.75, 0.25)]
    [InlineData(3, 0.75, 0.75)]
    [InlineData(5, 0.25, 0.25)]
    [InlineData(6, 0.75, 0.25)]
    [InlineData(7, 0.75, 0.75)]
    [InlineData(8, 0.25, 0.75)]
    public void PhotoOrientation_IsAppliedInTheViewer(byte orientation, double x, double y)
    {
        var image = MediaShelf.App.ViewModels.ViewerViewModel.DecodeImage(Turned(Picture(SKEncodedImageFormat.Jpeg), orientation));
        Assert.Equal(orientation >= 5 ? (120, 80) : (80, 120), (image.PixelWidth, image.PixelHeight));
        Assert.True(IsRed(x, y));
        Assert.False(IsRed(1 - x, y));
        Assert.False(IsRed(x, 1 - y));

        bool IsRed(double atX, double atY)
        {
            var pixel = new byte[4];
            new System.Windows.Media.Imaging.FormatConvertedBitmap(image, System.Windows.Media.PixelFormats.Bgra32, null, 0)
                .CopyPixels(new System.Windows.Int32Rect((int)(image.PixelWidth * atX), (int)(image.PixelHeight * atY), 1, 1), pixel, 4, 0);
            return pixel[2] > 150 && pixel[0] < 100;
        }
    }

    [Fact]
    public void MovingOrBrokenPictures_AreNotPages()
    {
        using var writer = new ImagePdfWriter(new MemoryStream());
        Assert.False(writer.TryAdd(MovingGif()));
        Assert.False(writer.TryAdd(Encoding.ASCII.GetBytes("not a picture")));
        foreach (var format in new[] { SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png, SKEncodedImageFormat.Webp })
        {
            var whole = Picture(format);
            Assert.False(writer.TryAdd(whole[..(whole.Length * 2 / 3)])); // 途中で切れた
        }
        Assert.Equal(0, writer.Pages);
    }

    [Fact]
    public void VeryLongPage_FitsInThePdfLimit()
    {
        using var pdf = PdfPageSource.Open(Write(Picture(SKEncodedImageFormat.Jpeg, 100, 30_000)));
        var page = pdf.RenderPage(0, 3000);
        Assert.Equal((10, 3000), (page.Width, page.Height));
    }

    // ───── hitomi.la（zip で届く） ─────

    private string Zip(params (string Name, byte[] Bytes)[] entries)
    {
        var path = _temp.Combine("架空の本.zip.123.part");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
        return path;
    }

    private string[] Names() => [.. Directory.EnumerateFiles(_temp.Path).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    [Fact]
    public void Zip_BecomesAPdfInPageOrder_AndIsRemoved()
    {
        var zip = Zip(("10.webp", Picture(SKEncodedImageFormat.Webp, 120, 80, quality: 90)), ("2.webp", Picture(SKEncodedImageFormat.Webp, quality: 90)));
        File.WriteAllText(_temp.Combine("架空の本.pdf"), "別の本");
        var (path, note) = PostPdf.FromZip(zip, _temp.Combine("架空の本.pdf"), "架空の本", null, default);
        Assert.Null(note);
        Assert.Equal(["架空の本 (2).pdf", "架空の本.pdf"], Names()); // 同じ名前の別の本は上書きしない
        using var pdf = PdfPageSource.Open(path);
        Assert.Equal(2, pdf.Pages.Count);
        Assert.Equal((80, 120), (pdf.RenderPage(0, 120).Width, pdf.RenderPage(0, 120).Height));
        Assert.Equal(2, MediaLength.PagesOf(path)); // ダウンロードの画面のページ数
    }

    [Fact]
    public void Zip_WithSomethingElse_StaysAZip()
    {
        foreach (var other in new[] { ("2.gif", MovingGif()), ("readme.txt", "x"u8.ToArray()), ("2.jpg", "broken"u8.ToArray()) })
        {
            var zip = Zip(("1.jpg", Picture(SKEncodedImageFormat.Jpeg)), other);
            var (path, note) = PostPdf.FromZip(zip, _temp.Combine("架空の本.pdf"), "架空の本", null, default);
            Assert.Equal(PostPdf.KeptAsIs, note);
            Assert.Equal(["架空の本.zip"], Names());
            File.Delete(path);
        }
    }

    [Fact]
    public void Zip_Canceled_LeavesNothing()
    {
        var zip = Zip(("1.jpg", Picture(SKEncodedImageFormat.Jpeg)), ("2.jpg", Picture(SKEncodedImageFormat.Jpeg)));
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => PostPdf.FromZip(zip, _temp.Combine("架空の本.pdf"), "架空の本", _ => cancel.Cancel(), cancel.Token));
        Assert.Empty(Names());
    }

    // ───── Pawchive（1 枚ずつ届く） ─────

    private string Saves => _temp.Combine("saves");

    private string[] Saved() => [.. Directory.EnumerateFiles(Saves, "*", SearchOption.AllDirectories).Select(f => Path.GetFileName(f)).Order(StringComparer.Ordinal)];

    private async Task<(DownloadJob Job, Store Store)> SavePost(bool asPdf, string title, (string Name, byte[]? Bytes)[] files, Action<DownloadService>? during = null)
    {
        var folder = _temp.Combine("collect" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Directory.CreateDirectory(Saves);
        var store = new Store(Path.Combine(folder, "collect.db"));
        store.SetSetting(SettingKeys.SaveFolderFor(Sources.Pawchive), Saves);
        if (asPdf)
            store.SetSetting(SettingKeys.SaveAsPdf, "true");
        var json = JsonSerializer.Serialize(new { title, published = "2026-01-02", attachments = files.Select(f => new { name = f.Name, path = "/x/" + f.Name }) });
        DownloadService? service = null;
        service = new DownloadService(store, Dispatcher.CurrentDispatcher, new ThumbnailCache(Path.Combine(folder, "thumbs")), folder)
        {
            PawchiveText = (url, _) => Task.FromResult(url.EndsWith("/profile", StringComparison.Ordinal) ? """{"name":"架空の作者"}""" : json),
            PawchiveFile = async (url, path, ct) =>
            {
                during?.Invoke(service!);
                ct.ThrowIfCancellationRequested();
                var bytes = files.Single(f => url.EndsWith("?f=" + f.Name, StringComparison.Ordinal)).Bytes
                    ?? throw new InvalidOperationException("架空の失敗");
                await File.WriteAllBytesAsync(path, bytes, ct);
            },
        };
        service.Attach((CoreWebView2Environment)RuntimeHelpers.GetUninitializedObject(typeof(CoreWebView2Environment)), IntPtr.Zero);
        service.Enqueue(Sources.Pawchive, PostId, Pawchive.PostUrl(PostId), title);
        var job = service.Find(Sources.Pawchive, PostId)!;
        for (var i = 0; i < 500 && job.State is not (DownloadState.Completed or DownloadState.Failed or DownloadState.Canceled); i++)
            await Task.Delay(20);
        return (job, store);
    }

    private static (string, byte[]?)[] Mixed() =>
        [("a.jpg", Picture(SKEncodedImageFormat.Jpeg)), ("b.gif", MovingGif()), ("c.png", Picture(SKEncodedImageFormat.Png)), ("d.zip", [1, 2, 3])];

    [Fact]
    public void Off_ByDefault_PicturesStayAsTheyAre() => UiThread.Run(async () =>
    {
        var (job, _) = await SavePost(asPdf: false, "架空の投稿", Mixed());
        Assert.True(job.State == DownloadState.Completed, job.Error);
        Assert.Equal(["20260102-架空の投稿_1.jpg", "20260102-架空の投稿_2.gif", "20260102-架空の投稿_3.png", "20260102-架空の投稿_4.zip"], Saved());
    });

    [Fact]
    public void Post_BecomesOnePdf_AndTheRestStayBesideIt() => UiThread.Run(async () =>
    {
        var (job, store) = await SavePost(asPdf: true, "架空の投稿", Mixed());
        Assert.True(job.State == DownloadState.Completed, job.Error);
        Assert.Equal(["20260102-架空の投稿.pdf", "20260102-架空の投稿_2.gif", "20260102-架空の投稿_4.zip"], Saved());
        Assert.Equal("20260102-架空の投稿.pdf", Path.GetFileName(job.Path));
        Assert.Equal(2, MediaLength.PagesOf(job.Path!));
        Assert.Equal(job.Path, store.GetDownloadLog(10).Single().Path);
        Assert.Equal(3, CreatorFolders.WorkFiles(Sources.Pawchive, PostId, job.Path!).Count); // 作者のフォルダーへ移すときも一緒に動く
    });

    [Fact]
    public void AnotherPostWithTheSameTitle_GetsANumber() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Saves);
        var (first, _) = await SavePost(asPdf: true, "架空の投稿", [("a.jpg", Picture(SKEncodedImageFormat.Jpeg))]);
        var (second, _) = await SavePost(asPdf: true, "架空の投稿", [("a.jpg", Picture(SKEncodedImageFormat.Jpeg))]);
        var (third, _) = await SavePost(asPdf: false, "架空の投稿", [("a.jpg", Picture(SKEncodedImageFormat.Jpeg))]);
        Assert.All([first, second, third], j => Assert.True(j.State == DownloadState.Completed, j.Error));
        Assert.Equal(["20260102-架空の投稿 (2).pdf", "20260102-架空の投稿 (3)_1.jpg", "20260102-架空の投稿.pdf"], Saved());
    });

    [Fact]
    public void OnlyThingsThatCannotBePages_AreSavedAsTheyAre() => UiThread.Run(async () =>
    {
        var (job, _) = await SavePost(asPdf: true, "架空の投稿", [("a.gif", MovingGif()), ("b.zip", [1])]);
        Assert.True(job.State == DownloadState.Completed, job.Error);
        Assert.Equal(["20260102-架空の投稿_1.gif", "20260102-架空の投稿_2.zip"], Saved());
        Assert.True(File.Exists(job.Path));
    });

    [Fact]
    public void WhenNoPdfIsMade_TheFirstFileRepresentsThePost() => UiThread.Run(async () =>
    {
        var (job, _) = await SavePost(asPdf: true, "架空の投稿", [("a.jpg", "broken"u8.ToArray()), ("b.zip", [1])]);
        Assert.True(job.State == DownloadState.Completed, job.Error);
        Assert.Equal("20260102-架空の投稿_1.jpg", Path.GetFileName(job.Path));
        Assert.Equal(["20260102-架空の投稿_1.jpg", "20260102-架空の投稿_2.zip"], Saved());
    });

    [Fact]
    public void Canceled_LeavesNoPictures_ButAFailureKeepsThemForTheNextTry() => UiThread.Run(async () =>
    {
        var count = 0;
        var (canceled, _) = await SavePost(asPdf: true, "架空の投稿", Mixed(), s => { if (++count == 3) s.Cancel(s.Find(Sources.Pawchive, PostId)!); });
        Assert.Equal(DownloadState.Canceled, canceled.State);
        for (var i = 0; i < 250 && Saved().Any(); i++) // 届いた分は、「キャンセル」になったあとに裏で消す
            await Task.Delay(20);
        Assert.Equal([], Saved());

        var (failed, _) = await SavePost(asPdf: true, "架空の投稿", [("a.jpg", Picture(SKEncodedImageFormat.Jpeg)), ("b.jpg", null)]);
        Assert.Equal(DownloadState.Failed, failed.State);
        Assert.Equal([$"20260102-架空の投稿_1.jpg.{PostId}.part"], Saved());

        var asked = 0;
        var (again, _) = await SavePost(asPdf: true, "架空の投稿", [("a.jpg", null), ("b.jpg", Picture(SKEncodedImageFormat.Jpeg))], _ => asked++);
        Assert.True(again.State == DownloadState.Completed, again.Error);
        Assert.Equal(1, asked); // 届いていた 1 枚は取り直さない
        Assert.Equal(["20260102-架空の投稿.pdf"], Saved());
    });

    [Theory]
    [InlineData("20260102-架空", "20260102-架空.pdf")]
    [InlineData("20260102-架空_12", "20260102-架空_12（まとめ）.pdf")]
    public void PdfName_CanBeToldFromAnAttachedPdf(string baseName, string expected)
    {
        Assert.Equal(expected, Pawchive.PdfName(baseName));
        Assert.Equal(baseName, Pawchive.BaseOfPdf(expected));
        Assert.Null(Pawchive.BaseOfPdf("20260102-架空_1.pdf")); // 添付の PDF
    }
}
