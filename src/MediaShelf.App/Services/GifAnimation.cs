using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Services;

/// <summary>
/// 動く GIF（v0.31.0、v0.33.0 で 1 コマずつ描く形に）。WPF の Image は GIF を動かさないため、コマを自分で重ねる。
/// GIF のコマは画面の一部だけを描いて前のコマに重ねる（消し方 = disposal も守る）。
/// 先に持つのはコマの部分の色番号（1 画素 1 バイト）とパレットだけで、画面全体は再生しながら描く。
/// </summary>
public sealed class GifAnimation : AnimatedImage
{
    /// <summary>持っておくコマの部分の合計の上限（色番号 1 バイト、色番号でないものは 4 バイト）。</summary>
    public const long MaxBytes = 256L * 1024 * 1024;

    private readonly Frame[] _frames;

    private GifAnimation(int width, int height, Frame[] frames, BitmapSource first)
        : base(width, height, [.. frames.Select(f => f.Delay)], first) => _frames = frames;

    /// <summary>コマの部分。Indices（色番号）と Palette か、Colors（色そのもの）のどちらか。色は Pbgra32、透明は 0。</summary>
    private sealed record Frame(int Left, int Top, int Width, int Height, byte[]? Indices, uint[]? Palette, uint[]? Colors, int Disposal, TimeSpan Delay);

    /// <summary>GIF のファイルの頭（GIF87a / GIF89a）か。</summary>
    public static bool IsGif(ReadOnlySpan<byte> bytes) => bytes.Length >= 6 && bytes[0] == 'G' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == '8';

    /// <summary>2 コマ以上の GIF なら読む。1 コマ・読めない・大きすぎるときは null（ふつうの画像として出す）。</summary>
    public static new GifAnimation? Decode(byte[] bytes, int maxSide)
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
            if (width <= 0 || height <= 0 || Math.Max(width, height) > maxSide)
                return null;

            var frames = new Frame[decoder.Frames.Count];
            long total = 0;
            for (var i = 0; i < frames.Length; i++)
            {
                var source = decoder.Frames[i];
                var metadata = source.Metadata as BitmapMetadata;
                var (w, h) = (source.PixelWidth, source.PixelHeight);
                var left = Query(metadata, "/imgdesc/Left", 0);
                var top = Query(metadata, "/imgdesc/Top", 0);
                var delay = DelayOf(Query(metadata, "/grctlext/Delay", 10) * 10); // 1/100 秒
                var disposal = Query(metadata, "/grctlext/Disposal", 0);
                if (source.Palette is { Colors.Count: > 0 } palette)
                {
                    total += (long)w * h;
                    if (total > MaxBytes)
                        return null;
                    BitmapSource indexed = source.Format == PixelFormats.Indexed8 ? source : new FormatConvertedBitmap(source, PixelFormats.Indexed8, palette, 0);
                    var indices = new byte[w * h];
                    indexed.CopyPixels(indices, w, 0);
                    frames[i] = new Frame(left, top, w, h, indices, [.. palette.Colors.Select(Premultiply)], null, disposal, delay);
                }
                else
                {
                    total += (long)w * h * 4;
                    if (total > MaxBytes)
                        return null;
                    var colors = new uint[w * h];
                    new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0).CopyPixels(colors, w * 4, 0);
                    frames[i] = new Frame(left, top, w, h, null, null, colors, disposal, delay);
                }
            }

            using var cursor = new Cursor(frames, width, height);
            var first = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, cursor.Canvas, width * 4);
            first.Freeze();
            return new GifAnimation(width, height, frames, first);
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or ArgumentException or InvalidOperationException
            or OverflowException or IOException or OutOfMemoryException)
        {
            return null;
        }
    }

    public override AnimationCursor CreateCursor() => new Cursor(_frames, Width, Height);

    private static uint Premultiply(Color c)
    {
        if (c.A == 0)
            return 0;
        uint Mul(byte v) => (uint)(v * c.A / 255);
        return ((uint)c.A << 24) | (Mul(c.R) << 16) | (Mul(c.G) << 8) | Mul(c.B);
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

    private sealed class Cursor : AnimationCursor
    {
        private readonly Frame[] _frames;
        private readonly int _height;
        private uint[]? _saved; // 前のコマに戻す（disposal 3）ための控え

        public Cursor(Frame[] frames, int width, int height)
            : base(width, height)
        {
            _frames = frames;
            _height = height;
            Draw(0);
        }

        public override void Advance()
        {
            var frames = _frames;
            var shown = frames[Index];
            var next = Index + 1;
            if (next >= frames.Length)
            {
                // 最初に戻る: まっさらから描き直す
                Array.Clear(Canvas);
                _saved = null;
                Draw(0);
                return;
            }
            if (shown.Disposal == 2)
            {
                // 描いた部分を透明に戻す
                var (x0, x1) = (Math.Max(0, shown.Left), Math.Min(Width, shown.Left + shown.Width));
                for (var y = Math.Max(0, shown.Top); y < Math.Min(_height, shown.Top + shown.Height) && x1 > x0; y++)
                    Array.Clear(Canvas, y * Width + x0, x1 - x0);
            }
            else if (shown.Disposal == 3 && _saved is not null)
            {
                Array.Copy(_saved, Canvas, Canvas.Length);
            }
            Draw(next);
        }

        private void Draw(int index)
        {
            var frame = _frames[index];
            if (frame.Disposal == 3)
                Array.Copy(Canvas, _saved ??= new uint[Canvas.Length], Canvas.Length);
            for (var y = 0; y < frame.Height; y++)
            {
                var cy = frame.Top + y;
                if (cy < 0 || cy >= _height)
                    continue;
                var row = y * frame.Width;
                var to = cy * Width;
                for (var x = 0; x < frame.Width; x++)
                {
                    var cx = frame.Left + x;
                    if (cx < 0 || cx >= Width)
                        continue;
                    var color = frame.Indices is { } indices
                        ? (indices[row + x] is var i && i < frame.Palette!.Length ? frame.Palette[i] : 0)
                        : frame.Colors![row + x];
                    if (color >> 24 != 0)
                        Canvas[to + cx] = color; // 透明の色は下のコマを残す
                }
            }
            Index = index;
        }
    }
}
