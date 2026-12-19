namespace MediaShelf.Recovery;

/// <summary>読み出し元のとびとびの場所を、1 続きに見せる（空いている場所だけを形で探すため）。元は閉じない。</summary>
public sealed class FreeSpaceSource : IBlockSource
{
    private readonly IBlockSource source;
    private readonly (long At, long Start, long Length)[] runs;

    public FreeSpaceSource(IBlockSource source, IEnumerable<(long Start, long Length)> runs)
    {
        this.source = source;
        var found = new List<(long, long, long)>();
        foreach (var (start, length) in runs)
        {
            found.Add((Length, start, length));
            Length += length;
        }
        this.runs = [.. found];
    }

    public long Length { get; }

    public int SectorSize => source.SectorSize;

    /// <summary>続けて並べた中の場所が、元のどこか。</summary>
    public long PositionOf(long offset)
    {
        var run = runs[Find(offset)];
        return run.Start + offset - run.At;
    }

    public int ReadAt(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        var done = 0;
        while (done < buffer.Length && offset + done < Length)
        {
            var run = runs[Find(offset + done)];
            var inRun = offset + done - run.At;
            var part = buffer.Slice(done, (int)Math.Min(buffer.Length - done, run.Length - inRun));
            source.ReadExactly(run.Start + inRun, part);
            done += part.Length;
        }
        return done;
    }

    private int Find(long offset)
    {
        int low = 0, high = runs.Length - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (runs[middle].At <= offset)
                low = middle;
            else
                high = middle - 1;
        }
        return low;
    }

    public void Dispose()
    {
    }
}
