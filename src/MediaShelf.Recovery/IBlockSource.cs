namespace MediaShelf.Recovery;

/// <summary>
/// 読み出し元（ディスクの複製〔.img〕・物理ディスク・ボリューム・その一部）。読むことしかできない：書くための口は、この型にも実装にも作らない。
/// 場所を指定して読むので、いくつものスレッドから同時に呼んでよい。
/// </summary>
public interface IBlockSource : IDisposable
{
    long Length { get; }

    /// <summary>1 セクターのバイト数（複製では、分からないので 512）。</summary>
    int SectorSize { get; }

    /// <summary>offset から読む。読めたバイト数を返し、頼んだ数より少ないのは終わりに届いたときだけ。読めないセクターは <see cref="BadSectorException"/>。</summary>
    int ReadAt(long offset, Span<byte> buffer);
}

/// <summary>ディスクのその場所が読めなかった（不良のセクター）。</summary>
public sealed class BadSectorException(long offset, string message) : IOException(message)
{
    public long Offset { get; } = offset;
}

/// <summary>読み出し元の形が、思っていたものと違う（壊れている・対応していない）。</summary>
public sealed class DiskFormatException(string message) : Exception(message);

public static class BlockSourceExtensions
{
    /// <summary>ちょうど buffer の分を読む。終わりを越えたら失敗にする。</summary>
    public static void ReadExactly(this IBlockSource source, long offset, Span<byte> buffer)
    {
        if (offset < 0 || offset > source.Length - buffer.Length || source.ReadAt(offset, buffer) != buffer.Length)
            throw new DiskFormatException("ディスクの終わりを越えた場所を指しています");
    }

    public static byte[] ReadExactly(this IBlockSource source, long offset, int count)
    {
        var bytes = new byte[count];
        source.ReadExactly(offset, bytes);
        return bytes;
    }
}

/// <summary>ディスクの複製（.img。生のバイト列そのもの）。</summary>
public sealed class ImageBlockSource : IBlockSource
{
    private readonly Microsoft.Win32.SafeHandles.SafeFileHandle handle;

    public ImageBlockSource(string path)
    {
        handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(handle);
    }

    /// <summary>開いているファイル（読み取り専用で開いていることをテストで確かめる）。</summary>
    internal Microsoft.Win32.SafeHandles.SafeFileHandle Handle => handle;

    public long Length { get; }

    public int SectorSize => 512;

    public int ReadAt(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var done = 0;
        while (done < buffer.Length)
        {
            var n = RandomAccess.Read(handle, buffer[done..], offset + done);
            if (n == 0)
                break;
            done += n;
        }
        return done;
    }

    public void Dispose() => handle.Dispose();
}

/// <summary>読み出し元の一部（1 つのパーティション）。元は閉じない。</summary>
public sealed class SliceBlockSource : IBlockSource
{
    private readonly IBlockSource source;
    private readonly long start;

    public SliceBlockSource(IBlockSource source, long start, long length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        this.source = source;
        this.start = start;
        // 表に書かれた長さが、ディスク（途中までの複製を含む）より長いことがある
        Length = Math.Min(length, Math.Max(0, source.Length - start));
    }

    public long Length { get; }

    public int SectorSize => source.SectorSize;

    public int ReadAt(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length)
            return 0;
        if (buffer.Length > Length - offset)
            buffer = buffer[..(int)(Length - offset)];
        return source.ReadAt(start + offset, buffer);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// セクターの境目に合わせてしか読めないもの（物理ディスク・ボリューム）を、好きな場所から読めるようにする。
/// 読む単位は、境目に合わせた場所と長さで <c>readAligned</c> に渡る。
/// </summary>
public abstract class SectorAlignedSource : IBlockSource
{
    /// <summary>1 回に頼む大きさの上限。</summary>
    internal const int MaxChunk = 1 << 20;

    public abstract long Length { get; }

    public abstract int SectorSize { get; }

    /// <summary>境目に合わせた場所から、境目に合わせた長さを読む。読めたバイト数を返す。</summary>
    protected abstract int ReadAligned(long offset, byte[] buffer, int count);

    public int ReadAt(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length || buffer.Length == 0)
            return 0;
        if (buffer.Length > Length - offset)
            buffer = buffer[..(int)(Length - offset)];
        var sector = SectorSize;
        var rented = System.Buffers.ArrayPool<byte>.Shared.Rent((int)Math.Min(MaxChunk, RoundUp(buffer.Length, sector) + sector));
        try
        {
            var usable = rented.Length / sector * sector;
            var done = 0;
            while (done < buffer.Length)
            {
                var at = offset + done;
                var skip = (int)(at % sector);
                var count = (int)Math.Min(Math.Min(usable, MaxChunk), RoundUp(skip + (long)(buffer.Length - done), sector));
                var read = ReadAligned(at - skip, rented, count);
                var got = Math.Min(read - skip, buffer.Length - done);
                if (got <= 0)
                    break;
                rented.AsSpan(skip, got).CopyTo(buffer[done..]);
                done += got;
            }
            return done;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static long RoundUp(long value, int unit) => (value + unit - 1) / unit * unit;

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected abstract void Dispose(bool disposing);
}
