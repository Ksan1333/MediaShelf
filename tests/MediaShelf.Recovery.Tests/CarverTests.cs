using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MediaShelf.Recovery.Carving;
using MediaShelf.Recovery.Ntfs;

namespace MediaShelf.Recovery.Tests;

/// <summary>形で探す（R6）：種類ごとの終わりの決め方。中身はすべて、ここで作った架空のもの。</summary>
public sealed class CarverTests
{
    private const int Cluster = 4096;

    private static IReadOnlyList<CarvedFile> Carve(byte[] disk, int step = Cluster, params long[] bad)
    {
        var found = new List<CarvedFile>();
        for (long from = 0; from < disk.Length;)
        {
            var chunk = Carver.Scan(new MemorySource(disk, 512, bad), step, from, at => at + 7, bytes: 5 * Cluster); // 小さく分けても、同じものが見つかる
            Assert.True(chunk.Next > from);
            found.AddRange(chunk.Files);
            from = chunk.Next;
        }
        return found;
    }

    /// <summary>クラスターの頭に並べ、間を意味のないもので埋める。</summary>
    private static byte[] Disk(params byte[][] files)
    {
        using var disk = new MemoryStream();
        disk.Write(Noise(Cluster));
        foreach (var file in files)
        {
            disk.Write(file);
            disk.Write(Noise(Cluster - (int)(disk.Length % Cluster)));
            disk.Write(Noise(Cluster));
        }
        return disk.ToArray();
    }

    private static byte[] Noise(int count) => [.. Enumerable.Range(0, count).Select(i => (byte)(0x60 + (i * 7 % 31)))];

    private static byte[] Join(params byte[][] parts) => [.. parts.SelectMany(p => p)];

    private static byte[] Big(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, value); return b; }

    private static byte[] Little(int value) { var b = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(b, value); return b; }

    internal static byte[] Png(int size = 9000)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var body = Join(Encoding.ASCII.GetBytes(type), data);
            var crc = uint.MaxValue;
            foreach (var b in body)
            {
                crc ^= b;
                for (var i = 0; i < 8; i++)
                    crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xEDB88320u : 0);
            }
            return Join(Big(data.Length), body, Big((int)~crc));
        }
        return Join([0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10], Chunk("IHDR", [0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0]), Chunk("IDAT", Noise(size)), Chunk("IEND", []));
    }

    internal static byte[] Jpeg(int size = 9000)
    {
        static byte[] Part(byte code, byte[] data) => Join([0xFF, code, (byte)((data.Length + 2) >> 8), (byte)(data.Length + 2)], data);
        var thumbnail = Join([0xFF, 0xD8], Part(0xC0, new byte[15]), [0xFF, 0xD9]); // 中の小さな絵の終わりで、止まらない
        return Join([0xFF, 0xD8], Part(0xE1, thumbnail), Part(0xC0, new byte[15]), Part(0xC4, new byte[20]), Part(0xDA, new byte[10]),
            Noise(size / 2), [0xFF, 0x00, 0xFF, 0xD3], Noise(size / 2), Part(0xDA, new byte[10]), Noise(100), [0xFF, 0xD9]);
    }

    private static byte[] Gif() => Join("GIF89a"u8.ToArray(), [1, 0, 1, 0, 0x80, 0, 0], new byte[6], [0x21, 0xF9, 4, 0, 0, 0, 0, 0],
        [0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2], [200], Noise(200), [3, 0x3B, 0x3B, 0x3B], [0], [0x3B]);

    private static byte[] Riff(string kind, int size) => Join("RIFF"u8.ToArray(), Little(size + 4), Encoding.ASCII.GetBytes(kind + (kind == "WEBP" ? "VP8 " : "LIST")), Noise(size - 4));

    private static byte[] Box(string type, byte[] data) => Join(Big(data.Length + 8), Encoding.ASCII.GetBytes(type), data);

    private static byte[] Mp4(string brand = "isom", bool index = true) =>
        Join(Box("ftyp", Encoding.ASCII.GetBytes(brand + "\0\0\0\0")), Box("mdat", Noise(12_000)), index ? Box("moov", Noise(500)) : []);

    private static byte[] Matroska(string type, bool sized)
    {
        var header = Join([0x42, 0x82, (byte)(0x80 | type.Length)], Encoding.ASCII.GetBytes(type));
        var cluster = Join([0x1F, 0x43, 0xB6, 0x75, 0x40 | 6000 >> 8, 6000 & 0xFF], Noise(6000));
        var body = Join([0x15, 0x49, 0xA9, 0x66, 0x83, 1, 2, 3], cluster, cluster);
        var size = sized ? Join([0x10], Big(body.Length)[1..]) : [0xFF];
        return Join([0x1A, 0x45, 0xDF, 0xA3, (byte)(0x80 | header.Length)], header, [0x18, 0x53, 0x80, 0x67], size, body);
    }

    private static byte[] Zip(bool streamed, params string[] names)
    {
        using var memory = new MemoryStream();
        using (var target = streamed ? new WriteOnly(memory) : (Stream)memory)
        using (var zip = new ZipArchive(target, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var name in names)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(Noise(5000));
            }
        }
        return memory.ToArray();
    }

    /// <summary>戻って書けないもの（ネットへ流すときなど）。zip は、大きさを中身の後ろに書く。</summary>
    private sealed class WriteOnly(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
    }

    private static byte[] Pdf(bool updated)
    {
        var first = "%PDF-1.7\n1 0 obj\n<<>>\nendobj\nstartxref\n9\n%%EOF\n" + new string(' ', 3);
        return Encoding.ASCII.GetBytes(updated ? first + "\n2 0 obj\n<<>>\nendobj\nxref\nstartxref\n40\n%%EOF\r\n" : first.TrimEnd(' '));
    }

    [Fact]
    public void EveryKind_IsFoundWithItsWholeLength()
    {
        (string, byte[])[] files =
        [
            ("png", Png()), ("jpg", Jpeg()), ("gif", Gif()), ("webp", Riff("WEBP", 6000)), ("wav", Riff("WAVE", 5000)), ("avi", Join(Riff("AVI ", 5000), Riff("AVIX", 3000))),
            ("mp4", Mp4()), ("mov", Mp4("qt  ")), ("m4a", Mp4("M4A ")), ("mkv", Matroska("matroska", true)), ("webm", Matroska("webm", false)),
            ("zip", Zip(false, "1.jpg", "2.jpg")), ("zip", Zip(true, "1.jpg", "2.jpg")), ("docx", Zip(false, "[Content_Types].xml", "word/document.xml")),
            ("epub", Zip(false, "mimetype", "META-INF/container.xml")), ("pdf", Pdf(false)), ("pdf", Pdf(true)),
        ];
        var found = Carve(Disk([.. files.Select(f => f.Item2)]));
        Assert.Equal(files.Select(f => (f.Item1, (long)f.Item2.Length, FoundState.Good)), found.Select(f => (f.Extension, f.Length, f.State)));
        Assert.All(found, f => Assert.Equal((0, f.Offset + 7), (f.Offset % Cluster, f.Position)));
    }

    [Fact]
    public void CutFiles_ArePartial_OrNotShown()
    {
        var png = Png();
        png[5000] ^= 1; // 中身が 1 か所違う（絵の部分が読めないので出さない）
        var jpeg = Jpeg()[..6000];
        var video = Mp4(index: false); // 目次がない
        var disk = Disk(png, jpeg, video, "RIFFだけ"u8.ToArray(), "%PDF-1.4 終わりのないもの"u8.ToArray());
        var found = Carve(disk);
        var only = Assert.Single(found);
        Assert.Equal(("jpg", FoundState.Partial), (only.Extension, only.State));
        Assert.InRange(only.Length, 6000, disk.Length);
    }

    [Fact]
    public void FilesInsideOthers_AreNotListedTwice_AndBadSectorsDoNotStop()
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var entry = zip.CreateEntry(new string('a', 512 - 30), CompressionLevel.NoCompression).Open(); // 中の絵が、ちょうどセクターの頭に来る
            entry.Write(Png());
        }
        var disk = Disk(memory.ToArray(), Jpeg());
        Assert.Equal(["zip", "jpg"], Carve(disk, 512).Select(f => f.Extension));
        Assert.Equal(["zip", "jpg"], Carve(disk, 512, 100, disk.Length - 1).Select(f => f.Extension).Take(2)); // 読めない所は 0 として続ける
    }

    [Fact]
    public void Garbage_EndsWithoutFailing()
    {
        var random = new Random(20261219);
        byte[][] heads = [Png()[..40], Jpeg()[..60], Gif()[..30], Riff("AVI ", 100)[..16], Mp4()[..30], Matroska("webm", false)[..40], Zip(true, "1.jpg")[..50], Pdf(true)[..20]];
        for (var i = 0; i < 400; i++)
        {
            var disk = new byte[Cluster * 3];
            random.NextBytes(disk);
            heads[i % heads.Length].CopyTo(disk, Cluster);
            if (i % 3 == 0)
                disk[Cluster + random.Next(heads[i % heads.Length].Length)] ^= (byte)random.Next(1, 256);
            Assert.All(Carve(disk), f => Assert.True(f.Length > 0));
        }
    }

    [Fact]
    public void FreeSpace_IsReadAsOnePiece_AndKnowsWhereItWas()
    {
        var disk = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        using var free = new FreeSpaceSource(new MemorySource(disk), [(10, 5), (40, 3), (90, 10)]);
        Assert.Equal(18, free.Length);
        Assert.Equal((10, 40, 42, 90, 99), (free.PositionOf(0), free.PositionOf(5), free.PositionOf(7), free.PositionOf(8), free.PositionOf(17)));
        var read = new byte[30];
        Assert.Equal(15, free.ReadAt(3, read));
        Assert.Equal([13, 14, 40, 41, 42, 90, 91, 92, 93, 94, 95, 96, 97, 98, 99], read[..15]);
    }
}
