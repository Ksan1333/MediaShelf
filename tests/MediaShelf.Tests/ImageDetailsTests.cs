using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>画像の情報（2026-11-22 ユーザー希望「画像の情報（EXIF：カメラ・撮影日・大きさ）の表示」）。</summary>
public sealed class ImageDetailsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Jpeg_ReadsSizeCameraAndDateTaken()
    {
        var path = _temp.Combine("架空の写真.jpg");
        StaRunner.Run(() =>
        {
            var pixels = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Bgr32, null, new byte[64 * 48 * 4], 64 * 4);
            var meta = new BitmapMetadata("jpg")
            {
                CameraManufacturer = "架空カメラ",
                CameraModel = "架空カメラ X1",
                DateTaken = "2024/03/05 14:22:00",
            };
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(pixels, null, meta, null));
            using var stream = File.Create(path);
            encoder.Save(stream);
            return 0;
        });

        var rows = ImageDetails.Read(path).ToDictionary(r => r.Label, r => r.Value);

        Assert.Equal("64 × 48 px", rows["画像の大きさ"]);
        Assert.Equal("架空カメラ X1", rows["カメラ"]); // 型番にメーカー名が入っていれば重ねない
        Assert.Equal("2024/03/05 14:22", rows["撮影日時"]);
    }

    [Fact]
    public void NotAnImage_OrMissing_GivesNoRows()
    {
        var broken = _temp.Combine("壊れた.jpg");
        File.WriteAllText(broken, "画像ではない");
        Assert.Empty(ImageDetails.Read(broken));
        Assert.Empty(ImageDetails.Read(_temp.Combine("ない.jpg")));
        Assert.Empty(ImageDetails.Read(null));
    }

    [Fact]
    public void Rational_IsNumeratorOverDenominator()
    {
        Assert.Equal(1 / 250.0, ImageDetails.Rational((250UL << 32) | 1UL)!.Value, 6);
        Assert.Equal(("1/250 秒", "1/4 秒", "0.7 秒", "2.5 秒"),
            (ImageDetails.ExposureText(1 / 250.0), ImageDetails.ExposureText(0.25), ImageDetails.ExposureText(0.7), ImageDetails.ExposureText(2.5)));
        Assert.Null(ImageDetails.Rational(5UL)); // 分母 0
    }
}
