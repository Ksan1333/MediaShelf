using System.IO.Compression;

namespace MediaShelf.Recovery.Tests;

/// <summary>メモリの中の読み出し元。bad に入れた場所を含む読み出しは、不良のセクターにする。</summary>
internal sealed class MemorySource(byte[] data, int sectorSize = 512, params long[] bad) : IBlockSource
{
    public long Length => data.Length;
    public int SectorSize => sectorSize;

    public int ReadAt(long offset, Span<byte> buffer)
    {
        var n = (int)Math.Clamp(data.Length - offset, 0, buffer.Length);
        foreach (var b in bad)
        {
            if (b >= offset && b < offset + n)
                throw new BadSectorException(b, "読めない");
        }
        data.AsSpan((int)offset, n).CopyTo(buffer);
        return n;
    }

    public void Dispose()
    {
    }
}

/// <summary>境目に合わせてしか読めないもの。合っていない頼みは失敗にする。</summary>
internal sealed class AlignedSource(byte[] data, int sectorSize) : SectorAlignedSource
{
    public int Reads { get; private set; }
    public override long Length => data.Length;
    public override int SectorSize => sectorSize;

    protected override int ReadAligned(long offset, byte[] buffer, int count)
    {
        Assert.Equal(0, offset % sectorSize);
        Assert.Equal(0, count % sectorSize);
        Assert.InRange(count, sectorSize, MaxChunk);
        Reads++;
        var n = (int)Math.Clamp(data.Length - offset, 0, count);
        Array.Copy(data, offset, buffer, 0, n);
        return n;
    }

    protected override void Dispose(bool disposing)
    {
    }
}

/// <summary>Windows で書式化した本物の NTFS の複製と、Windows が読んだ中身の一覧（tools/make-recovery-fixture.ps1）。</summary>
public sealed class DiskFixture
{
    public DiskFixture()
    {
        using var zip = ZipFile.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ntfs-live.zip"));
        Image = Read(zip, "disk.img");
        Expected = [.. System.Text.Encoding.UTF8.GetString(Read(zip, "expected.tsv")).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var f = line.Split('\t');
            return new ExpectedItem(f[0][0], f[1], long.Parse(f[2]), f[3], DateTime.FromFileTimeUtc(long.Parse(f[4])), DateTime.FromFileTimeUtc(long.Parse(f[5])));
        })];
    }

    public byte[] Image { get; }
    internal IReadOnlyList<ExpectedItem> Expected { get; }

    private static byte[] Read(ZipArchive zip, string name)
    {
        using var stream = zip.GetEntry(name)!.Open();
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

/// <summary>Kind は F（ファイル）・D（フォルダー）・L（リンク）。</summary>
internal sealed record ExpectedItem(char Kind, string Path, long Size, string Sha256, DateTime CreatedUtc, DateTime ModifiedUtc);
