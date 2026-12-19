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
        return new(p.Number, p.Offset, p.Length, p.Name, p.FileSystem, label, problem);
    }

    public Ntfs.NtfsVolume Volume(int partition) => volumes.TryGetValue(partition, out var volume) ? volume
        : throw new DiskFormatException(Partitions.FirstOrDefault(p => p.Number == partition)?.Problem ?? $"パーティション {partition} はありません");

    public Ntfs.NtfsListing List(int partition, string path)
    {
        var volume = Volume(partition);
        return volume.List(Find(volume, path).Reference);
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
