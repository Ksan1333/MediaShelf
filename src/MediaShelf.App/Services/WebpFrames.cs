using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>
/// 動く WebP をコマに分ける（v0.32.0。Windows の WebP の読み込みは最初のコマしか出さないため、SkiaSharp で読む。ADR 0006）。
/// 前のコマに重ねるもの（RequiredFrame）は、重ね終えた画面全体を 1 コマずつ作る。
/// 動かない WebP・読めないもの・大きすぎるもの（GifFrames と同じ上限）は null（ふつうの画像として出す）。
/// </summary>
public static class WebpFrames
{
    /// <summary>RIFF/WEBP で、VP8X の「動く」の印が立っているか。</summary>
    public static bool IsAnimatedWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 21
        && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)
        && bytes[12..16].SequenceEqual("VP8X"u8) && (bytes[20] & 0x02) != 0;

    /// <summary>2 コマ以上の動く WebP ならコマを返す。</summary>
    public static IReadOnlyList<AnimationFrame>? Decode(byte[] bytes, int maxSide)
    {
        if (!IsAnimatedWebp(bytes))
            return null;
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null)
                return null;
            var infos = codec.FrameInfo;
            var (width, height) = (codec.Info.Width, codec.Info.Height);
            if (infos.Length < 2 || infos.Length > GifFrames.MaxFrames || width <= 0 || height <= 0 || Math.Max(width, height) > maxSide
                || (long)width * height * 4 * infos.Length > GifFrames.MaxBytes)
                return null;

            var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            var stride = width * 4;
            var canvases = new byte[infos.Length][];
            var frames = new List<AnimationFrame>(infos.Length);
            for (var i = 0; i < infos.Length; i++)
            {
                var canvas = new byte[stride * height];
                var prior = infos[i].RequiredFrame;
                if (prior >= 0 && prior < i)
                    Array.Copy(canvases[prior], canvas, canvas.Length); // 前のコマの上に描く
                else
                    prior = -1;
                var handle = GCHandle.Alloc(canvas, GCHandleType.Pinned);
                try
                {
                    var result = codec.GetPixels(info, handle.AddrOfPinnedObject(), stride, new SKCodecOptions(i, prior));
                    if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                        return null;
                }
                finally
                {
                    handle.Free();
                }
                canvases[i] = canvas;
                var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, canvas, stride);
                image.Freeze();
                // 速すぎる指定（20ms 未満）はブラウザと同じく 0.1 秒にする
                var duration = infos[i].Duration;
                frames.Add(new AnimationFrame(image, TimeSpan.FromMilliseconds(duration < 20 ? 100 : duration)));
            }
            return frames;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException or OutOfMemoryException
            or DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return null; // 部品が読めないときも最初のコマ（Windows の読み込み）で出す
        }
    }
}
