using System.Buffers.Binary;
using System.IO;
using System.Text;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>切り抜く枠。向きを直したあとの絵の、左上から 0〜1。</summary>
public readonly record struct CropArea(double X, double Y, double Width, double Height)
{
    public static readonly CropArea All = new(0, 0, 1, 1);
}

/// <summary>画像の編集（docs/design/features/edit.md）。何をするかだけを持ち、絵は持たない（「1 つ戻す」は前の値に戻すだけ）。</summary>
public sealed record PictureEdit
{
    public static readonly PictureEdit None = new();

    /// <summary>右へ 90°ずつ回す数（0〜3）。回したあとに <see cref="Flip"/>。</summary>
    public int Turns { get; init; }

    /// <summary>左右反転。</summary>
    public bool Flip { get; init; }

    public CropArea Crop { get; init; } = CropArea.All;

    /// <summary>明るさ・コントラスト・あざやかさ・暖かさ（−100〜100。0 はそのまま）。</summary>
    public int Brightness { get; init; }

    public int Contrast { get; init; }

    public int Saturation { get; init; }

    public int Warmth { get; init; }

    /// <summary>長い辺をこの大きさまで縮める（0 はそのまま。小さい絵は広げない）。</summary>
    public int LongSide { get; init; }

    /// <summary>コマの出し方（動く GIF と動画だけ）。</summary>
    public MotionEdit Motion { get; init; } = MotionEdit.None;

    /// <summary>音を消す（動画だけ）。</summary>
    public bool Mute { get; init; }

    public bool HasColor => (Brightness, Contrast, Saturation, Warmth) != (0, 0, 0, 0);

    /// <summary>見えている絵を回す（1 で右、−1 で左）。枠も一緒に回る。</summary>
    public PictureEdit Turn(int step)
    {
        var c = Crop;
        var right = step > 0;
        return this with
        {
            Turns = (Turns + (Flip ? -step : step) + 4) % 4, // 反転しているときは、反転の前では逆向き
            Crop = right ? new(1 - c.Y - c.Height, c.X, c.Height, c.Width) : new(c.Y, 1 - c.X - c.Width, c.Height, c.Width),
        };
    }

    public PictureEdit Mirror() => this with { Flip = !Flip, Crop = Crop with { X = 1 - Crop.X - Crop.Width } };

    /// <summary>向きを直したあとの縦横。</summary>
    public (int Width, int Height) Turned(int width, int height) => Turns % 2 == 0 ? (width, height) : (height, width);

    /// <summary>切り抜く所（向きを直したあとの点）。1 点より小さくしない。</summary>
    public SKRectI CropPixels(int width, int height)
    {
        var (w, h) = Turned(width, height);
        var left = Math.Clamp((int)Math.Round(Crop.X * w), 0, w - 1);
        var top = Math.Clamp((int)Math.Round(Crop.Y * h), 0, h - 1);
        return new(left, top, Math.Clamp((int)Math.Round((Crop.X + Crop.Width) * w), left + 1, w), Math.Clamp((int)Math.Round((Crop.Y + Crop.Height) * h), top + 1, h));
    }

    /// <summary>できあがりの縦横。</summary>
    public (int Width, int Height) Result(int width, int height)
    {
        var crop = CropPixels(width, height);
        var scale = LongSide > 0 ? Math.Min(1, LongSide / (double)Math.Max(crop.Width, crop.Height)) : 1;
        return (Math.Max(1, (int)Math.Round(crop.Width * scale)), Math.Max(1, (int)Math.Round(crop.Height * scale)));
    }
}

/// <summary>編集のために読んだもの（画像の向きの情報は、もう絵に反映してある）。</summary>
/// <param name="motion">動く GIF のコマ（止まった絵なら null。Bitmap は最初のコマ）。</param>
public sealed class EditSource(SKBitmap bitmap, byte[] bytes, SKEncodedImageFormat format, GifAnimation? motion = null) : IDisposable
{
    /// <summary>動画（絵は、再生部品が描く）。</summary>
    public EditSource(EditVideo video) : this(new SKBitmap(1, 1), [], default) => Video = video;

    public SKBitmap Bitmap { get; } = bitmap;

    public GifAnimation? Motion { get; } = motion;

    public EditVideo? Video { get; }

    /// <summary>元の縦横（見えるとおりの向き）。</summary>
    public (int Width, int Height) Size => Video is { } video ? (video.Width, video.Height) : (Bitmap.Width, Bitmap.Height);

    /// <summary>編集したものの拡張子。</summary>
    public string ExtensionFor(string path) => Video is not null ? ".mp4" : Motion is null ? PictureEditor.ExtensionFor(path) : ".gif";

    internal byte[] Bytes { get; } = bytes;

    internal SKEncodedImageFormat Format { get; } = format;

    public void Dispose() => Bitmap.Dispose();
}

/// <summary>画像の切り抜き・向き・色・大きさを直して、新しいファイルの中身を作る。元のファイルは読むだけ。</summary>
public static class PictureEditor
{
    private const int JpegQuality = 95;

    /// <summary>これより多い点の画像は、メモリが足りなくなるので編集しない。</summary>
    private const long MostPixels = 200_000_000;

    private static readonly string[] Extensions = [".jpg", ".jpeg", ".jfif", ".png", ".webp", ".bmp", ".gif"];

    /// <summary>編集できる形式か（名前だけで見る。動く画像かどうかは開いたときに分かる）。</summary>
    public static bool Supports(string path) => Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>止まった絵を編集したファイルの拡張子（BMP と 1 コマの GIF は、書き出せる PNG にする）。</summary>
    public static string ExtensionFor(string path) => Path.GetExtension(path).ToLowerInvariant() is ".bmp" or ".gif" ? ".png" : Path.GetExtension(path);

    /// <summary>編集のために読む。できなければ理由。</summary>
    public static (EditSource? Source, string? Problem) Load(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex is FileNotFoundException or DirectoryNotFoundException ? "ファイルが見つかりません" : ex.Message);
        }
        if (GifAnimation.Decode(bytes, int.MaxValue) is { } motion)
        {
            var first = MotionEditor.CanvasFor(motion);
            using var cursor = motion.CreateCursor();
            MotionEditor.Fill(first, cursor.Canvas);
            return (new(first, bytes, SKEncodedImageFormat.Gif, motion), null);
        }
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            return (null, "画像として読めません");
        if (codec.FrameCount > 1 || PngChunks(bytes).Any(c => c.Type == "acTL"))
            return (null, codec.EncodedFormat == SKEncodedImageFormat.Gif ? "GIF が大きすぎるか、途中で壊れています" : "動く WebP・PNG は編集できません");
        if ((long)codec.Info.Width * codec.Info.Height > MostPixels)
            return (null, "画像が大きすぎて編集できません");
        var opaque = codec.Info.AlphaType == SKAlphaType.Opaque;
        using var own = codec.Info.ColorSpace;
        using var srgb = SKColorSpace.CreateSrgb();
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, opaque ? SKAlphaType.Opaque : SKAlphaType.Premul, own ?? srgb);
        SKBitmap? bitmap = null;
        try
        {
            bitmap = Allocate(info);
            if (codec.GetPixels(info, bitmap.GetPixels()) == SKCodecResult.Success)
                return (new(Upright(bitmap, codec.EncodedOrigin), bytes, codec.EncodedFormat), null);
            bitmap.Dispose();
            return (null, "画像が途中で壊れています");
        }
        catch (OutOfMemoryException)
        {
            bitmap?.Dispose();
            return (null, "メモリが足りません");
        }
    }

    private static SKBitmap Allocate(SKImageInfo info)
    {
        var bitmap = new SKBitmap();
        if (bitmap.TryAllocPixels(info))
            return bitmap;
        bitmap.Dispose();
        throw new OutOfMemoryException();
    }

    private static SKBitmap Upright(SKBitmap from, SKEncodedOrigin origin)
    {
        float w = from.Width, h = from.Height;
        SKMatrix? turn = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => null,
        };
        if (turn is not { } matrix)
            return from;
        using (from)
        {
            var sideways = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
            var to = Allocate(sideways ? from.Info.WithSize(from.Height, from.Width) : from.Info);
            using var canvas = new SKCanvas(to);
            canvas.SetMatrix(matrix);
            Draw(canvas, from, new SKSamplingOptions(SKFilterMode.Nearest), null);
            return to;
        }
    }

    private static void Draw(SKCanvas canvas, SKBitmap picture, SKSamplingOptions sampling, SKColorFilter? color)
    {
        using var image = SKImage.FromPixels(picture.PeekPixels()); // 写さずに描く
        using var paint = new SKPaint { BlendMode = SKBlendMode.Src, ColorFilter = color };
        canvas.DrawImage(image, 0, 0, sampling, paint);
    }

    /// <summary>編集したあとの絵。</summary>
    public static SKBitmap Render(SKBitmap picture, PictureEdit edit)
    {
        var (width, height) = edit.Result(picture.Width, picture.Height);
        var to = Allocate(picture.Info.WithSize(width, height));
        Render(picture, edit, to);
        return to;
    }

    /// <summary>編集したあとの絵を、できあがりの大きさの to に描く。</summary>
    internal static void Render(SKBitmap picture, PictureEdit edit, SKBitmap to)
    {
        var crop = edit.CropPixels(picture.Width, picture.Height);
        var (width, height) = (to.Width, to.Height);
        using var canvas = new SKCanvas(to);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(width / (float)crop.Width, height / (float)crop.Height);
        canvas.Translate(-crop.Left, -crop.Top);
        var (w, _) = edit.Turned(picture.Width, picture.Height);
        if (edit.Flip)
        {
            canvas.Translate(w, 0);
            canvas.Scale(-1, 1);
        }
        switch (edit.Turns)
        {
            case 1:
                canvas.Concat(new SKMatrix(0, -1, picture.Height, 1, 0, 0, 0, 0, 1));
                break;
            case 2:
                canvas.Concat(new SKMatrix(-1, 0, picture.Width, 0, -1, picture.Height, 0, 0, 1));
                break;
            case 3:
                canvas.Concat(new SKMatrix(0, 1, 0, -1, 0, picture.Width, 0, 0, 1));
                break;
        }
        using var color = edit.HasColor ? SKColorFilter.CreateColorMatrix(ColorMatrix(edit)) : null;
        // 大きさを変えないときは、点をそのまま写す（ぼけない）
        Draw(canvas, picture, crop.Width == width && crop.Height == height ? new(SKFilterMode.Nearest) : new(SKFilterMode.Linear, SKMipmapMode.Linear), color);
    }

    /// <summary>色の直し（あざやかさ → コントラスト → 明るさ・暖かさ）。4 列 × 4 行と、足す分。</summary>
    internal static float[] ColorMatrix(PictureEdit edit)
    {
        const float r = 0.2126f, g = 0.7152f, b = 0.0722f;
        var s = 1 + (edit.Saturation / 100f);
        var c = edit.Contrast >= 0 ? 1 + (edit.Contrast / 100f) : 1 + (edit.Contrast / 160f);
        var add = (edit.Brightness / 100f * 0.35f) + ((1 - c) / 2);
        var warm = edit.Warmth / 100f * 0.12f;
        float Of(float weight, bool same) => c * (((1 - s) * weight) + (same ? s : 0));
        return
        [
            Of(r, true), Of(g, false), Of(b, false), 0, add + warm,
            Of(r, false), Of(g, true), Of(b, false), 0, add,
            Of(r, false), Of(g, false), Of(b, true), 0, add - warm,
            0, 0, 0, 1, 0,
        ];
    }

    /// <summary>編集したあとの絵を、元と同じ形式のファイルの中身にする。撮影の情報・文字の記録（AI の作り方など）も写す。</summary>
    public static byte[] Encode(EditSource source, PictureEdit edit)
    {
        using var picture = Render(source.Bitmap, edit);
        using var pixels = picture.PeekPixels();
        switch (source.Format)
        {
            case SKEncodedImageFormat.Jpeg:
            {
                using var data = pixels.Encode(new SKJpegEncoderOptions(JpegQuality, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore)) ?? throw new IOException("画像を書き出せませんでした");
                return WithExif(data.ToArray(), JpegExif(source.Bytes) is { } exif ? ExifCopy.ForEdited(exif, picture.Width, picture.Height) : null);
            }
            case SKEncodedImageFormat.Webp:
            {
                var chunks = WebpChunks(source.Bytes);
                var lossless = chunks.Any(c => c.Type == "VP8L");
                using var data = pixels.Encode(new SKWebpEncoderOptions(lossless ? SKWebpEncoderCompression.Lossless : SKWebpEncoderCompression.Lossy, lossless ? 75 : JpegQuality)) ?? throw new IOException("画像を書き出せませんでした");
                return WithWebpRecords(data.ToArray(), chunks, picture);
            }
            default:
            {
                // 圧縮の強さ 6 では、2400 万画素の写真に 13 秒かかった。4 なら 3 秒で、容量は 5% ほど増えるだけ
                using var data = pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 4)) ?? throw new IOException("画像を書き出せませんでした");
                return WithPngRecords(data.ToArray(), source.Bytes, picture);
            }
        }
    }

    // ---- 撮影の情報・文字の記録 ----

    private static ReadOnlySpan<byte> ExifMark => "Exif\0\0"u8;

    private static byte[]? JpegExif(byte[] jpeg)
    {
        for (var at = 2; at + 4 <= jpeg.Length && jpeg[at] == 0xFF && jpeg[at + 1] != 0xDA;)
        {
            var length = BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(at + 2));
            if (length < 2 || at + 2 + length > jpeg.Length)
                break;
            var body = jpeg.AsSpan(at + 4, length - 2);
            if (jpeg[at + 1] == 0xE1 && body.StartsWith(ExifMark))
                return body[ExifMark.Length..].ToArray();
            at += 2 + length;
        }
        return null;
    }

    private static byte[] WithExif(byte[] jpeg, byte[]? exif)
    {
        if (exif is null || exif.Length > 65_000)
            return jpeg;
        var at = 2;
        if (jpeg.Length > 6 && jpeg[2] == 0xFF && jpeg[3] == 0xE0) // JFIF の印が先
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(jpeg.AsSpan(4));
        using var all = new MemoryStream(jpeg.Length + exif.Length + 10);
        all.Write(jpeg, 0, at);
        all.Write([0xFF, 0xE1]);
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(2 + ExifMark.Length + exif.Length));
        all.Write(length);
        all.Write(ExifMark);
        all.Write(exif);
        all.Write(jpeg, at, jpeg.Length - at);
        return all.ToArray();
    }

    private static ReadOnlySpan<byte> PngMark => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    private static List<(string Type, byte[] Content)> PngChunks(byte[] bytes)
    {
        var chunks = new List<(string, byte[])>();
        if (!bytes.AsSpan().StartsWith(PngMark))
            return chunks;
        for (var at = PngMark.Length; at + 12 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            if (length < 0 || length > bytes.Length - at - 12)
                break;
            var type = Encoding.ASCII.GetString(bytes, at + 4, 4);
            chunks.Add((type, type == "IDAT" ? [] : bytes.AsSpan(at + 8, length).ToArray())); // 絵の中身は写さない
            at += length + 12;
        }
        return chunks;
    }

    private static byte[] WithPngRecords(byte[] png, byte[] source, SKBitmap picture)
    {
        List<(string Type, byte[] Content)> records = [];
        foreach (var (type, content) in PngChunks(source))
            if (type is "tEXt" or "iTXt" or "zTXt")
            {
                if (!IsPhotoRecord(content))
                    records.Add((type, content));
            }
            else if (type == "eXIf" && ExifCopy.ForEdited(content, picture.Width, picture.Height) is { } exif)
                records.Add((type, exif));
        if (records.Count == 0)
            return png;
        const int head = 8 + 25; // 印と IHDR のすぐ後ろ
        using var all = new MemoryStream(png.Length + records.Sum(r => r.Content.Length + 12));
        all.Write(png, 0, head);
        Span<byte> number = stackalloc byte[4];
        foreach (var (type, content) in records)
        {
            byte[] body = [.. Encoding.ASCII.GetBytes(type), .. content];
            BinaryPrimitives.WriteInt32BigEndian(number, content.Length);
            all.Write(number);
            all.Write(body);
            BinaryPrimitives.WriteUInt32BigEndian(number, Crc32(body));
            all.Write(number);
        }
        all.Write(png, head, png.Length - head);
        return all.ToArray();
    }

    /// <summary>写真の管理ソフトが文字の形で入れた記録（XMP など）。向きや小さい見本が入っていることがあるので、写さない。</summary>
    private static bool IsPhotoRecord(byte[] text) =>
        text.AsSpan().StartsWith("XML:com.adobe.xmp"u8) || text.AsSpan().StartsWith("Raw profile type"u8);

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = uint.MaxValue;
        foreach (var one in bytes)
        {
            crc ^= one;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    private static List<(string Type, byte[] Content)> WebpChunks(byte[] bytes)
    {
        var chunks = new List<(string, byte[])>();
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8))
            return chunks;
        for (var at = 12; at + 8 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(at + 4));
            if (length < 0 || length > bytes.Length - at - 8)
                break;
            chunks.Add((Encoding.ASCII.GetString(bytes, at, 4), bytes.AsSpan(at + 8, length).ToArray()));
            at += 8 + length + (length & 1);
        }
        return chunks;
    }

    private static byte[] WithWebpRecords(byte[] webp, List<(string Type, byte[] Content)> source, SKBitmap picture)
    {
        List<(string Type, byte[] Content)> records = [];
        foreach (var (type, content) in source)
            if (type == "EXIF" && ExifCopy.ForEdited(content.AsSpan().StartsWith(ExifMark) ? content[ExifMark.Length..] : content, picture.Width, picture.Height) is { } exif)
                records.Add((type, exif));
            else if (type == "XMP " && content.AsSpan().IndexOf("Orientation"u8) < 0 && content.AsSpan().IndexOf("Thumbnails"u8) < 0)
                records.Add((type, content)); // 「容量を減らす」が、AI の作り方をここに入れている
        if (records.Count == 0)
            return webp;
        var made = WebpChunks(webp);
        var head = new byte[10];
        head[0] = (byte)((made.Any(c => c.Type == "ICCP") ? 0x20 : 0) | (picture.AlphaType != SKAlphaType.Opaque ? 0x10 : 0)
            | (records.Any(r => r.Type == "EXIF") ? 0x08 : 0) | (records.Any(r => r.Type == "XMP ") ? 0x04 : 0));
        var (w, h) = (picture.Width - 1, picture.Height - 1);
        (head[4], head[5], head[6]) = ((byte)w, (byte)(w >> 8), (byte)(w >> 16));
        (head[7], head[8], head[9]) = ((byte)h, (byte)(h >> 8), (byte)(h >> 16));
        using var all = new MemoryStream();
        all.Write("RIFF\0\0\0\0WEBP"u8);
        Span<byte> size = stackalloc byte[4];
        foreach (var (type, content) in made.Where(c => c.Type is not ("VP8X" or "EXIF" or "XMP ")).Prepend(("VP8X", head)).Concat(records.OrderBy(r => r.Type, StringComparer.Ordinal)))
        {
            all.Write(Encoding.ASCII.GetBytes(type));
            BinaryPrimitives.WriteInt32LittleEndian(size, content.Length);
            all.Write(size);
            all.Write(content);
            if ((content.Length & 1) != 0)
                all.WriteByte(0);
        }
        var result = all.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(result.AsSpan(4), result.Length - 8);
        return result;
    }
}
