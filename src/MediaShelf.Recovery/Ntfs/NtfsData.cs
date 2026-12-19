namespace MediaShelf.Recovery.Ntfs;

/// <summary>1 つの属性の中身（ファイルの中身・MFT・索引）を、場所を指定して読む。</summary>
internal sealed class NtfsData
{
    private readonly IBlockSource volume;
    private readonly int clusterSize;
    private readonly byte[]? resident;
    private readonly DataRun[] runs;
    private readonly int unitClusters;
    private readonly long initialized;
    private readonly Lock unitLock = new();
    private byte[]? unit;
    private long unitIndex = -1;

    public NtfsData(IBlockSource volume, int clusterSize, byte[] resident)
    {
        this.volume = volume;
        this.clusterSize = clusterSize;
        this.resident = resident;
        runs = [];
        Length = initialized = resident.Length;
    }

    /// <summary>parts は、同じ属性をいくつかのレコードに分けたもの（大きさは最初の 1 つに書かれている）。</summary>
    public NtfsData(IBlockSource volume, int clusterSize, IEnumerable<NtfsAttribute> parts)
    {
        this.volume = volume;
        this.clusterSize = clusterSize;
        var ordered = parts.OrderBy(p => p.StartVcn).ToList();
        var first = ordered[0];
        if (first.StartVcn != 0 || first.RealSize < 0 || first.InitializedSize < 0)
            throw Missing();
        runs = [.. ordered.SelectMany(p => p.Runs)];
        long next = 0;
        foreach (var run in runs)
        {
            if (run.Vcn != next)
                throw Missing();
            next += run.Clusters;
        }
        Length = first.RealSize;
        if (Length > 0 && (Length - 1) / clusterSize >= next)
            throw Missing();
        initialized = Math.Min(first.InitializedSize, Length);
        if (first.IsCompressed && first.CompressionUnit != 0)
        {
            if (first.CompressionUnit > 8 || (long)clusterSize << first.CompressionUnit > 16 << 20)
                throw new DiskFormatException("圧縮の単位が正しくありません");
            unitClusters = 1 << first.CompressionUnit;
        }
    }

    public long Length { get; }

    /// <summary>中身があるはずなのに、ディスクに 1 つも場所がない（クラウドにだけあるファイルの印）。</summary>
    public bool IsAllHoles => resident is null && Length > 0 && runs.All(r => r.IsHole);

    public int ReadAt(long offset, Span<byte> buffer)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (offset >= Length)
            return 0;
        if (buffer.Length > Length - offset)
            buffer = buffer[..(int)(Length - offset)];
        if (resident is not null)
        {
            resident.AsSpan((int)offset, buffer.Length).CopyTo(buffer);
            return buffer.Length;
        }
        // 大きさだけ決めてまだ書いていない後ろは、ディスクに前のごみが残っていても 0
        var written = (int)Math.Clamp(initialized - offset, 0, buffer.Length);
        buffer[written..].Clear();
        if (unitClusters == 0)
            ReadPlain(offset, buffer[..written]);
        else
            ReadCompressed(offset, buffer[..written]);
        return buffer.Length;
    }

    private void ReadPlain(long offset, Span<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var run = runs[FindRun(offset / clusterSize)];
            var inRun = offset - (run.Vcn * clusterSize);
            var part = buffer[..(int)Math.Min(buffer.Length, (run.Clusters * clusterSize) - inRun)];
            if (run.IsHole)
                part.Clear();
            else
                volume.ReadExactly((run.Lcn * clusterSize) + inRun, part);
            offset += part.Length;
            buffer = buffer[part.Length..];
        }
    }

    private void ReadCompressed(long offset, Span<byte> buffer)
    {
        var unitSize = unitClusters * clusterSize;
        lock (unitLock)
        {
            while (buffer.Length > 0)
            {
                var index = offset / unitSize;
                if (index != unitIndex)
                    LoadUnit(index, unitSize);
                var inUnit = (int)(offset % unitSize);
                var count = Math.Min(buffer.Length, unitSize - inUnit);
                unit.AsSpan(inUnit, count).CopyTo(buffer);
                offset += count;
                buffer = buffer[count..];
            }
        }
    }

    /// <summary>圧縮の 1 単位（ふつう 16 クラスター）。全部に場所があればそのまま、一部だけなら圧縮されたもの、1 つもなければ 0。</summary>
    private void LoadUnit(long index, int unitSize)
    {
        unitIndex = -1;
        unit ??= new byte[unitSize];
        var first = index * unitClusters;
        var packed = new byte[unitSize];
        var stored = 0;
        var end = runs[^1].Vcn + runs[^1].Clusters;
        for (long vcn = first; vcn < Math.Min(first + unitClusters, end);)
        {
            var run = runs[FindRun(vcn)];
            var count = (int)(Math.Min(run.Vcn + run.Clusters, first + unitClusters) - vcn);
            if (!run.IsHole)
            {
                volume.ReadExactly((run.Lcn + vcn - run.Vcn) * clusterSize, packed.AsSpan(stored, count * clusterSize));
                stored += count * clusterSize;
            }
            vcn += count;
        }
        if (stored == unitSize || stored == 0)
            packed.CopyTo(unit, 0);
        else
            Lznt1.Decompress(packed.AsSpan(0, stored), unit);
        unitIndex = index;
    }

    private int FindRun(long vcn)
    {
        int low = 0, high = runs.Length - 1;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (runs[middle].Vcn <= vcn)
                low = middle;
            else
                high = middle - 1;
        }
        return low;
    }

    public byte[] ReadAll(int limit)
    {
        if (Length > limit)
            throw new DiskFormatException("管理の情報が大きすぎます");
        var bytes = new byte[Length];
        ReadAt(0, bytes);
        return bytes;
    }

    private static DiskFormatException Missing() => new("ファイルの番地の情報が途中までしかありません");
}

/// <summary>ファイルの中身を前から（または場所を指定して）読む。書けない。</summary>
internal sealed class NtfsReadStream(NtfsData data) : Stream
{
    private long position;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => data.Length;

    public override long Position
    {
        get => position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            position = value;
        }
    }

    public override int Read(Span<byte> buffer)
    {
        var n = data.ReadAt(position, buffer);
        position += n;
        return n;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override long Seek(long offset, SeekOrigin origin) => Position = offset + origin switch
    {
        SeekOrigin.Begin => 0,
        SeekOrigin.Current => position,
        _ => Length,
    };

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
