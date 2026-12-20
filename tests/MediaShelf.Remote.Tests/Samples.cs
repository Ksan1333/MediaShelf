using System.Buffers.Binary;
using System.Text;
using MediaShelf.Remote.Media;

namespace MediaShelf.Remote.Tests;

/// <summary>テスト用の小さなファイル（MediaRelay の media.rs のテストと同じ作り方）。</summary>
public static class Samples
{
    /// <summary>8×6 の灰色の JPEG（ffmpeg で作ったもの）。</summary>
    public static readonly byte[] TinyJpeg = Convert.FromBase64String(
        "/9j/4AAQSkZJRgABAgAAAQABAAD//gAQTGF2YzYwLjMxLjEwMgD/2wBDAAgUFBcUFxsbGxsbGyAeICEhISAgICAhISEkJCQqKiokJCQhISQkKCgqKi4vLisrKisvLzIyMjw8OTlGRkhWVmf/xABKAAEAAAAAAAAAAAAAAAAAAAAAAQEAAAAAAAAAAAAAAAAAAAAAEAEAAAAAAAAAAAAAAAAAAAAAEQEAAAAAAAAAAAAAAAAAAAAA/8AAEQgABgAIAwEiAAIRAAMRAP/aAAwDAQACEQMRAD8AAA//2Q==");

    /// <summary>EXIF（DateTimeOriginal と、あれば OffsetTimeOriginal）だけを持つ TIFF（リトルエンディアン）：IFD0 → Exif IFD → 文字列。</summary>
    public static byte[] Tiff(string datetime, string? offset)
    {
        ushort entries = (ushort)(offset is null ? 1 : 2);
        uint exifIfdAt = 8 + 2 + 12 + 4;
        uint dataAt = exifIfdAt + 2 + 12u * entries + 4;
        var t = new List<byte>();
        void U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); t.AddRange(b); }
        void U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); t.AddRange(b); }
        t.AddRange("II*\0"u8.ToArray());
        U32(8);
        U16(1); U16(0x8769); U16(4); U32(1); U32(exifIfdAt); U32(0);
        var dt = Encoding.ASCII.GetBytes(datetime + "\0");
        U16(entries);
        U16(0x9003); U16(2); U32((uint)dt.Length); U32(dataAt);
        byte[]? off = offset is null ? null : Encoding.ASCII.GetBytes(offset + "\0");
        if (off is not null) { U16(0x9011); U16(2); U32((uint)off.Length); U32(dataAt + (uint)dt.Length); }
        U32(0);
        t.AddRange(dt);
        if (off is not null) t.AddRange(off);
        return [.. t];
    }

    public static byte[] JpegWithExif(string datetime, string? offset)
    {
        var tiff = Tiff(datetime, offset);
        var app1 = new List<byte> { 0xFF, 0xE1 };
        var len = (ushort)(2 + 6 + tiff.Length);
        app1.Add((byte)(len >> 8)); app1.Add((byte)len);
        app1.AddRange("Exif\0\0"u8.ToArray());
        app1.AddRange(tiff);
        return [.. TinyJpeg[..2], .. app1, .. TinyJpeg[2..]];
    }

    /// <summary>カメラの機種と場所（度・分・秒）を持つ TIFF。撮影日時はない。</summary>
    public static byte[] TiffWithPlace(string model, (uint D, uint M, uint S) lat, char ns, (uint D, uint M, uint S) lon, char ew)
    {
        var t = new List<byte>();
        void U16(ushort v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); t.AddRange(b); }
        void U32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); t.AddRange(b); }
        var name = Encoding.ASCII.GetBytes(model + "\0");
        const uint GpsAt = 8 + 2 + 12 * 2 + 4, DataAt = GpsAt + 2 + 12 * 4 + 4;
        t.AddRange("II*\0"u8.ToArray());
        U32(8);
        U16(2);
        U16(0x0110); U16(2); U32((uint)name.Length); U32(DataAt + 48);
        U16(0x8825); U16(4); U32(1); U32(GpsAt);
        U32(0);
        U16(4);
        U16(1); U16(2); U32(2); U32(ns);
        U16(2); U16(5); U32(3); U32(DataAt);
        U16(3); U16(2); U32(2); U32(ew);
        U16(4); U16(5); U32(3); U32(DataAt + 24);
        U32(0);
        foreach (var v in new[] { lat.D, lat.M, lat.S, lon.D, lon.M, lon.S }) { U32(v); U32(1); }
        t.AddRange(name);
        return [.. t];
    }

    /// <summary>作成日時と、端末の印か場所を持つ MP4。apple なら moov/meta の keys・ilst、違えば moov/udta の「©xyz」。</summary>
    public static byte[] Mp4WithPlace(ulong unixSecs, string place, bool apple)
    {
        var mvhd = (byte[])[0, 0, 0, 0, .. Be32((uint)(unixSecs + 2_082_844_800)), .. new byte[92]];
        byte[] more;
        if (apple)
        {
            byte[] Key(string name) => [.. Be32((uint)(8 + name.Length)), .. "mdta"u8.ToArray(), .. Encoding.ASCII.GetBytes(name)];
            var keys = Box("keys", new byte[4], Be32(2), Key("com.apple.quicktime.make"), Key("com.apple.quicktime.location.ISO6709"));
            var item = Box("data", Be32(1), Be32(0), Encoding.ASCII.GetBytes(place));
            more = Box("meta", Box("hdlr", new byte[24]), keys, Box("ilst", [.. Be32((uint)(8 + item.Length)), .. Be32(2), .. item]));
        }
        else
        {
            var text = Encoding.ASCII.GetBytes(place);
            var xyz = (byte[])[.. Be32((uint)(12 + text.Length)), 0xA9, (byte)'x', (byte)'y', (byte)'z', .. Be16(text.Length), 0x15, 0xC7, .. text];
            more = Box("udta", xyz);
        }
        return [.. Box("ftyp", "isomisom"u8.ToArray()), .. Box("moov", Box("mvhd", mvhd), more)];
    }

    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var b = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(b, 4);
        body.CopyTo(b, 8);
        return b;
    }

    private static byte[] Be16(int v) { var b = new byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, (ushort)v); return b; }
    private static byte[] Be32(uint v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, v); return b; }

    /// <summary>moov/mvhd だけを持つ小さな MP4（ftyp → mdat → moov の順。moov が後ろにある機種と同じ並び）。</summary>
    public static byte[] Mp4WithCreated(ulong unixSecs)
    {
        var mvhd = new List<byte> { 0, 0, 0, 0 };
        mvhd.AddRange(Be32((uint)(unixSecs + 2_082_844_800)));
        mvhd.AddRange(new byte[92]);
        return [.. Box("ftyp", "isomisom"u8.ToArray()), .. Box("mdat", new byte[8]), .. Box("moov", Box("mvhd", [.. mvhd]))];
    }

    /// <summary>HEIF（meta の iinf に Exif の項目、iloc でファイルの中の場所、mdat に中身）。iPhone の HEIC と同じ組み方。</summary>
    public static byte[] HeicWithExif(string datetime, string? offset)
    {
        var exifData = (byte[])[.. Be32(6), .. "Exif\0\0"u8.ToArray(), .. Tiff(datetime, offset)];
        var ftyp = Box("ftyp", "heic"u8.ToArray(), Be32(0), "mif1heic"u8.ToArray());
        var hdlr = Box("hdlr", new byte[4], new byte[4], "pict"u8.ToArray(), new byte[12], [0]);
        var infe1 = Box("infe", [2, 0, 0, 0], Be16(1), Be16(0), "hvc1"u8.ToArray(), [0]);
        var infe2 = Box("infe", [2, 0, 0, 0], Be16(2), Be16(0), "Exif"u8.ToArray(), [0]);
        var iinf = Box("iinf", [0, 0, 0, 0], Be16(2), infe1, infe2);
        // iloc の版 1：offset_size=4, length_size=4, base_offset_size=0, index_size=0。中身の場所はあとで埋める
        byte[] Iloc(uint exifAt) => Box("iloc", [1, 0, 0, 0], [0x44, 0x00], Be16(2),
            Be16(1), Be16(0), Be16(0), Be16(1), Be32(0), Be32(0),
            Be16(2), Be16(0), Be16(0), Be16(1), Be32(exifAt), Be32((uint)exifData.Length));
        byte[] Meta(uint exifAt) => Box("meta", [0, 0, 0, 0], hdlr, iinf, Iloc(exifAt));
        var metaLen = Meta(0).Length;
        var exifAt = (uint)(ftyp.Length + metaLen + 8);
        return [.. ftyp, .. Meta(exifAt), .. Box("mdat", exifData)];
    }

    public static byte[] PngWithExif(string datetime, string? offset)
    {
        var tiff = Tiff(datetime, offset);
        var chunk = new List<byte>();
        chunk.AddRange(Be32((uint)tiff.Length));
        chunk.AddRange("eXIf"u8.ToArray());
        chunk.AddRange(tiff);
        chunk.AddRange(Be32(0));
        byte[] sig = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];
        var ihdr = (byte[])[.. Be32(13), .. "IHDR"u8.ToArray(), .. new byte[13], .. Be32(0)];
        return [.. sig, .. ihdr, .. chunk];
    }

    public static byte[] WebpWithExif(string datetime, string? offset)
    {
        var tiff = (byte[])[.. "Exif\0\0"u8.ToArray(), .. Tiff(datetime, offset)];
        var exif = new List<byte>();
        exif.AddRange("EXIF"u8.ToArray());
        var l = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(l, (uint)tiff.Length); exif.AddRange(l);
        exif.AddRange(tiff);
        if (tiff.Length % 2 == 1) exif.Add(0);
        var body = (byte[])[.. "WEBP"u8.ToArray(), .. exif];
        var riff = new byte[8];
        "RIFF"u8.CopyTo(riff);
        BinaryPrimitives.WriteUInt32LittleEndian(riff.AsSpan(4), (uint)body.Length);
        return [.. riff, .. body];
    }

    public static string? Ffmpeg => Media.Ffmpeg.Find(null);

    /// <summary>ノイズの多い JPEG（縮めると大きく小さくなるもの）。ffmpeg がなければ null。</summary>
    public static async Task<byte[]?> NoisyJpegAsync(int w, int h)
    {
        if (Ffmpeg is not { } ff) return null;
        var p = Path.Combine(Path.GetTempPath(), $"noisy-{Guid.NewGuid():N}.jpg");
        var err = await Media.Ffmpeg.RunAsync(ff, ["-f", "lavfi", "-i", $"color=c=gray:s={w}x{h},noise=alls=90:allf=u", "-frames:v", "1", "-q:v", "2", p], TimeSpan.FromSeconds(30));
        if (err is not null) throw new InvalidOperationException(err);
        var b = await File.ReadAllBytesAsync(p);
        File.Delete(p);
        return b;
    }

    /// <summary>JPEG の幅と高さ（SOF を読む）。</summary>
    public static (int W, int H) JpegSize(byte[] b)
    {
        var i = 2;
        while (i + 9 < b.Length)
        {
            if (b[i] != 0xFF) { i++; continue; }
            var m = b[i + 1];
            var len = (b[i + 2] << 8) | b[i + 3];
            if (m is >= 0xC0 and <= 0xC3) return ((b[i + 7] << 8) | b[i + 8], (b[i + 5] << 8) | b[i + 6]);
            i += 2 + len;
        }
        throw new InvalidDataException("JPEG の大きさが見つかりません");
    }

    public static string Sha(byte[] b) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(b));
}
