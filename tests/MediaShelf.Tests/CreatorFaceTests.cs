using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using Xunit;

namespace MediaShelf.Tests;

public sealed class CreatorFaceTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    /// <summary>同じ場所のアイコンを取り直したら、前の絵ではなく新しい絵を出す。</summary>
    [Fact]
    public void Decode_ReadsTheNewPicture_AfterTheFileIsReplaced()
    {
        var path = _temp.Combine("1.img");
        Write(path, Colors.Red);
        var before = CreatorAutoFill.Decode(path, 4)!;
        Write(path, Colors.Blue);
        var after = CreatorAutoFill.Decode(path, 4)!;
        Assert.NotEqual(Pixel(before), Pixel(after));
    }

    /// <summary>絵文字で始まる名前の頭文字は、絵文字ごと出す（半分に割らない）。</summary>
    [Theory]
    [InlineData("🍓架空", "🍓")]
    [InlineData("架空", "架")]
    [InlineData("", "?")]
    public void Initial_KeepsAnEmojiWhole(string name, string initial) =>
        Assert.Equal(initial, new CreatorFace(new(1, name, null, false, [], [], 0, 0, default)).Initial);

    private static void Write(string path, Color color)
    {
        var pixels = Enumerable.Range(0, 16).SelectMany(_ => new byte[] { color.B, color.G, color.R, 255 }).ToArray();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgr32, null, pixels, 16)));
        using var file = File.Create(path);
        encoder.Save(file);
    }

    private static (byte, byte, byte) Pixel(ImageSource image)
    {
        var data = new byte[4];
        new FormatConvertedBitmap((BitmapSource)image, PixelFormats.Bgr32, null, 0).CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), data, 4, 0);
        return (data[2], data[1], data[0]);
    }
}
