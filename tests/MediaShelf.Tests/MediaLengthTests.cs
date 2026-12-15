using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text;
using MediaShelf.Reading;

namespace MediaShelf.Tests;

/// <summary>動画の長さと書庫のページ数を、見出しだけ読んで調べる（2026-12-16。ダウンロードの画面の絵の右下）。</summary>
public sealed class MediaLengthTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static byte[] Box(string type, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] U32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] U64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }

    /// <summary>mvhd（版 0: 作成・更新 4 バイトずつ、時間の単位、長さ。版 1: 8 バイトずつ）。</summary>
    private static byte[] MovieHeader(uint scale, ulong length, bool wide = false) => wide
        ? Box("mvhd", [1, 0, 0, 0], U64(0), U64(0), U32(scale), U64(length), new byte[80])
        : Box("mvhd", [0, 0, 0, 0], U32(0), U32(0), U32(scale), U32((uint)length), new byte[80]);

    private static TimeSpan? Length(params byte[][] parts) => MediaLength.OfVideo(new MemoryStream([.. parts.SelectMany(p => p)]));

    [Fact]
    public void Mp4_ReadsTheMovieHeader_WhereverItIs()
    {
        var type = Box("ftyp", "isom"u8.ToArray(), U32(0));
        Assert.Equal(TimeSpan.FromSeconds(221), Length(type, Box("moov", MovieHeader(1000, 221_000)), Box("mdat", new byte[500])));
        // 見出しが最後にあるファイル（中身のあと）、64 ビットの大きさ、64 ビットの長さ
        Assert.Equal(TimeSpan.FromSeconds(728), Length(type, Box("free"), Box("mdat", new byte[70_000]), Box("moov", Box("trak", new byte[40]), MovieHeader(600, 436_800, wide: true))));
        Assert.Equal(TimeSpan.FromSeconds(12.5), Length(type, [.. U32(1), .. "mdat"u8, .. U64(16 + 300), .. new byte[300]], Box("moov", MovieHeader(90_000, 1_125_000))));
        // 大きさ 0（ファイルの最後まで）
        Assert.Equal(TimeSpan.FromSeconds(3), Length(type, [.. U32(0), .. "moov"u8, .. MovieHeader(1000, 3000)]));
    }

    [Fact]
    public void Mp4_InFragments_TakesTheWholeLength()
    {
        var extends = Box("mvex", Box("mehd", [0, 0, 0, 0], U32(90_000)), Box("trex", new byte[24]));
        Assert.Equal(TimeSpan.FromSeconds(90), Length(Box("ftyp", "iso5"u8.ToArray(), U32(0)), Box("moov", MovieHeader(1000, 0), extends)));
        Assert.Equal(TimeSpan.FromSeconds(90), Length(Box("ftyp", "iso5"u8.ToArray(), U32(0)), Box("moov", MovieHeader(1000, uint.MaxValue), extends)));
    }

    private static byte[] Element(uint id, params byte[][] parts)
    {
        var body = parts.SelectMany(p => p).ToArray();
        var name = U32(id).SkipWhile(b => b == 0).ToArray();
        return [.. name, 0x40 | 0, (byte)body.Length, .. body]; // 2 バイトの大きさ
    }

    [Fact]
    public void Matroska_ReadsTheSegmentInfo()
    {
        var header = Element(0x1A45DFA3, Element(0x4282, "webm"u8.ToArray()));
        var length = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(length, 605_250);
        var info = Element(0x1549A966, Element(0x2AD7B1, [0x0F, 0x42, 0x40]), Element(0x4D80, "見本"u8.ToArray()), Element(0x4489, length));
        // Segment の大きさは分からないことがある（全部 1）
        Assert.Equal(TimeSpan.FromMilliseconds(605_250), Length(header, [0x18, 0x53, 0x80, 0x67, 0x01, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], Element(0xEC, new byte[50]), info, Element(0x1F43B675, new byte[20])));
        var single = new byte[4];
        BinaryPrimitives.WriteSingleBigEndian(single, 4_000);
        Assert.Equal(TimeSpan.FromSeconds(4), Length(header, Element(0x18538067, Element(0x1549A966, Element(0x4489, single)))));
    }

    [Fact]
    public void UnknownOrBrokenFiles_AreNull()
    {
        Assert.Null(Length([]));
        Assert.Null(Length("これは動画ではない文章です。"u8.ToArray()));
        Assert.Null(Length(Box("ftyp", "isom"u8.ToArray(), U32(0)), Box("mdat", new byte[100]))); // 見出しがない（途中で切れた）
        Assert.Null(Length(Box("ftyp", "isom"u8.ToArray(), U32(0)), Box("moov", MovieHeader(0, 10)))); // 時間の単位が 0
        Assert.Null(Length(Box("ftyp", "isom"u8.ToArray(), U32(0)), Box("moov", MovieHeader(1, uint.MaxValue - 1)))); // 何年もの長さは壊れている
        Assert.Null(Length([.. U32(0x1A45DFA3), 0xFF]));
        Assert.Null(MediaLength.OfVideo(_temp.Combine("ない.mp4")));
        Assert.Null(MediaLength.PagesOf(_temp.Combine("ない.zip")));
    }

    [Fact]
    public void Pages_CountsOnlyThePictures()
    {
        var path = _temp.Combine("本.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var name in new[] { "01.jpg", "02.webp", "中/03.png", "説明.txt", "空.jpg" })
            {
                using var entry = zip.CreateEntry(name).Open();
                if (name != "空.jpg")
                    entry.Write([1, 2, 3]);
            }
        }
        Assert.Equal(3, MediaLength.PagesOf(path));

        var text = _temp.Combine("文書.zip");
        using (var zip = ZipFile.Open(text, ZipArchiveMode.Create))
        {
            using var entry = zip.CreateEntry("説明.txt").Open();
            entry.Write([1]);
        }
        Assert.Null(MediaLength.PagesOf(text));
        File.WriteAllText(_temp.Combine("壊れた.zip"), "書庫ではない");
        Assert.Null(MediaLength.PagesOf(_temp.Combine("壊れた.zip")));
    }
}
