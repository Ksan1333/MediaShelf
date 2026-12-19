using System.Buffers.Binary;
using MediaShelf.Core.Model;

namespace MediaShelf.Reading;

/// <summary>
/// 動画の長さと書庫のページ数を、ファイルの見出しの部分だけを読んで調べる（2026-12-16。ダウンロードの画面の絵の右下に出す）。
/// 再生の部品（libmpv）は使わない。分からなければ null（読めない形式・壊れたファイル・つながっていないドライブ）。元のファイルは変えない。
/// </summary>
public static class MediaLength
{
    /// <summary>これより長い値は、壊れた見出しとみなす。</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromDays(7);

    /// <summary>1 つの階層で見る箱の数の上限（壊れたファイルで回り続けない）。</summary>
    private const int MaxBoxes = 4096;

    /// <summary>動画・音声の長さ（MP4・MOV・M4A と、MKV・WebM）。</summary>
    public static TimeSpan? OfVideo(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            return OfVideo(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>動画・音声の長さ（途中へ飛べるストリーム）。</summary>
    public static TimeSpan? OfVideo(Stream file)
    {
        Span<byte> head = stackalloc byte[12];
        if (!TryRead(file, 0, head))
            return null;
        var seconds = BinaryPrimitives.ReadUInt32BigEndian(head) == EbmlHeader ? Matroska(file)
            : Name(head[4..8]) is "ftyp" or "moov" or "mdat" or "free" or "skip" or "wide" ? Mp4(file)
            : null;
        return seconds is > 0 and var s && s < Longest.TotalSeconds ? TimeSpan.FromSeconds(s) : null;
    }

    /// <summary>書庫（ZIP・CBZ・RAR・7z）の中の画像の数と、PDF のページの数。画像がなければ null。</summary>
    public static int? PagesOf(string path)
    {
        try
        {
            if (FileClassifier.Classify(path) == FileCategory.Pdf)
            {
                using var pdf = PdfPageSource.Open(path);
                return pdf.Pages.Count;
            }
            using var reader = ArchiveReader.Open(path);
            return reader.Items.Count(i => i.Length > 0 && FileClassifier.Classify(i.Name) == FileCategory.Image) is > 0 and var count ? count : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or ReadingException)
        {
            return null;
        }
    }

    // ───────────── MP4・MOV（moov › mvhd） ─────────────

    /// <summary>MP4 の形なのに、再生に要る目次（moov）がないか（ダウンロードや書き込みが途中で切れたもの）。MP4 の形でなければ false。</summary>
    public static bool IsMp4WithoutIndex(Stream file)
    {
        Span<byte> head = stackalloc byte[12];
        if (!TryRead(file, 0, head) || Name(head[4..8]) is not "ftyp")
            return false;
        for (var (at, n) = (0L, 0); n < MaxBoxes && ReadBox(file, at, file.Length) is { } box; at = box.End, n++)
        {
            if (box.Type == "moov")
                return false;
            if (n == MaxBoxes - 1)
                return false; // 箱が多すぎて最後まで見ていない
        }
        return true;
    }

    private readonly record struct Box(string Type, long Body, long End);

    private static double? Mp4(Stream file)
    {
        for (var (at, n) = (0L, 0); n < MaxBoxes && ReadBox(file, at, file.Length) is { } box; at = box.End, n++)
        {
            if (box.Type == "moov")
                return Movie(file, box);
        }
        return null;
    }

    private static double? Movie(Stream file, Box movie)
    {
        double scale = 0, length = 0;
        Span<byte> body = stackalloc byte[32];
        for (var (at, n) = (movie.Body, 0); n < MaxBoxes && ReadBox(file, at, movie.End) is { } box; at = box.End, n++)
        {
            if (box.Type == "mvhd")
            {
                if (!TryRead(file, box.Body, body[..20]))
                    return null;
                if (body[0] == 1) // 64 ビットの版
                {
                    if (!TryRead(file, box.Body, body))
                        return null;
                    scale = BinaryPrimitives.ReadUInt32BigEndian(body[20..]);
                    length = Known(BinaryPrimitives.ReadUInt64BigEndian(body[24..]), ulong.MaxValue);
                }
                else
                {
                    scale = BinaryPrimitives.ReadUInt32BigEndian(body[12..]);
                    length = Known(BinaryPrimitives.ReadUInt32BigEndian(body[16..]), uint.MaxValue);
                }
                if (scale <= 0)
                    return null;
            }
            else if (box.Type == "mvex" && length <= 0)
                length = Fragmented(file, box); // 細切れの MP4 は mvhd が 0 で、全体の長さはここ
        }
        return scale > 0 ? length / scale : null;
    }

    private static double Fragmented(Stream file, Box extends)
    {
        Span<byte> body = stackalloc byte[12];
        for (var (at, n) = (extends.Body, 0); n < MaxBoxes && ReadBox(file, at, extends.End) is { } box; at = box.End, n++)
        {
            if (box.Type != "mehd")
                continue;
            return TryRead(file, box.Body, body[..8]) && body[0] != 1 ? BinaryPrimitives.ReadUInt32BigEndian(body[4..])
                : TryRead(file, box.Body, body) ? BinaryPrimitives.ReadUInt64BigEndian(body[4..]) : 0;
        }
        return 0;
    }

    private static double Known(ulong value, ulong unknown) => value == unknown ? 0 : value;

    private static Box? ReadBox(Stream file, long at, long limit)
    {
        Span<byte> head = stackalloc byte[16];
        if (at + 8 > limit || !TryRead(file, at, head[..8]))
            return null;
        long size = BinaryPrimitives.ReadUInt32BigEndian(head);
        var header = 8;
        if (size == 1)
        {
            if (at + 16 > limit || !TryRead(file, at, head))
                return null;
            size = BinaryPrimitives.ReadInt64BigEndian(head[8..]);
            header = 16;
        }
        else if (size == 0)
            size = limit - at; // 最後まで
        return size < header ? null : new Box(Name(head[4..8]), at + header, Math.Min(limit, size > limit - at ? limit : at + size));
    }

    private static string Name(ReadOnlySpan<byte> type) => System.Text.Encoding.Latin1.GetString(type);

    // ───────────── MKV・WebM（Segment › Info › Duration） ─────────────

    private const uint EbmlHeader = 0x1A45DFA3, Segment = 0x18538067, SegmentInfo = 0x1549A966, Cluster = 0x1F43B675, TimecodeScale = 0x2AD7B1, Duration = 0x4489;

    private readonly record struct Element(uint Id, long Body, long Size);

    private static double? Matroska(Stream file)
    {
        if (ReadElement(file, 0) is not { Id: EbmlHeader, Size: >= 0 } header || ReadElement(file, header.Body + header.Size) is not { Id: Segment } segment)
            return null;
        for (var (at, n) = (segment.Body, 0); n < MaxBoxes && ReadElement(file, at) is { Size: >= 0 } element; at = element.Body + element.Size, n++)
        {
            if (element.Id == SegmentInfo)
                return Info(file, element);
            if (element.Id == Cluster)
                return null; // 中身が始まった（長さの見出しは、いつもその前にある）
        }
        return null;
    }

    private static double? Info(Stream file, Element info)
    {
        double scale = 1_000_000, length = 0;
        Span<byte> value = stackalloc byte[8];
        for (var (at, n) = (info.Body, 0); n < MaxBoxes && at < info.Body + info.Size && ReadElement(file, at) is { Size: >= 0 } element; at = element.Body + element.Size, n++)
        {
            if (element.Id is not (TimecodeScale or Duration) || element.Size is 0 or > 8 || !TryRead(file, element.Body, value[..(int)element.Size]))
                continue;
            var bytes = value[..(int)element.Size];
            if (element.Id == TimecodeScale)
            {
                scale = 0;
                foreach (var b in bytes)
                    scale = scale * 256 + b;
            }
            else if (element.Size == 4)
                length = BinaryPrimitives.ReadSingleBigEndian(bytes);
            else if (element.Size == 8)
                length = BinaryPrimitives.ReadDoubleBigEndian(bytes);
        }
        return length * scale / 1e9;
    }

    /// <summary>at の要素。大きさが書かれていなければ Size は -1。</summary>
    private static Element? ReadElement(Stream file, long at)
    {
        Span<byte> head = stackalloc byte[12];
        head.Clear();
        var room = (int)Math.Min(head.Length, file.Length - at);
        if (at < 0 || room < 2 || !TryRead(file, at, head[..room]))
            return null;
        var idLength = head[0] == 0 ? 9 : System.Numerics.BitOperations.LeadingZeroCount((uint)head[0]) - 23;
        if (idLength > 4 || idLength + 1 > room)
            return null;
        uint id = 0;
        for (var i = 0; i < idLength; i++)
            id = id << 8 | head[i];
        var first = head[idLength];
        var sizeLength = first == 0 ? 9 : System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 23;
        if (sizeLength > 8 || idLength + sizeLength > room)
            return null;
        long size = first & (0xFF >> sizeLength);
        var unknown = size == 0xFF >> sizeLength;
        for (var i = 1; i < sizeLength; i++)
        {
            size = size << 8 | head[idLength + i];
            unknown &= head[idLength + i] == 0xFF;
        }
        return new Element(id, at + idLength + sizeLength, unknown ? -1 : size);
    }

    private static bool TryRead(Stream file, long at, Span<byte> into)
    {
        if (at < 0 || at + into.Length > file.Length)
            return false;
        file.Position = at;
        return file.ReadAtLeast(into, into.Length, throwOnEndOfStream: false) == into.Length;
    }
}
