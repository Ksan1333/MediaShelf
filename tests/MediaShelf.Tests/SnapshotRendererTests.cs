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

    /// <summary>v0.71.0: 画面のタブの帯を描く。足したタブの名前が描かれ、今のタブの上に紫の線が出る。</summary>
    [Fact]
    public void ScreenTabs_AreDrawnAboveTheHeader()
    {
        var one = Path.Combine(_tempDir, "one-tab.png");
        var three = Path.Combine(_tempDir, "three-tabs.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(one, 1280, 800, 1.0, Demo: true) { Page = "フォルダー" });
            SnapshotScenario.Run(new SnapshotOptions(three, 1280, 800, 1.0, Demo: true) { Page = "フォルダー", Tabs = true });
            return 0;
        });
        var (onePixels, threePixels) = StaRunner.Run(() => (Pixels(one), Pixels(three)));

        // 2 つ目・3 つ目のタブの場所（帯の中、1 つ目のタブより右）: 3 つのときだけ文字が描かれる
        int Colors(uint[] pixels) => Enumerable.Range(4, 34).SelectMany(y => Enumerable.Range(420, 160).Select(x => pixels[y * 1280 + x])).Distinct().Count();
        Assert.True(Colors(threePixels) > Colors(onePixels) + 5, $"{Colors(onePixels)} → {Colors(threePixels)}");
        // 今のタブ（左端）の上の線は紫（#7C5CFF）
        static bool IsAccent(uint p) => (p & 0xFFFFFF) == 0x7C5CFF;
        Assert.Contains(Enumerable.Range(0, 12).SelectMany(y => Enumerable.Range(260, 60).Select(x => threePixels[y * 1280 + x])), IsAccent);
        Assert.DoesNotContain(Enumerable.Range(0, 12).SelectMany(y => Enumerable.Range(420, 160).Select(x => threePixels[y * 1280 + x])), IsAccent);
    }

    private static uint[] Pixels(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return pixels;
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
