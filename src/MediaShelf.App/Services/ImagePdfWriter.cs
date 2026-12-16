using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>
/// 画像を 1 枚 1 ページの PDF に書く（2026-12-16）。1 枚ずつ書くので、ページが多くてもメモリに溜めない。
/// JPEG と、透明のない PNG は、中身をそのまま入れる（画質は変わらない）。ほかは開いてから入れ直す:
/// 劣化のない形式（PNG・GIF・BMP・劣化なしの WebP）は PNG として、劣化のある WebP は JPEG として。透明なところは白にする。
/// </summary>
internal sealed class ImagePdfWriter(Stream output) : IDisposable
{
    /// <summary>
    /// WebP を JPEG にするときの品質。実際の漫画 28 ページで測り（2026-12-16）、元との差が見分けにくく（PSNR 41 dB）、容量が約 2 倍で済む値にした
    /// （92 は 2.4 倍・44 dB、85 は 1.9 倍・40 dB）。
    /// </summary>
    public const int JpegQuality = 88;

    /// <summary>1 ページの辺の上限（PDF の決まり。14,400 ポイント）。</summary>
    private const double MaxSide = 14_400;

    /// <summary>開いて入れ直す画像の大きさの上限（これを超えるものは PDF にしない）。</summary>
    private const long MaxPixels = 200_000_000;

    private const int Catalog = 1, Tree = 2, Info = 3;

    private readonly List<long> _offsets = [0, 0, 0, 0]; // 番号 → 位置（0 番は使わない。1〜3 は最後に書く）
    private readonly List<int> _pages = [];
    private long _position;

    public int Pages => _pages.Count;

    /// <summary>1 ページ足す。動く画像・読めない画像なら、何も書かずに false。</summary>
    public bool TryAdd(byte[] file)
    {
        if (PageImage.Read(file) is not { } image)
            return false;
        if (_position == 0)
            Write("%PDF-1.7\n%âãÏÓ\n");

        int? profile = null;
        if (image.Profile is { } icc)
        {
            profile = Begin();
            Write($"<</N {image.Channels}/Length {icc.Length}>>stream\n");
            Write(icc);
            Write("\nendstream\nendobj\n");
        }
        var picture = Begin();
        Write($"<</Type/XObject/Subtype/Image/Width {image.Width}/Height {image.Height}/BitsPerComponent {image.Bits}/ColorSpace ");
        Write(profile is { } p ? $"[/ICCBased {p} 0 R]" : image.ColorSpace);
        Write($"/Filter/{image.Filter}{image.FilterOptions}/Length {image.Data.Sum(d => (long)d.Length)}>>stream\n");
        foreach (var part in image.Data)
            Write(part);
        Write("\nendstream\nendobj\n");

        var turned = image.Origin >= SKEncodedOrigin.LeftTop; // 横倒しで入っている写真
        var (w, h) = turned ? (image.Height, image.Width) : (image.Width, image.Height);
        var scale = Math.Min(0.75, MaxSide / Math.Max(w, h)); // 96 DPI。長い縦読みのページは、上限に収まるように縮める
        var (width, height) = (Math.Max(1, w * scale), Math.Max(1, h * scale));
        var content = Encoding.ASCII.GetBytes($"q {Placement(image.Origin, width, height)} cm /I Do Q");
        var drawing = Begin();
        Write($"<</Length {content.Length}>>stream\n");
        Write(content);
        Write("\nendstream\nendobj\n");
        _pages.Add(Begin());
        Write($"<</Type/Page/Parent {Tree} 0 R/MediaBox[0 0 {N(width)} {N(height)}]/Resources<</XObject<</I {picture} 0 R>>>>/Contents {drawing} 0 R>>\nendobj\n");
        return true;
    }

    /// <summary>目録を書いて閉じる。1 ページもなければ呼ばない。</summary>
    public void Finish(string title)
    {
        if (_pages.Count == 0)
            throw new InvalidOperationException("PDF に入れるページがありません。");
        Begin(Catalog);
        Write($"<</Type/Catalog/Pages {Tree} 0 R>>\nendobj\n");
        Begin(Tree);
        Write($"<</Type/Pages/Count {_pages.Count}/Kids[{string.Join(' ', _pages.Select(p => $"{p} 0 R"))}]>>\nendobj\n");
        Begin(Info);
        Write($"<</Title<FEFF{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(title))}>/Producer(MediaShelf)>>\nendobj\n");
        var table = _position;
        Write($"xref\n0 {_offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in _offsets.Skip(1))
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<</Size {_offsets.Count}/Root {Catalog} 0 R/Info {Info} 0 R>>\nstartxref\n{table}\n%%EOF\n");
        output.Flush();
    }

    public void Dispose() => output.Dispose();

    private int Begin()
    {
        _offsets.Add(0);
        return Begin(_offsets.Count - 1);
    }

    private int Begin(int number)
    {
        _offsets[number] = _position;
        Write($"{number} 0 obj\n");
        return number;
    }

    private void Write(string text) => Write(Encoding.Latin1.GetBytes(text));

    private void Write(ReadOnlyMemory<byte> bytes)
    {
        output.Write(bytes.Span);
        _position += bytes.Length;
    }

    private static string N(double value) => value.ToString("0.####", CultureInfo.InvariantCulture);

    /// <summary>画像（1×1 の四角。左下が原点）をページいっぱいに置く行列。写真の向き（EXIF）のとおりに回す。</summary>
    private static string Placement(SKEncodedOrigin origin, double w, double h)
    {
        int[] m = origin switch
        {
            SKEncodedOrigin.TopRight => [-1, 0, 0, 1, 1, 0],
            SKEncodedOrigin.BottomRight => [-1, 0, 0, -1, 1, 1],
            SKEncodedOrigin.BottomLeft => [1, 0, 0, -1, 0, 1],
            SKEncodedOrigin.LeftTop => [0, -1, -1, 0, 1, 1],
            SKEncodedOrigin.RightTop => [0, -1, 1, 0, 0, 1],
            SKEncodedOrigin.RightBottom => [0, 1, 1, 0, 0, 0],
            SKEncodedOrigin.LeftBottom => [0, 1, -1, 0, 1, 0],
            _ => [1, 0, 0, 1, 0, 0],
        };
        return string.Join(' ', m.Select((v, i) => N(v * (i % 2 == 0 ? w : h))));
    }

    /// <summary>PDF に入れる形にした 1 枚。</summary>
    private sealed record PageImage(int Width, int Height, int Channels, int Bits, string ColorSpace, string Filter, string FilterOptions,
        IReadOnlyList<ReadOnlyMemory<byte>> Data, SKEncodedOrigin Origin, byte[]? Profile = null)
    {
        public static PageImage? Read(byte[] file)
        {
            using var data = SKData.CreateCopy(file);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.FrameCount > 1 || codec.Info.Width <= 0 || codec.Info.Height <= 0)
                return null;
            if (codec.EncodedFormat == SKEncodedImageFormat.Jpeg && OfJpeg(file, codec.EncodedOrigin) is { } jpeg)
                return jpeg;
            if (codec.EncodedFormat == SKEncodedImageFormat.Png)
            {
                if (HasChunk(file, "acTL"u8)) // 動く PNG
                    return null;
                if (codec.Info.ColorSpace is null or { IsSrgb: true } && OfPng(file, codec.EncodedOrigin) is { } png)
                    return png;
            }
            return Redrawn(codec, lossless: codec.EncodedFormat != SKEncodedImageFormat.Jpeg && !IsLossyWebp(file));
        }

        /// <summary>開いて、白い地に重ねて、入れ直す。最後まで読めなければ null（欠けたままのページにしない）。</summary>
        private static PageImage? Redrawn(SKCodec codec, bool lossless)
        {
            if ((long)codec.Info.Width * codec.Info.Height > MaxPixels)
                return null;
            using var srgb = SKColorSpace.CreateSrgb();
            using var read = new SKBitmap();
            if (!read.TryAllocPixels(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Bgra8888, SKAlphaType.Premul, srgb))
                || codec.GetPixels(read.Info, read.GetPixels()) != SKCodecResult.Success)
                return null;
            using var flat = new SKBitmap();
            if (!flat.TryAllocPixels(read.Info.WithAlphaType(SKAlphaType.Opaque)))
                return null;
            using (var canvas = new SKCanvas(flat))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawBitmap(read, 0, 0, SKSamplingOptions.Default);
            }
            using var pixels = flat.PeekPixels();
            using var encoded = lossless
                ? pixels.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.AllFilters, 6))
                : pixels.Encode(new SKJpegEncoderOptions(JpegQuality));
            if (encoded?.ToArray() is not { } bytes)
                return null;
            return lossless ? OfPng(bytes, codec.EncodedOrigin) : OfJpeg(bytes, codec.EncodedOrigin);
        }

        private static bool IsLossyWebp(ReadOnlySpan<byte> file)
        {
            if (file.Length < 16 || !file[..4].SequenceEqual("RIFF"u8) || !file[8..12].SequenceEqual("WEBP"u8))
                return false;
            for (long at = 12; at + 8 <= file.Length;)
            {
                var chunk = file[(int)at..];
                if (chunk[..4].SequenceEqual("VP8 "u8))
                    return true;
                at += 8 + ((BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]) + 1L) & ~1L);
            }
            return false;
        }

        /// <summary>そのまま入れられる JPEG（白黒・カラー。CMYK と、最後まで届いていないものは除く）。</summary>
        private static PageImage? OfJpeg(byte[] file, SKEncodedOrigin origin)
        {
            var parts = new SortedDictionary<int, byte[]>();
            for (var at = 2; at + 4 <= file.Length;)
            {
                if (file[at] != 0xFF)
                    return null;
                var marker = file[at + 1];
                if (marker == 0xFF) // 詰め物
                {
                    at++;
                    continue;
                }
                var length = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(at + 2));
                if (length < 2 || at + 2 + length > file.Length)
                    return null;
                var body = file.AsSpan(at + 4, length - 2);
                if (marker == 0xE2 && body.Length > 14 && body[..12].SequenceEqual("ICC_PROFILE\0"u8))
                    parts[body[12]] = body[14..].ToArray();
                else if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                {
                    if (marker > 0xC2 || body.Length < 6 || body[0] != 8 || body[5] is not (1 or 3)
                        || file.AsSpan(Math.Max(0, file.Length - 1024)).LastIndexOf((ReadOnlySpan<byte>)[0xFF, 0xD9]) < 0)
                        return null;
                    var channels = (int)body[5];
                    var profile = parts.Values.SelectMany(b => b).ToArray();
                    return new PageImage(BinaryPrimitives.ReadUInt16BigEndian(body[3..]), BinaryPrimitives.ReadUInt16BigEndian(body[1..]), channels, 8,
                        channels == 1 ? "/DeviceGray" : "/DeviceRGB", "DCTDecode", "", [file], origin, Fits(profile, channels) ? profile : null);
                }
                at += 2 + length;
            }
            return null;
        }

        private static bool Fits(ReadOnlySpan<byte> profile, int channels) =>
            profile.Length > 128 && profile[16..20].SequenceEqual(channels == 1 ? "GRAY"u8 : "RGB "u8);

        /// <summary>そのまま入れられる PNG（8 ビットまで・透明なし・インターレースなし）。PDF は PNG と同じ圧縮と予測を読める。</summary>
        private static PageImage? OfPng(byte[] file, SKEncodedOrigin origin)
        {
            int width = 0, height = 0, bits = 0, type = -1;
            string? palette = null;
            var data = new List<ReadOnlyMemory<byte>>();
            foreach (var (name, body) in Chunks(file))
            {
                var span = body.Span;
                switch (name)
                {
                    case "IHDR" when span.Length >= 13:
                        (width, height) = (BinaryPrimitives.ReadInt32BigEndian(span), BinaryPrimitives.ReadInt32BigEndian(span[4..]));
                        (bits, type) = (span[8], span[9]);
                        if (bits > 8 || type is not (0 or 2 or 3) || span[12] != 0)
                            return null;
                        break;
                    case "PLTE":
                        palette = $"[/Indexed/DeviceRGB {span.Length / 3 - 1}<{Convert.ToHexString(span)}>]";
                        break;
                    case "tRNS":
                        return null;
                    case "IDAT":
                        data.Add(body);
                        break;
                    case "IEND" when data.Count > 0 && type >= 0 && (type != 3 || palette is not null):
                        var channels = type == 2 ? 3 : 1;
                        return new PageImage(width, height, channels, bits, type switch { 0 => "/DeviceGray", 2 => "/DeviceRGB", _ => palette! }, "FlateDecode",
                            $"/DecodeParms<</Predictor 15/Colors {channels}/BitsPerComponent {bits}/Columns {width}>>", data, origin);
                }
            }
            return null; // IEND がない＝最後まで届いていない
        }

        private static bool HasChunk(byte[] file, ReadOnlySpan<byte> name)
        {
            var wanted = Encoding.ASCII.GetString(name);
            return Chunks(file).TakeWhile(c => c.Name != "IDAT").Any(c => c.Name == wanted);
        }

        private static IEnumerable<(string Name, ReadOnlyMemory<byte> Body)> Chunks(byte[] file)
        {
            for (long at = 8; at + 12 <= file.Length;)
            {
                var length = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)at));
                if (at + 12 + length > file.Length)
                    yield break;
                yield return (Encoding.ASCII.GetString(file, (int)at + 4, 4), file.AsMemory((int)at + 8, (int)length));
                at += 12 + length;
            }
        }
    }
}
