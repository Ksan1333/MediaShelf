using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>
/// 動く WebP（v0.32.0、v0.33.0 で 1 コマずつ描く形に）。Windows の WebP の読み込みではコマの間隔・重ね方が取れないため、SkiaSharp で読む（ADR 0006）。
/// 先に持つのはファイルの中身だけで、コマは再生しながら前のコマの上に描く。動かない WebP・読めないものは null（ふつうの画像として出す）。
/// </summary>
public sealed class WebpAnimation : AnimatedImage
{
    private readonly SKData _data;

    private WebpAnimation(SKData data, int width, int height, IReadOnlyList<TimeSpan> delays, BitmapSource first)
        : base(width, height, delays, first) => _data = data;

    /// <summary>RIFF/WEBP で、VP8X の「動く」の印が立っているか。</summary>
    public static bool IsAnimatedWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 21
        && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)
        && bytes[12..16].SequenceEqual("VP8X"u8) && (bytes[20] & 0x02) != 0;

    /// <summary>2 コマ以上の動く WebP なら読む（最初のコマまで描いて確かめる）。</summary>
    public static new WebpAnimation? Decode(byte[] bytes, int maxSide)
    {
        if (!IsAnimatedWebp(bytes))
            return null;
        SKData? data = null;
        try
        {
            data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec is null)
                return null;
            var infos = codec.FrameInfo;
            var (width, height) = (codec.Info.Width, codec.Info.Height);
            if (infos.Length < 2 || infos.Length > MaxFrames || width <= 0 || height <= 0 || Math.Max(width, height) > maxSide)
                return null;
            using var cursor = new Cursor(data, width, height, infos.Length);
            var first = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, cursor.Canvas, width * 4);
            first.Freeze();
            var animation = new WebpAnimation(data, width, height, [.. infos.Select(f => DelayOf(f.Duration))], first);
            data = null; // animation が持つ
            return animation;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException or OutOfMemoryException
            or DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return null; // 部品が読めないときも最初のコマ（Windows の読み込み）で出す
        }
        finally
        {
            data?.Dispose();
        }
    }

    public override AnimationCursor CreateCursor() => new Cursor(_data, Width, Height, FrameCount);

    private sealed class Cursor : AnimationCursor
    {
        private readonly SKCodec _codec;
        private readonly SKImageInfo _info;
        private readonly int _count;

        public Cursor(SKData data, int width, int height, int count)
            : base(width, height)
        {
            _codec = SKCodec.Create(data) ?? throw new InvalidOperationException("WebP を読めません");
            _info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
            _count = count;
            Draw(0);
        }

        public override void Advance() => Draw(Index + 1 >= _count ? 0 : Index + 1);

        /// <summary>
        /// index のコマを描く。画面には 1 つ前のコマがあるので、それを下にして描く（Skia が前のコマを使えないと言えば、
        /// 下になるコマから Skia に描き直させる）。
        /// </summary>
        private void Draw(int index)
        {
            var handle = GCHandle.Alloc(Canvas, GCHandleType.Pinned);
            try
            {
                var result = index == 0 ? SKCodecResult.InvalidParameters : Decode(index, index - 1, handle);
                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                {
                    Array.Clear(Canvas);
                    result = Decode(index, -1, handle);
                }
                if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
                    throw new InvalidOperationException($"WebP のコマ {index + 1} を描けません（{result}）");
            }
            finally
            {
                handle.Free();
            }
            Index = index;
        }

        private SKCodecResult Decode(int index, int prior, GCHandle handle) =>
            _codec.GetPixels(_info, handle.AddrOfPinnedObject(), Width * 4, new SKCodecOptions(index, prior));

        public override void Dispose() => _codec.Dispose();
    }
}
