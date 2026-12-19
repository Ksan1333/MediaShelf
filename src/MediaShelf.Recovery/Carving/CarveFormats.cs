using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace MediaShelf.Recovery.Carving;

/// <summary>たどれた長さ。IsWhole は、終わりまで形が合ったか。</summary>
internal readonly record struct Measured(long Length, string Extension, bool IsWhole);

/// <summary>ファイルの種類ごとの、先頭の形と終わりの決め方。どれも続けて置かれている前提（途中で分かれたものは、途中までになる）。</summary>
internal static class CarveFormats
{
    public const int HeadSize = 16;
    private const long Mb = 1L << 20;
    private const long MaxJpeg = 50 * Mb, MaxPng = 200 * Mb, MaxGif = 200 * Mb, MaxPdf = 500 * Mb, MaxGap = 512 * Mb;

    /// <summary>形が合わなければ null。途中で終わったもののうち、役に立たないもの（絵の中身がないなど）も null。</summary>
    public static Measured? Measure(CarveWindow w, long at, ReadOnlySpan<byte> head)
    {
        if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
            return Jpeg(w, at);
        if (head[0] == 0x89 && head[1..8].SequenceEqual("PNG\r\n\u001A\n"u8))
            return Png(w, at);
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            return Gif(w, at);
        if (head.StartsWith("RIFF"u8))
            return Riff(w, at);
        if (head[4..8].SequenceEqual("ftyp"u8))
            return Mp4(w, at);
        if (head[0] == 0x1A && head[1] == 0x45 && head[2] == 0xDF && head[3] == 0xA3)
            return Matroska(w, at);
        if (head.StartsWith(ZipEntry))
            return Zip(w, at);
        if (head.StartsWith("%PDF-"u8))
            return Pdf(w, at);
        return null;
    }

    // ---- 画像 ----

    private static Measured? Jpeg(CarveWindow w, long at)
    {
        var p = at + 2;
        var limit = Math.Min(w.Length, at + MaxJpeg);
        bool frame = false, scan = false;
        while (p + 4 <= limit)
        {
            var m = w.Peek(p, 4);
            var code = m[1];
            if (m[0] != 0xFF)
                return Cut(p);
            if (code == 0xFF)
            {
                p++; // 詰め物
                continue;
            }
            if (code == 0xD9)
                return frame && scan ? new(p + 2 - at, "jpg", true) : null;
            var length = BinaryPrimitives.ReadUInt16BigEndian(m[2..]);
            if (code is < 0xC0 or 0xC8 or (>= 0xD0 and <= 0xD8) or (>= 0xF0 and < 0xFE) || length < 2)
                return Cut(p);
            frame |= code is >= 0xC0 and <= 0xCF and not (0xC4 or 0xCC);
            p += 2 + length;
            if (code != 0xDA)
                continue;
            if (!frame)
                return null;
            scan = true;
            if ((p = EndOfScan(w, p, limit)) < 0)
                return Cut(limit);
        }
        return Cut(Math.Min(p, limit));

        Measured? Cut(long end) => frame && scan ? new(end - at, "jpg", false) : null;
    }

    /// <summary>絵の中身の終わり：次の区切り（FF のあとが 00・D0〜D7 でないもの）の場所。なければ -1。</summary>
    private static long EndOfScan(CarveWindow w, long p, long limit)
    {
        while (p + 2 <= limit)
        {
            var rest = w.Rest(p);
            var i = rest.IndexOf((byte)0xFF);
            if (i < 0)
            {
                p += rest.Length;
                continue;
            }
            p += i;
            var pair = w.Peek(p, 2);
            if (pair.Length < 2)
                return -1;
            if (pair[1] is not (0 or (>= 0xD0 and <= 0xD7)))
                return p;
            p += 2;
        }
        return -1;
    }

    private static Measured? Png(CarveWindow w, long at)
    {
        var p = at + 8;
        var limit = Math.Min(w.Length, at + MaxPng);
        var data = false;
        for (var first = true; p + 12 <= limit; first = false)
        {
            var h = w.Peek(p, 8);
            var length = BinaryPrimitives.ReadUInt32BigEndian(h);
            var type = Encoding.ASCII.GetString(h[4..8]);
            if (first && type != "IHDR" || !type.All(char.IsAsciiLetter) || p + 12 + length > limit)
                return Cut();
            // 確かめの数（CRC）が合うところまでを、壊れていないとする
            var crc = uint.MaxValue;
            for (long done = p + 4, end = p + 8 + length; done < end;)
            {
                var part = w.Peek(done, (int)Math.Min(end - done, 1 << 16));
                crc = Crc(crc, part);
                done += part.Length;
            }
            if (~crc != BinaryPrimitives.ReadUInt32BigEndian(w.Peek(p + 8 + length, 4)))
                return Cut();
            p += 12 + length;
            data |= type == "IDAT";
            if (type == "IEND")
                return data ? new(p - at, "png", true) : null;
        }
        return Cut();

        Measured? Cut() => data ? new(p - at, "png", false) : null;
    }

    private static Measured? Gif(CarveWindow w, long at)
    {
        var h = w.Peek(at, 13);
        if (h.Length < 13)
            return null;
        var p = at + 13 + Table(h[10]);
        var limit = Math.Min(w.Length, at + MaxGif);
        var images = 0;
        while (p < limit)
        {
            var kind = w.Peek(p, 1)[0];
            if (kind == 0x3B)
                return images > 0 ? new(p + 1 - at, "gif", true) : null;
            if (kind == 0x21)
            {
                p += 2;
            }
            else if (kind == 0x2C && w.Peek(p, 10) is { Length: 10 } image)
            {
                p += 11 + Table(image[9]); // 最後の 1 バイトは、縮め方の大きさ
                images++;
            }
            else
            {
                return images > 0 ? new(p - at, "gif", false) : null;
            }
            for (byte size = 1; size != 0 && p < limit; p += 1 + size)
                size = w.Peek(p, 1)[0];
        }
        return images > 0 ? new(Math.Min(p, limit) - at, "gif", false) : null;

        static int Table(byte flags) => (flags & 0x80) != 0 ? 3 << ((flags & 7) + 1) : 0;
    }

    // ---- 動画・音声 ----

    private static Measured? Riff(CarveWindow w, long at)
    {
        var h = w.Peek(at, 16);
        var extension = Encoding.ASCII.GetString(h[8..12]) switch { "WEBP" => "webp", "AVI " => "avi", "WAVE" => "wav", _ => null };
        if (extension is null || h[12..16].IndexOfAnyExceptInRange((byte)0x20, (byte)0x7E) >= 0)
            return null;
        var length = BinaryPrimitives.ReadUInt32LittleEndian(h[4..]) + 8L;
        if (length <= 16)
            return null;
        // 1 GB を超える AVI は、続きが別のまとまり（AVIX）で並ぶ
        while (extension == "avi" && w.Peek(at + length, 12) is { Length: 12 } next && next.StartsWith("RIFF"u8) && next[8..].SequenceEqual("AVIX"u8))
            length += BinaryPrimitives.ReadUInt32LittleEndian(next[4..]) + 8L;
        return at + length <= w.Length ? new(length, extension, true) : new(w.Length - at, extension, false);
    }

    private static readonly HashSet<string> Boxes = new(StringComparer.Ordinal)
    {
        "ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "meta", "moof", "mfra", "sidx", "styp", "udta", "pdin", "pnot", "ssix", "emsg", "prft", "idat",
    };

    private static Measured? Mp4(CarveWindow w, long at)
    {
        var p = at;
        var extension = "mp4";
        bool index = false, data = false, picture = false;
        while (w.Peek(p, 16) is { Length: 16 } h)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(h);
            var type = Encoding.ASCII.GetString(h[4..8]);
            var header = 8;
            if (size == 1)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(h[8..]);
                header = 16;
            }
            if (size < header || !Boxes.Contains(type))
                break;
            if (p == at)
            {
                if (size > 4096)
                    return null;
                var brand = Encoding.ASCII.GetString(h[8..12]);
                extension = brand switch
                {
                    "qt  " => "mov", "M4A " or "M4B " => "m4a", "heic" or "heix" or "mif1" or "msf1" or "hevc" => "heic", "avif" or "avis" => "avif",
                    _ => brand.StartsWith("3g", StringComparison.Ordinal) ? "3gp" : "mp4",
                };
                picture = extension is "heic" or "avif";
            }
            index |= type == "moov" || picture && type == "meta";
            data |= type is "mdat" or "moof";
            if (size > w.Length - p)
                return index && data ? new(w.Length - at, extension, false) : null;
            p += size;
        }
        // 目次（moov）がなければ再生できないので、出さない
        return index && data ? new(p - at, extension, true) : null;
    }

    private static Measured? Matroska(CarveWindow w, long at)
    {
        if (Element(w, at) is not { Size: >= 0 and <= 4096 } header)
            return null;
        var text = w.Peek(header.Body, (int)header.Size);
        var extension = text.IndexOf("webm"u8) >= 0 ? "webm" : text.IndexOf("matroska"u8) >= 0 ? "mkv" : null;
        if (extension is null || Element(w, header.Body + header.Size) is not { Id: 0x18538067 } segment)
            return null;
        if (segment.Size >= 0)
            return segment.Body + segment.Size <= w.Length ? new(segment.Body + segment.Size - at, extension, true) : new(w.Length - at, extension, false);
        // 大きさを書かずに録ったもの：中の区切りを順にたどる
        var p = segment.Body;
        var clusters = 0;
        while (Element(w, p) is { } child && child.Id is 0x114D9B74 or 0x1549A966 or 0x1654AE6B or 0x1F43B675 or 0x1C53BB6B or 0x1254C367 or 0x1941A469 or 0x1043A770 or 0xEC or 0xBF)
        {
            if (child.Size < 0 || child.Body + child.Size > w.Length)
                return clusters > 0 ? new(p - at, extension, false) : null;
            clusters += child.Id == 0x1F43B675 ? 1 : 0;
            p = child.Body + child.Size;
        }
        return clusters > 0 ? new(p - at, extension, true) : null;
    }

    /// <summary>EBML の 1 つの区切り。Size が -1 なら、大きさが書かれていない。</summary>
    private static (ulong Id, long Body, long Size)? Element(CarveWindow w, long at)
    {
        var h = w.Peek(at, 12);
        if (h.Length < 12 || h[0] < 0x10)
            return null;
        var idSize = BitOperations.LeadingZeroCount((uint)h[0]) - 23;
        ulong id = 0;
        foreach (var part in h[..idSize])
            id = (id << 8) | part;
        var b = h[idSize..];
        if (b[0] == 0)
            return null;
        var sizeLength = BitOperations.LeadingZeroCount((uint)b[0]) - 23;
        var mask = 0xFF >> sizeLength;
        long size = b[0] & mask;
        var unknown = size == mask;
        foreach (var part in b[1..sizeLength])
        {
            size = (size << 8) | part;
            unknown &= part == 0xFF;
        }
        return (id, at + idSize + sizeLength, unknown ? -1 : size);
    }

    // ---- 書庫・文書 ----

    private static ReadOnlySpan<byte> ZipEntry => [(byte)'P', (byte)'K', 3, 4];
    private static ReadOnlySpan<byte> ZipDirectory => [(byte)'P', (byte)'K', 1, 2];
    private static ReadOnlySpan<byte> ZipEnd => [(byte)'P', (byte)'K', 5, 6];
    private static ReadOnlySpan<byte> ZipSizes => [(byte)'P', (byte)'K', 7, 8];

    private static Measured? Zip(CarveWindow w, long at)
    {
        var p = at;
        var names = new List<string>();
        while (w.Peek(p, 30) is { Length: 30 } h && h.StartsWith(ZipEntry))
        {
            var sizesFollow = (BinaryPrimitives.ReadUInt16LittleEndian(h[6..]) & 8) != 0;
            long packed = BinaryPrimitives.ReadUInt32LittleEndian(h[18..]);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(h[26..]), extraLength = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
            var body = p + 30 + nameLength + extraLength;
            var more = w.Peek(p + 30, nameLength + extraLength);
            if (nameLength is 0 or > 4096 || more.Length < nameLength + extraLength)
                return Cut();
            var name = Encoding.Latin1.GetString(more[..nameLength]);
            if (packed == uint.MaxValue)
                packed = Zip64Packed(more[nameLength..]);
            if (sizesFollow && packed == 0)
            {
                // 大きさが後ろに書いてあるもの：その印を探す
                if (w.Find(body, body + MaxGap, ZipSizes) is var mark && mark < 0)
                    return Cut();
                p = AfterSizes(w, mark);
            }
            else
            {
                if (packed < 0 || body + packed > w.Length)
                    return Cut();
                p = body + packed;
                if (sizesFollow && w.Peek(p, 4).SequenceEqual(ZipSizes))
                    p = AfterSizes(w, p);
            }
            names.Add(name);
        }
        if (names.Count == 0 || !w.Peek(p, 4).SequenceEqual(ZipDirectory))
            return Cut();
        // 「目次の終わり」にある目次の場所が、今たどってきた場所と合うことを確かめる
        var end = w.Find(p, p + (64 * Mb), ZipEnd);
        if (end < 0 || w.Peek(end, 22) is not { Length: 22 } e)
            return Cut();
        var directoryAt = BinaryPrimitives.ReadUInt32LittleEndian(e[16..]);
        if (directoryAt != uint.MaxValue && directoryAt != p - at)
            return Cut();
        return new(end + 22 + BinaryPrimitives.ReadUInt16LittleEndian(e[20..]) - at, ZipExtension(names), true);

        Measured? Cut() => names.Count > 1 ? new(p - at, "zip", false) : null;
    }

    /// <summary>「後ろに書いた大きさ」の次（4 GB を超えるものは、大きさが 8 バイトずつ）。</summary>
    private static long AfterSizes(CarveWindow w, long at) => at + (w.Peek(at + 16, 2).SequenceEqual("PK"u8) ? 16 : 24);

    private static long Zip64Packed(ReadOnlySpan<byte> extra)
    {
        while (extra.Length >= 4)
        {
            int id = BinaryPrimitives.ReadUInt16LittleEndian(extra), size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (size > extra.Length - 4)
                break;
            if (id == 1 && size >= 16)
                return BinaryPrimitives.ReadInt64LittleEndian(extra[12..]);
            extra = extra[(4 + size)..];
        }
        return -1;
    }

    private static string ZipExtension(List<string> names)
    {
        return names[0] == "mimetype" && Any("META-INF/container") ? "epub"
            : !names.Contains("[Content_Types].xml") ? "zip"
            : Any("word/") ? "docx" : Any("xl/") ? "xlsx" : Any("ppt/") ? "pptx" : "zip";

        bool Any(string start) => names.Exists(n => n.StartsWith(start, StringComparison.Ordinal));
    }

    private static Measured? Pdf(CarveWindow w, long at)
    {
        var limit = Math.Min(w.Length, at + MaxPdf);
        long end = -1;
        for (var p = at; w.Find(p, limit, "%%EOF"u8) is >= 0 and var mark; p = mark + 5)
        {
            // 終わりの印の前には、目次の場所（startxref）が書いてある。Web 用に並べ替えた PDF は前のほうにも印があり、そこの目次の場所は 0
            var from = Math.Max(at, mark - 64);
            var before = Encoding.Latin1.GetString(w.Peek(from, (int)(mark - from)));
            var start = before.LastIndexOf("startxref", StringComparison.Ordinal);
            if (start < 0)
                break;
            var tail = w.Peek(mark + 5, 2);
            end = mark + 5 + (tail.StartsWith("\r\n"u8) ? 2 : tail.Length > 0 && tail[0] is (byte)'\r' or (byte)'\n' ? 1 : 0);
            if (before[(start + 9)..].Trim() != "0" && !ContinuesWithObject(w, end))
                break; // 書き足し（同じファイルの続き）でなければ、ここが終わり
        }
        return end < 0 ? null : new(end - at, "pdf", true);
    }

    /// <summary>PDF の書き足しの始まり（「12 0 obj」か「xref」）が続いているか。</summary>
    private static bool ContinuesWithObject(CarveWindow w, long at)
    {
        var text = Encoding.Latin1.GetString(w.Peek(at, 48)).TrimStart();
        return text.StartsWith("xref", StringComparison.Ordinal) || text.Length > 0 && char.IsAsciiDigit(text[0]) && text.Contains(" obj", StringComparison.Ordinal);
    }

    private static readonly uint[] CrcTable = [.. Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var i = 0; i < 8; i++)
            c = (c >> 1) ^ (0xEDB88320u & (uint)-(int)(c & 1));
        return c;
    })];

    private static uint Crc(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
            crc = CrcTable[(byte)(crc ^ b)] ^ (crc >> 8);
        return crc;
    }
}
