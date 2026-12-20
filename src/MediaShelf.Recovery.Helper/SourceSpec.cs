using MediaShelf.Platform;

namespace MediaShelf.Recovery.Helper;

/// <summary>読み出し元の書き方：<c>disk:2</c>（物理ディスク）・<c>volume:X</c>（BitLocker のロックを解除したものなど）・<c>image:C:\…\x.img</c>（複製）。</summary>
internal static class SourceSpec
{
    /// <summary>開く。Windows が入っているディスクは、開く前に断る。</summary>
    public static IBlockSource Open(string spec)
    {
        var (kind, value) = Split(spec);
        if (kind == "image")
            return new ImageBlockSource(value);
        if (RecoverySafety.RefuseSource(DisksOf(spec), PhysicalDisks.SystemDisks()) is { } refused)
            throw new IOException(refused);
        return DeviceBlockSource.Open(kind == "disk" ? $@"\\.\PhysicalDrive{value}" : $@"\\.\{value}:");
    }

    /// <summary>書き出し先にできない理由。複製から取り出すときは、元のディスクを読まないので、どこへ書いてもよい。</summary>
    public static string? RefuseDestination(string spec, string folder) =>
        Split(spec).Kind == "image" ? null : RecoverySafety.RefuseDestination(DisksOf(spec), PhysicalDisks.NumbersOf(folder));

    private static IReadOnlyList<int> DisksOf(string spec)
    {
        var (kind, value) = Split(spec);
        return kind == "disk" ? [int.Parse(value, System.Globalization.CultureInfo.InvariantCulture)] : PhysicalDisks.NumbersOf(value + @":\");
    }

    private static (string Kind, string Value) Split(string spec)
    {
        var at = spec.IndexOf(':');
        var (kind, value) = at < 0 ? ("", spec) : (spec[..at].ToLowerInvariant(), spec[(at + 1)..]);
        var valid = kind switch
        {
            "disk" => value.Length is 1 or 2 && value.All(char.IsAsciiDigit),
            "volume" => value.Length == 1 && char.IsAsciiLetter(value[0]),
            // 「\\.\PhysicalDrive0」などを複製として渡して、上の確かめを避けられないように、ふつうのパスだけ
            "image" => Path.IsPathFullyQualified(value) && !value.StartsWith(@"\\", StringComparison.Ordinal) && !value.StartsWith("//", StringComparison.Ordinal),
            _ => false,
        };
        return valid ? (kind, value) : throw new IOException($"読み出し元の書き方が正しくありません: {spec}（disk:2・volume:X・image:パス）");
    }
}

/// <summary>開いた読み出し元 1 つと、その中のパーティション。</summary>
internal sealed class OpenSource : IDisposable
{
    private readonly IBlockSource source;
    private readonly Dictionary<int, Ntfs.NtfsVolume> volumes = [];
    private readonly List<(int Partition, SalvageKind Kind, ulong Reference, Ntfs.NtfsFile File)> files = [];
    private readonly Dictionary<int, FreeSpaceSource> free = [];

    public OpenSource(string spec)
    {
        source = SourceSpec.Open(spec);
        try
        {
            var layout = DiskLayout.Read(source);
            Table = layout.Table;
            Partitions = [.. layout.Partitions.Select(Inspect)];
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    public long Length => source.Length;
    public int SectorSize => source.SectorSize;
    public PartitionTable Table { get; }
    public IReadOnlyList<OpenedPartition> Partitions { get; }

    private OpenedPartition Inspect(Partition p)
    {
        string label = "";
        string? problem = null;
        try
        {
            if (p.FileSystem is FileSystemKind.Ntfs or FileSystemKind.BitLocker)
            {
                var volume = Ntfs.NtfsVolume.Open(new SliceBlockSource(source, p.Offset, p.Length));
                volumes[p.Number] = volume;
                label = volume.Label;
            }
            else
            {
                problem = "NTFS ではないため、中を読めません";
            }
        }
        catch (Exception ex) when (ex is DiskFormatException or IOException)
        {
            problem = ex.Message;
        }
        return new(p.Number, p.Offset, p.Length, p.Name, p.FileSystem, label, problem, p.IsManagement);
    }

    public Ntfs.NtfsVolume Volume(int partition) => volumes.TryGetValue(partition, out var volume) ? volume
        : throw new DiskFormatException(Partitions.FirstOrDefault(p => p.Number == partition)?.Problem ?? $"パーティション {partition} はありません");

    public Ntfs.NtfsListing List(int partition, string path, ulong? reference = null)
    {
        var volume = Volume(partition);
        return volume.List(reference is { } known ? new(known) : Find(volume, path).Reference);
    }

    public ReadResult Read(ReadArgs args, CancellationToken ct)
    {
        if (args.Offset < 0 || args.Count is < 0 or > ReadArgs.MaxCount)
            throw new IOException("頼みの形が正しくありません");
        if (args.Kind is SalvageKind.CarvedFree or SalvageKind.CarvedAll)
            return ReadCarved(args, ct);
        var file = OpenFile(args.Partition, args.Kind, args.Reference);
        var buffer = new byte[(int)Math.Clamp(file.Size - args.Offset, 0, args.Count)];
        file.ReadTolerant(args.Offset, buffer, out var bad, ct);
        return new(file.Size, file.CreatedUtc, file.ModifiedUtc, buffer, bad);
    }

    public RawResult ReadRaw(RawArgs args)
    {
        if (args.Offset < 0 || args.Count is < 0 or > ReadArgs.MaxCount)
            throw new IOException("頼みの形が正しくありません");
        var buffer = new byte[(int)Math.Clamp(source.Length - args.Offset, 0, args.Count)];
        try
        {
            var read = source.ReadAt(args.Offset, buffer);
            return new(read == buffer.Length ? buffer : buffer[..read]);
        }
        catch (BadSectorException)
        {
            return new(null);
        }
    }

    /// <summary>少し、形で探す。空いている場所の並びは、はじめの 1 回だけ作る。</summary>
    public Carving.CarveChunk Carve(int partition, bool all, long from, CancellationToken ct)
    {
        var area = Area(partition, all);
        // NTFS のファイルはクラスターの頭から始まる。形の分からない場所は、セクターごとに見る
        var step = volumes.TryGetValue(partition, out var volume) ? volume.ClusterSize : 512;
        return Carving.Carver.Scan(area, step, from, area is FreeSpaceSource free ? free.PositionOf : at => at, ct);
    }

    private IBlockSource Area(int partition, bool all)
    {
        if (partition == 0)
            return all ? source : throw new IOException("頼みの形が正しくありません");
        if (all)
            return Partitions.FirstOrDefault(p => p.Number == partition) is { } part ? new SliceBlockSource(source, part.Offset, part.Length) : throw new DiskFormatException($"パーティション {partition} はありません");
        lock (free)
            return free.TryGetValue(partition, out var known) ? known : free[partition] = Volume(partition).FreeSpace();
    }

    private ReadResult ReadCarved(ReadArgs args, CancellationToken ct)
    {
        const int Piece = 4096;
        var area = Area(args.Partition, args.Kind == SalvageKind.CarvedAll);
        var start = (long)args.Reference;
        if (start < 0 || args.Length < 0 || start > area.Length - args.Length)
            throw new DiskFormatException("ディスクの終わりを越えた場所を指しています");
        var buffer = new byte[(int)Math.Clamp(args.Length - args.Offset, 0, args.Count)];
        var bad = 0;
        try
        {
            area.ReadExactly(start + args.Offset, buffer);
        }
        catch (BadSectorException)
        {
            for (var done = 0; done < buffer.Length; done += Piece)
            {
                ct.ThrowIfCancellationRequested();
                var part = buffer.AsSpan(done, Math.Min(Piece, buffer.Length - done));
                try
                {
                    area.ReadExactly(start + args.Offset + done, part);
                }
                catch (BadSectorException)
                {
                    part.Clear();
                    bad += part.Length;
                }
            }
        }
        return new(args.Length, default, default, buffer, bad);
    }

    /// <summary>続けて読むファイルは、塊ごとに MFT を引き直さないように、少しだけ覚えておく。</summary>
    private Ntfs.NtfsFile OpenFile(int partition, SalvageKind kind, ulong reference)
    {
        lock (files)
        {
            if (files.FirstOrDefault(f => f.Partition == partition && f.Kind == kind && f.Reference == reference) is { File: { } known })
                return known;
        }
        var file = kind == SalvageKind.Deleted ? Volume(partition).OpenDeleted(new(reference)) : Volume(partition).Open(new Ntfs.NtfsReference(reference));
        lock (files)
        {
            if (files.Count >= 8)
                files.RemoveAt(0);
            files.Add((partition, kind, reference, file));
        }
        return file;
    }

    public HashResult Hash(int partition, string path, Action<long, long>? progress, CancellationToken ct)
    {
        var volume = Volume(partition);
        using var stream = volume.Open(Find(volume, path).Reference).OpenRead();
        using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 20];
        var reported = Environment.TickCount64;
        for (int n; (n = stream.Read(buffer)) > 0;)
        {
            ct.ThrowIfCancellationRequested();
            sha.AppendData(buffer, 0, n);
            if (progress is not null && Environment.TickCount64 - reported >= 200)
            {
                reported = Environment.TickCount64;
                progress(stream.Position, stream.Length);
            }
        }
        return new(stream.Length, Convert.ToHexStringLower(sha.GetHashAndReset()));
    }

    private static Ntfs.NtfsEntry Find(Ntfs.NtfsVolume volume, string path) => volume.Find(path) ?? throw new DiskFormatException($"見つかりません: {path}");

    public void Dispose() => source.Dispose();
}
