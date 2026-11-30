using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.Remote.Media;

namespace MediaShelf.App.Remote;

/// <summary>
/// サムネイル・縮めたページの JPEG を、Windows の画像の部品（WIC。WPF の BitmapDecoder）で作る。
/// EXIF の向きに合わせて回す。HEIC・AVIF は Windows の拡張がないと読めないので、ここでは受けずに ffmpeg に任せる。
/// </summary>
internal sealed class WpfImageResizer : IImageResizer
{
    private static readonly HashSet<string> Readable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".ico",
    };

    public bool CanRead(string fileName) => Readable.Contains(Path.GetExtension(fileName));

    public Task<bool> TryMakeJpegAsync(string src, string outJpeg, int maxPx, int quality, CancellationToken ct) =>
        Task.Run(() => TryMake(src, outJpeg, maxPx, quality), ct);

    private static bool TryMake(string src, string outJpeg, int maxPx, int quality)
    {
        try
        {
            BitmapFrame frame;
            using (var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var decoder = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
                if (decoder.Frames.Count == 0)
                    return false;
                frame = decoder.Frames[0];
            }
            BitmapSource image = frame;
            var orientation = Orientation(frame);
            var (w, h) = orientation is >= 5 and <= 8 ? (image.PixelHeight, image.PixelWidth) : (image.PixelWidth, image.PixelHeight);
            var scale = maxPx > 0 && Math.Max(w, h) > maxPx ? (double)maxPx / Math.Max(w, h) : 1.0;

            var transforms = new TransformGroup();
            switch (orientation)
            {
                case 2: transforms.Children.Add(new ScaleTransform(-1, 1)); break;
                case 3: transforms.Children.Add(new RotateTransform(180)); break;
                case 4: transforms.Children.Add(new ScaleTransform(1, -1)); break;
                case 5: transforms.Children.Add(new RotateTransform(90)); transforms.Children.Add(new ScaleTransform(-1, 1)); break;
                case 6: transforms.Children.Add(new RotateTransform(90)); break;
                case 7: transforms.Children.Add(new RotateTransform(270)); transforms.Children.Add(new ScaleTransform(-1, 1)); break;
                case 8: transforms.Children.Add(new RotateTransform(270)); break;
            }
            if (scale < 1.0)
                transforms.Children.Add(new ScaleTransform(scale, scale));
            if (transforms.Children.Count > 0)
            {
                image = new TransformedBitmap(image, transforms);
            }
            // JPEG は透明を持てないので、白の上に置いたのと同じにする（どの形式も Bgra32 に変えてから、手で白と混ぜる）
            if (image.Format != PixelFormats.Bgr24 && image.Format != PixelFormats.Gray8)
                image = OnWhite(new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0));
            image.Freeze();

            var encoder = new JpegBitmapEncoder { QualityLevel = Math.Clamp(quality, 1, 100) };
            encoder.Frames.Add(BitmapFrame.Create(image));
            Directory.CreateDirectory(Path.GetDirectoryName(outJpeg)!);
            var tmp = outJpeg + ".tmp";
            using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
                encoder.Save(output);
            File.Move(tmp, outJpeg, overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or InvalidOperationException or System.Runtime.InteropServices.COMException or FileFormatException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>EXIF の向き（1〜8。なければ 1）。</summary>
    private static int Orientation(BitmapFrame frame)
    {
        try
        {
            if (frame.Metadata is BitmapMetadata meta)
            {
                foreach (var query in new[] { "/app1/ifd/{ushort=274}", "/ifd/{ushort=274}" })
                {
                    if (meta.ContainsQuery(query) && meta.GetQuery(query) is { } v)
                    {
                        var o = Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture);
                        return o is >= 1 and <= 8 ? o : 1;
                    }
                }
            }
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException or FormatException
            or InvalidCastException or System.Runtime.InteropServices.COMException)
        {
        }
        return 1;
    }

    /// <summary>Bgra32 の画像を白の上に置いて、透明のない Bgr24 の画像にする（画面の部品を使わないので、どのスレッドでも動く）。</summary>
    private static BitmapSource OnWhite(BitmapSource bgra)
    {
        int w = bgra.PixelWidth, h = bgra.PixelHeight;
        var src = new byte[checked(w * h * 4)];
        bgra.CopyPixels(src, w * 4, 0);
        var stride = (w * 3 + 3) & ~3;
        var dst = new byte[checked(stride * h)];
        for (var y = 0; y < h; y++)
        {
            var si = y * w * 4;
            var di = y * stride;
            for (var x = 0; x < w; x++, si += 4, di += 3)
            {
                var a = src[si + 3];
                dst[di] = (byte)((src[si] * a + 255 * (255 - a)) / 255);
                dst[di + 1] = (byte)((src[si + 1] * a + 255 * (255 - a)) / 255);
                dst[di + 2] = (byte)((src[si + 2] * a + 255 * (255 - a)) / 255);
            }
        }
        return BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr24, null, dst, stride);
    }
}
