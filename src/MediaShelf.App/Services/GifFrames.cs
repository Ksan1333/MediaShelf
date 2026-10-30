using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Services;

/// <summary>動く画像（GIF・WebP）の 1 コマ（重ね終えた画面全体）と、次のコマまでの時間。</summary>
public sealed record AnimationFrame(BitmapSource Image, TimeSpan Delay);

/// <summary>
/// アニメーション GIF をコマに分ける（v0.31.0。WPF の Image は GIF を動かさないため）。
/// GIF のコマは画面の一部だけを描き、前のコマに重ねる（消し方 = disposal も守る）ので、重ね終えた画面全体を 1 コマずつ作る。
/// 大きすぎるもの（コマ × 画面の大きさが MaxBytes を超える・コマが MaxFrames を超える）は動かさない（null）。
/// </summary>
public static class GifFrames
{
    public const int MaxFrames = 600;
    public const long MaxBytes = 96L * 1024 * 1024;

    /// <summary>GIF のファイルの頭（GIF87a / GIF89a）か。</summary>
    public static bool IsGif(ReadOnlySpan<byte> bytes) => bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8';

    /// <summary>2 コマ以上の GIF ならコマを返す。1 コマ・読めない・大きすぎるときは null（ふつうの画像として出す）。</summary>
    public static IReadOnlyList<AnimationFrame>? Decode(byte[] bytes, int maxSide)
    {
        if (!IsGif(bytes))
            return null;
        try
        {
            var decoder = new GifBitmapDecoder(new MemoryStream(bytes, writable: false), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count < 2 || decoder.Frames.Count > MaxFrames)
                return null;
            var width = Query(decoder.Metadata, "/logscrdesc/Width", decoder.Frames[0].PixelWidth);
            var height = Query(decoder.Metadata, "/logscrdesc/Height", decoder.Frames[0].PixelHeight);
            if (width <= 0 || height <= 0 || Math.Max(width, height) > maxSide || (long)width * height * 4 * decoder.Frames.Count > MaxBytes)
                return null;

            var canvas = new byte[width * height * 4];
            var frames = new List<AnimationFrame>(decoder.Frames.Count);
            foreach (var frame in decoder.Frames)
            {
                var metadata = frame.Metadata as BitmapMetadata;
                var left = Query(metadata, "/imgdesc/Left", 0);
                var top = Query(metadata, "/imgdesc/Top", 0);
                var delay = Query(metadata, "/grctlext/Delay", 10); // 1/100 秒
                var disposal = Query(metadata, "/grctlext/Disposal", 0);
                // 前のコマに戻す（disposal 3）ための控え
                var before = disposal == 3 ? (byte[])canvas.Clone() : null;

                var source = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                var (w, h) = (source.PixelWidth, source.PixelHeight);
                var pixels = new byte[w * h * 4];
                source.CopyPixels(pixels, w * 4, 0);
                for (var y = 0; y < h; y++)
                {
                    var cy = top + y;
                    if (cy < 0 || cy >= height)
                        continue;
                    for (var x = 0; x < w; x++)
                    {
                        var cx = left + x;
                        if (cx < 0 || cx >= width)
                            continue;
                        var from = (y * w + x) * 4;
                        if (pixels[from + 3] == 0)
                            continue; // 透明の色は下のコマを残す
                        Array.Copy(pixels, from, canvas, (cy * width + cx) * 4, 4);
                    }
                }
                var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, canvas, width * 4);
                image.Freeze();
                // 速すぎる指定（0・1）はブラウザと同じく 0.1 秒にする
                frames.Add(new AnimationFrame(image, TimeSpan.FromMilliseconds(delay < 2 ? 100 : delay * 10)));

                if (disposal == 2)
                {
                    // 描いた部分を透明に戻す
                    var (x0, x1) = (Math.Max(0, left), Math.Min(width, left + w));
                    for (var y = Math.Max(0, top); y < Math.Min(height, top + h) && x1 > x0; y++)
                        Array.Clear(canvas, (y * width + x0) * 4, (x1 - x0) * 4);
                }
                else if (before is not null)
                {
                    canvas = before;
                }
            }
            return frames;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException
            or OverflowException or IOException)
        {
            return null;
        }
    }

    private static int Query(ImageMetadata? metadata, string query, int fallback)
    {
        try
        {
            return metadata is BitmapMetadata bitmap && bitmap.ContainsQuery(query) && bitmap.GetQuery(query) is { } value
                ? Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture)
                : fallback;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or FormatException or InvalidCastException or ArgumentException)
        {
            return fallback;
        }
    }
}
