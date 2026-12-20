using System.Buffers.Binary;
using System.IO;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>PNG・BMP を、絵がまったく変わらない WebP にする（docs/design/features/shrink.md）。元は読むだけ。</summary>
public static class PictureShrinker
{
    private const int WebpLongest = 16383;
    private static ReadOnlySpan<byte> PngMark => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>変換して、1 点ずつ元と比べる。できたファイルは output に .webp を付けた名前。</summary>
    public static ShrinkResult Convert(string source, string output)
    {
        var bytes = File.ReadAllBytes(source);
        if (Refuse(bytes) is { } refused)
            return new(null, 0, refused);
        using var bitmap = Decode(bytes);
        if (bitmap is null)
            return new(null, 0, "画像として読めません");
        if (Math.Max(bitmap.Width, bitmap.Height) > WebpLongest)
            return new(null, 0, $"WebP にできる大きさ（{WebpLongest:N0}）を超えています");
        using var pixmap = bitmap.PeekPixels();
        using var data = pixmap.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75));
        if (data is null)
            return new(null, 0, "変換できませんでした");
        var records = PictureRecords.ForWebp(Chunks(bytes).Select(c => (c.Type, bytes.AsSpan(c.Start, c.Length).ToArray())));
        var webp = Pack(data.ToArray(), Profile(bytes), records, bitmap.Width, bitmap.Height, bitmap.AlphaType != SKAlphaType.Opaque);
        using (var after = Decode(webp))
            if (after is null || !SamePixels(bitmap, after))
                return new(null, 0, "変換したものが元と同じ絵になりませんでした");
        if (!PictureRecords.SameTexts(bytes, webp))
            return new(null, 0, "画像の中の文字の記録を、そのまま移せませんでした");
        if (webp.Length >= bytes.Length)
            return new(null, 0, "変換しても小さくなりませんでした");
        var path = output + ".webp";
        File.WriteAllBytes(path, webp);
        return new(path, webp.Length, null);
    }

    private static SKBitmap? Decode(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            return null;
        // 色の決まり（プロファイル）で値を変えずに、入っている値のまま読む
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, codec.Info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
        var bitmap = new SKBitmap(info);
        if (codec.GetPixels(info, bitmap.GetPixels()) == SKCodecResult.Success)
            return bitmap;
        bitmap.Dispose();
        return null;
    }

    /// <summary>まったく透明な点は、見えない色の違いを見ない。</summary>
    private static bool SamePixels(SKBitmap a, SKBitmap b)
    {
        if ((a.Width, a.Height) != (b.Width, b.Height))
            return false;
        var x = a.GetPixelSpan();
        var y = b.GetPixelSpan();
        if (x.SequenceEqual(y))
            return true;
        for (var i = 0; i < x.Length; i += 4)
            if (!x.Slice(i, 4).SequenceEqual(y.Slice(i, 4)) && (x[i + 3] != 0 || y[i + 3] != 0))
                return false;
        return true;
    }

    /// <summary>WebP にすると失うものがある PNG は変換しない（文字の記録と撮影の情報は、WebP に移す）。</summary>
    private static string? Refuse(byte[] bytes)
    {
        foreach (var (type, start, length) in Chunks(bytes))
            switch (type)
            {
                case "IHDR" when length >= 9 && bytes[start + 8] > 8:
                    return "16 ビットの画像は、色の細かさが減るので変換しません";
                case "acTL":
                    return "動く PNG は変換しません";
                case "eXIf" when PictureRecords.ExifProblem(bytes.AsSpan(start, length)) is { } problem:
                    return problem;
            }
        return null;
    }

    /// <summary>PNG に入っている色のプロファイル（ICC）。</summary>
    private static byte[]? Profile(byte[] bytes)
    {
        foreach (var (type, start, length) in Chunks(bytes))
            if (type == "iCCP" && Array.IndexOf(bytes, (byte)0, start, length) is >= 0 and var name && name + 2 < start + length)
            {
                using var packed = new System.IO.Compression.ZLibStream(new MemoryStream(bytes, name + 2, start + length - name - 2), System.IO.Compression.CompressionMode.Decompress);
                using var profile = new MemoryStream();
                packed.CopyTo(profile);
                return profile.ToArray();
            }
        return null;
    }

    private static List<(string Type, int Start, int Length)> Chunks(byte[] bytes)
    {
        var chunks = new List<(string, int, int)>();
        if (!bytes.AsSpan().StartsWith(PngMark))
            return chunks;
        for (var at = PngMark.Length; at + 12 <= bytes.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(at));
            if (length < 0 || length > bytes.Length - at - 12)
                break;
            chunks.Add((System.Text.Encoding.ASCII.GetString(bytes, at + 4, 4), at + 8, length));
            at += length + 12;
        }
        return chunks;
    }

    /// <summary>WebP に色のプロファイルと記録を入れる（Skia の書き出しが入れたものは使わず、元のものをそのまま入れる）。</summary>
    private static byte[] Pack(byte[] webp, byte[]? profile, IReadOnlyList<(string Name, byte[] Content)> records, int width, int height, bool alpha)
    {
        // RIFF の中から、絵の塊（VP8L）だけを取り出す
        var picture = ReadOnlyMemory<byte>.Empty;
        for (var at = 12; at + 8 <= webp.Length;)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(webp.AsSpan(at + 4));
            if (webp.AsSpan(at, 4).SequenceEqual("VP8L"u8))
                picture = webp.AsMemory(at + 8, length);
            at += 8 + length + (length & 1);
        }
        using var body = new MemoryStream();
        void Chunk(ReadOnlySpan<byte> name, ReadOnlySpan<byte> content)
        {
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(size, content.Length);
            body.Write(name);
            body.Write(size);
            body.Write(content);
            if ((content.Length & 1) != 0)
                body.WriteByte(0);
        }
        if (profile is not null || records.Count > 0)
        {
            var head = new byte[10];
            head[0] = (byte)((profile is null ? 0 : 0x20) | (alpha ? 0x10 : 0) | (records.Any(r => r.Name == "EXIF") ? 0x08 : 0) | (records.Any(r => r.Name == "XMP ") ? 0x04 : 0));
            (head[4], head[5], head[6]) = ((byte)(width - 1), (byte)((width - 1) >> 8), (byte)((width - 1) >> 16));
            (head[7], head[8], head[9]) = ((byte)(height - 1), (byte)((height - 1) >> 8), (byte)((height - 1) >> 16));
            Chunk("VP8X"u8, head);
            if (profile is not null)
                Chunk("ICCP"u8, profile);
        }
        Chunk("VP8L"u8, picture.Span);
        foreach (var (name, content) in records)
            Chunk(System.Text.Encoding.ASCII.GetBytes(name), content);
        var all = new byte[12 + body.Length];
        "RIFF"u8.CopyTo(all);
        BinaryPrimitives.WriteInt32LittleEndian(all.AsSpan(4), (int)(4 + body.Length));
        "WEBP"u8.CopyTo(all.AsSpan(8));
        body.ToArray().CopyTo(all, 12);
        return all;
    }
}
