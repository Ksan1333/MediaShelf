using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

public sealed class SnapshotRendererTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void RenderToPng_WritesShellImageWithoutShowingWindow()
    {
        var path = Path.Combine(_tempDir, "shell.png");

        var (width, height, distinctColors) = StaRunner.Run(() =>
        {
            SnapshotRenderer.RenderToPng(new ShellView(), 1280, 800, 1.0, path);
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new int[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
            return (frame.PixelWidth, frame.PixelHeight, pixels.Distinct().Count());
        });

        Assert.Equal(1280, width);
        Assert.Equal(800, height);
        // 単色（何も描画されていない）でないこと
        Assert.True(distinctColors > 10, $"distinct colors: {distinctColors}");
    }

    [Fact]
    public void RenderToPng_DoesNotOverwriteExistingFile()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "exists.png");
        File.WriteAllText(path, "keep");

        Assert.Throws<AggregateException>(() =>
            StaRunner.Run(() => { SnapshotRenderer.RenderToPng(new ShellView(), 320, 200, 1.0, path); return 0; }));
        Assert.Equal("keep", File.ReadAllText(path));
    }

    [Fact]
    public void DemoScenario_ScansFictionalLibraryAndWritesImage()
    {
        var path = Path.Combine(_tempDir, "demo.png");

        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1280, 800, 1.0, Demo: true));
            return 0;
        });

        Assert.True(new FileInfo(path).Length > 1000);
    }

    [Fact]
    public void Render_AppliesScale()
    {
        var size = StaRunner.Run(() =>
        {
            var bitmap = SnapshotRenderer.Render(new ShellView(), 800, 500, 1.5);
            return (bitmap.PixelWidth, bitmap.PixelHeight);
        });
        Assert.Equal((1200, 750), size);
    }
}
