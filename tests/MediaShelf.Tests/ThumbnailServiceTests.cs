using System.IO;
using System.IO.Compression;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.Tests;

public sealed class ThumbnailServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeShell _shell = new();
    private readonly ThumbnailService _service;

    public ThumbnailServiceTests() => _service = new ThumbnailService(_temp.Combine("cache"), _shell);

    public void Dispose() => _temp.Dispose();

    private static WorkSummary Work(string path, ThumbnailMode mode, string id = "w1") =>
        new(id, "r1", path, WorkUnit.File, MediaKind.Image, "t", AgeRating.Unrated, false, null, Availability.Online, 1,
            new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), path, mode);

    private void WritePng(string relativePath, int width, int height)
    {
        var full = _temp.Combine("lib", relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using var stream = File.Create(full);
        WritePng(stream, width, height);
    }

    private static void WritePng(Stream stream, int width, int height)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)200);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4)));
        encoder.Save(stream);
    }

    [Fact]
    public void Image_IsScaledToThumbnailWidth_AndCached()
    {
        WritePng("big.png", 1600, 1200);

        var image = _service.Load(Work("big.png", ThumbnailMode.Image), _temp.Combine("lib"));

        Assert.NotNull(image);
        Assert.Equal(ThumbnailService.Width, image.PixelWidth);
        Assert.Single(Directory.GetFiles(_temp.Combine("cache"), "*.jpg", SearchOption.AllDirectories));

        // 元を消してもキャッシュから返す
        File.Delete(_temp.Combine("lib", "big.png"));
        Assert.NotNull(_service.Load(Work("big.png", ThumbnailMode.Image), _temp.Combine("lib")));
    }

    [Fact]
    public void Zip_UsesFirstImageInNaturalOrder()
    {
        Directory.CreateDirectory(_temp.Combine("lib"));
        using (var archive = ZipFile.Open(_temp.Combine("lib", "book.zip"), ZipArchiveMode.Create))
        {
            foreach (var (name, width) in new[] { ("10.png", 100), ("2.png", 200), ("notes.txt", 0) })
            {
                using var buffer = new MemoryStream();
                if (width > 0) WritePng(buffer, width, 50);
                using var entry = archive.CreateEntry(name).Open();
                buffer.Position = 0;
                buffer.CopyTo(entry);
            }
        }

        var image = _service.Load(Work("book.zip", ThumbnailMode.ZipFirstImage), _temp.Combine("lib"));

        // 2.png（幅 200 → 縦横比 4:1）が選ばれる
        Assert.NotNull(image);
        Assert.Equal(ThumbnailService.Width / 4, image.PixelHeight);
    }

    [Fact]
    public void RarAnd7z_UseTheFirstImageInNaturalOrder()
    {
        // 2026-11-28: RAR・7z も ZIP と同じ（ADR 0009）
        var pages = new[] { ("10.png", 100), ("2.png", 200) }.Select(p =>
        {
            using var buffer = new MemoryStream();
            WritePng(buffer, p.Item2, 50);
            return new TestArchives.RarEntry(p.Item1, buffer.ToArray());
        }).ToList();
        TestArchives.Rar(_temp.Combine("lib", "book.cbr"), [.. pages, TestArchives.Text("notes.txt", "x")]);
        TestArchives.Rar5(_temp.Combine("lib", "book5.rar"), pages, solid: true);

        foreach (var name in new[] { "book.cbr", "book5.rar" })
        {
            var image = _service.Load(Work(name, ThumbnailMode.ZipFirstImage, name), _temp.Combine("lib"));
            Assert.NotNull(image);
            Assert.Equal(ThumbnailService.Width / 4, image.PixelHeight); // 2.png（幅 200 → 縦横比 4:1）
        }

        // 画像でない中身・パスワード付きの書庫は作らない（例外にしない）
        TestArchives.SevenZip(_temp.Combine("lib", "text.7z"), SevenZipFixture.Solid);
        TestArchives.SevenZip(_temp.Combine("lib", "locked.7z"), SevenZipFixture.EncryptedHeaders);
        Assert.Null(_service.Load(Work("text.7z", ThumbnailMode.ZipFirstImage, "c"), _temp.Combine("lib")));
        Assert.Null(_service.Load(Work("locked.7z", ThumbnailMode.ZipFirstImage, "d"), _temp.Combine("lib")));
    }

    [Fact]
    public void BrokenOrMissingFiles_ReturnNull()
    {
        _temp.WriteFile(@"lib\broken.png", "not an image");
        _temp.WriteFile(@"lib\broken.zip", "not a zip");

        Assert.Null(_service.Load(Work("broken.png", ThumbnailMode.Image), _temp.Combine("lib")));
        Assert.Null(_service.Load(Work("broken.zip", ThumbnailMode.ZipFirstImage), _temp.Combine("lib")));
        Assert.Null(_service.Load(Work("none.png", ThumbnailMode.Image), _temp.Combine("lib")));
        Assert.Null(_service.Load(Work("x", ThumbnailMode.None), _temp.Combine("lib")));
    }

    [Fact]
    public void ShellAndIcon_UseProvider()
    {
        var shell = _service.Load(Work("v.mp4", ThumbnailMode.Shell, "a"), _temp.Combine("lib"));
        var icon = _service.Load(Work("g.exe", ThumbnailMode.Icon, "b"), _temp.Combine("lib"));

        Assert.Equal((8, 8), (shell!.PixelWidth, icon!.PixelWidth));
        Assert.Equal([(false, ThumbnailService.Width), (true, 128)], _shell.Calls.Select(c => (c.IconOnly, c.Size)));
        Assert.Single(Directory.GetFiles(_temp.Combine("cache"), "*.png", SearchOption.AllDirectories));
    }

    /// <summary>
    /// v1.8.0（2026-11-09 ユーザー指摘「ドキュメントのサムネイルが表示されていない」）: PDF は Windows に頼らず 1 ページ目を描く。
    /// Windows のサムネイルが取れない PC（FakeShell は PDF に null を返す）でも、絵が出てキャッシュされる。
    /// </summary>
    [Fact]
    public void Pdf_IsRenderedByTheApp_WithoutTheWindowsThumbnail()
    {
        var full = _temp.Combine("lib", "book.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, MediaShelf.App.Diagnostics.DemoLibrary.Pdf(pages: 2, seed: 11));

        var work = Work("book.pdf", ThumbnailMode.Shell) with { Kind = MediaKind.Manga };
        var image = _service.Load(work, _temp.Combine("lib"));

        Assert.NotNull(image);
        Assert.Empty(_shell.Calls);
        Assert.True(image!.PixelWidth >= 300, $"幅 {image.PixelWidth}");
        var converted = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        Assert.True(pixels.Distinct().Count() > 1, "1 色だけで、ページの中身が描かれていない");
        Assert.Single(Directory.GetFiles(_temp.Combine("cache"), "*.jpg", SearchOption.AllDirectories));

        // AI のタグ用の表紙も同じ
        Assert.NotNull(_service.RenderCover(work, _temp.Combine("lib"), 448));
    }

    [Fact]
    public void BrokenPdf_FallsBackToTheKindIcon()
    {
        var full = _temp.Combine("lib", "broken.pdf");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, "%PDF-1.4 not really");

        Assert.Null(_service.Load(Work("broken.pdf", ThumbnailMode.Shell), _temp.Combine("lib")));
    }

    private sealed class FakeShell : IShellThumbnailProvider
    {
        public List<(string Path, int Size, bool IconOnly)> Calls { get; } = [];

        public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly)
        {
            Calls.Add((fullPath, size, iconOnly));
            return new RawImage(8, 8, new byte[8 * 8 * 4]);
        }
    }
}

public sealed class CardLayoutTests
{
    [Theory]
    // v0.59.0: 基準の幅（大 180・中 120・小 80）で並ぶだけ列を作る。広い窓（最大化）ほど列が増える
    [InlineData(CardSize.Medium, 1000, 7, 129)]
    [InlineData(CardSize.Medium, 1600, 11, 130)] // 最大化しても大きくなりすぎない
    [InlineData(CardSize.Medium, 190, 1, 190)]
    [InlineData(CardSize.Medium, 100, 1, 100)]
    [InlineData(CardSize.Small, 1000, 10, 85)]
    [InlineData(CardSize.Small, 1600, 16, 85)]
    [InlineData(CardSize.Small, 500, 5, 87)]
    [InlineData(CardSize.Large, 1000, 5, 187)]
    [InlineData(CardSize.Large, 1600, 8, 186)]
    public void FillsWidth(CardSize size, double width, int columns, double cardWidth)
    {
        var shell = new ShellViewModel(null!, null!, null!) { CardSize = size };
        shell.SetCardLayout(width);
        Assert.Equal((columns, cardWidth), (shell.ColumnCount, shell.CardWidth));
        Assert.True(columns * (cardWidth + ShellViewModel.CardGap) <= width + ShellViewModel.CardGap);
    }

    [Fact]
    public void ChangingCardSize_RelayoutsAtLastWidth()
    {
        var shell = TestShell.Flat(new ShellViewModel(null!, null!, null!));
        shell.SetCardLayout(1000);
        shell.CardSize = CardSize.Large;
        Assert.Equal(5, shell.ColumnCount);
    }

    [Fact]
    public void CardText_ShrinksWithCardSize()
    {
        var shell = TestShell.Flat(new ShellViewModel(null!, null!, null!));
        var changed = new List<string?>();
        shell.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        shell.CardSize = CardSize.Small;

        Assert.Equal((11d, 11d), (shell.CardTitleFontSize, shell.CardSubtitleFontSize));
        Assert.Contains(nameof(ShellViewModel.CardTitleFontSize), changed);
        shell.CardSize = CardSize.Large;
        Assert.True(shell.CardTitleFontSize < 14); // 以前のタイトル（14px・2 行）より小さい
    }
}
