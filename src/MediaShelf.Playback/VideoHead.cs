using System.Buffers.Binary;

namespace MediaShelf.Playback;

/// <summary>
/// 動画の始まりと索引を読んで捨てる。Windows がメモリに残すので、このあと開いたときに HDD を待たない。
/// mp4 は索引（moov）が終わりにあることが多く、頭を何度も動かすぶん、開くのが遅くなる。
/// </summary>
public static class VideoHead
{
    private const int Head = 4 * 1024 * 1024;
    private const int Tail = 1024 * 1024;

    /// <summary>これより大きい索引は、読んでおかない（何時間もある動画でも 10 MB ほど）。</summary>
    private const int LargestIndex = 24 * 1024 * 1024;

    /// <summary>読めなければ何もしない。画面のスレッドでは呼ばない。</summary>
    public static void Warm(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            foreach (var (start, length) in Parts(file))
                Skim(file, start, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 開くときに、理由を出す
        }
    }

    /// <summary>読んでおく所: 始まりと、mp4 なら索引、ほかは終わりの少し（mkv の索引など）。</summary>
    internal static IReadOnlyList<(long Start, int Length)> Parts(Stream file)
    {
        var parts = new List<(long, int)> { (0, (int)Math.Min(Head, file.Length)) };
        if (file.Length <= Head)
            return parts;
        parts.Add(IndexOf(file) is { } index
            ? (index.Start, (int)Math.Min(index.Length, LargestIndex))
            : (Math.Max(Head, file.Length - Tail), (int)Math.Min(Tail, file.Length - Head)));
        return parts;
    }

    /// <summary>mp4 の索引（moov）が、始まりの所より後ろにあればその場所。mp4 でない・始まりの中にあれば、終わりの少しも読まないように長さ 0。</summary>
    private static (long Start, long Length)? IndexOf(Stream file)
    {
        Span<byte> box = stackalloc byte[16];
        for (var (at, count) = (0L, 0); at + 8 <= file.Length && count < 64; count++)
        {
            file.Position = at;
            var read = file.ReadAtLeast(box, box.Length, throwOnEndOfStream: false);
            if (read < 8)
                return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(box);
            var type = box.Slice(4, 4);
            if (at == 0 && !type.SequenceEqual("ftyp"u8))
                return null; // mp4 ではない
            if (size == 1 && read == 16)
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(box[8..]);
            else if (size == 0)
                size = file.Length - at; // 終わりまで
            if (size < 8)
                return null;
            if (type.SequenceEqual("moov"u8))
                return at + size <= Head ? (at, 0) : (at, Math.Min(size, file.Length - at));
            at += size;
        }
        return null;
    }

    private static void Skim(Stream file, long start, int length)
    {
        var buffer = new byte[256 * 1024];
        file.Position = start;
        while (length > 0 && file.Read(buffer, 0, Math.Min(buffer.Length, length)) is > 0 and var read)
            length -= read;
    }
}
