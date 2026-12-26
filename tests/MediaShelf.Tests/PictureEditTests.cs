using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.Views;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>画像の編集の中身（docs/design/features/edit.md）: 向き・切り抜き・色・大きさと、撮影の情報。</summary>
public sealed class PictureEditTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static readonly SKColor Red = new(220, 30, 30), Green = new(30, 200, 40), Blue = new(30, 50, 220), White = new(250, 250, 250);

    /// <summary>左上 赤・右上 緑・左下 青・右下 白。</summary>
    private static SKBitmap Quarters(int width = 64, int height = 32, SKColorSpace? space = null)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque, space ?? SKColorSpace.CreateSrgb()));
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.SetPixel(x, y, (x < width / 2, y < height / 2) switch { (true, true) => Red, (false, true) => Green, (true, false) => Blue, _ => White });
        return bitmap;
    }

    private static string Name(SKColor c) => new[] { (Red, "赤"), (Green, "緑"), (Blue, "青"), (White, "白") }
        .MinBy(p => Math.Abs(p.Item1.Red - c.Red) + Math.Abs(p.Item1.Green - c.Green) + Math.Abs(p.Item1.Blue - c.Blue)).Item2;

    private static string Corners(SKBitmap b) =>
        Name(b.GetPixel(b.Width / 5, b.Height / 5)) + Name(b.GetPixel(b.Width * 4 / 5, b.Height / 5)) + Name(b.GetPixel(b.Width / 5, b.Height * 4 / 5)) + Name(b.GetPixel(b.Width * 4 / 5, b.Height * 4 / 5));

    private string Save(string name, SKBitmap bitmap, SKEncodedImageFormat format, Func<byte[], byte[]>? change = null)
    {
        using var data = bitmap.Encode(format, 100);
        var path = _temp.Combine(name);
        File.WriteAllBytes(path, change is null ? data.ToArray() : change(data.ToArray()));
        return path;
    }

    private static EditSource Load(string path)
    {
        var (source, problem) = PictureEditor.Load(path);
        Assert.Null(problem);
        return source!;
    }

    // ---- 撮影の情報の見本 ----

    private const string Maker = "MAKER-SECRET", Thumb = "THUMB-SECRET";

    /// <summary>向き・機種・日時・位置・メーカーの記録・小さい見本の入った EXIF。</summary>
    private static byte[] Exif(ushort orientation, bool little)
    {
        var bytes = new byte[400];
        void S(int at, int v) { if (little) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(at), (ushort)v); else BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(at), (ushort)v); }
        void L(int at, int v) { if (little) BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(at), v); else BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(at), v); }
        void Entry(int at, int tag, int type, int count, int value) { S(at, tag); S(at + 2, type); L(at + 4, count); if (type == 3 && count == 1) S(at + 8, value); else L(at + 8, value); }
        bytes[0] = bytes[1] = (byte)(little ? 'I' : 'M');
        S(2, 42);
        L(4, 8);
        S(8, 4); // IFD0
        Entry(10, 0x0110, 2, 12, 200); // 機種
        Entry(22, 0x0112, 3, 1, orientation);
        Entry(34, 0x8769, 4, 1, 80);
        Entry(46, 0x8825, 4, 1, 140);
        L(58, 170); // 次の IFD（小さい見本）
        S(80, 4); // Exif
        Entry(82, 0x9003, 2, 20, 220);
        Entry(94, 0x927C, 7, Maker.Length, 250);
        Entry(106, 0xA002, 4, 1, 9999);
        Entry(118, 0xA003, 4, 1, 8888);
        S(140, 2); // GPS
        Entry(142, 1, 2, 2, 0);
        bytes[150] = (byte)'N';
        Entry(154, 2, 5, 3, 280);
        S(170, 2); // IFD1
        Entry(172, 0x0201, 4, 1, 320);
        Entry(184, 0x0202, 4, 1, Thumb.Length);
        Encoding.ASCII.GetBytes("Kakuu Cam X").CopyTo(bytes, 200);
        Encoding.ASCII.GetBytes("2026:05:04 03:02:01").CopyTo(bytes, 220);
        Encoding.ASCII.GetBytes(Maker).CopyTo(bytes, 250);
        foreach (var (i, v) in new[] { 35, 1, 40, 1, 30, 1 }.Index())
            L(280 + (i * 4), v);
        Encoding.ASCII.GetBytes(Thumb).CopyTo(bytes, 320);
        return bytes;
    }

    private static byte[] WithExif(byte[] jpeg, byte[] exif)
    {
        byte[] body = [.. "Exif\0\0"u8, .. exif];
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2), .. body, .. jpeg[2..]];
    }

    private static bool Has(byte[] bytes, string text) => bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(text)) >= 0;

    // ---- 向き・切り抜き ----

    [Theory]
    [InlineData(1, "赤緑青白")]
    [InlineData(2, "緑赤白青")]
    [InlineData(3, "白青緑赤")]
    [InlineData(4, "青白赤緑")]
    [InlineData(5, "赤青緑白")]
    [InlineData(6, "青赤白緑")]
    [InlineData(7, "白緑青赤")]
    [InlineData(8, "緑白赤青")]
    public void PhotoTurnedByItsRecord_IsUpright_AndTheRecordIsNotAppliedTwice(int orientation, string corners)
    {
        using var stored = Quarters();
        var path = Save("架空の写真.jpg", stored, SKEncodedImageFormat.Jpeg, b => WithExif(b, Exif((ushort)orientation, little: true)));
        using var source = Load(path);
        Assert.Equal(orientation >= 5 ? (32, 64) : (64, 32), (source.Bitmap.Width, source.Bitmap.Height));
        Assert.Equal(corners, Corners(source.Bitmap));

        // 見えている絵の左上の 4 分の 1 を切り抜く → できたファイルも、その色だけ
        var made = _temp.Combine("できたもの.jpg");
        File.WriteAllBytes(made, PictureEditor.Encode(source, new PictureEdit { Crop = new(0, 0, 0.5, 0.5) }));
        using var again = Load(made);
        Assert.Equal(string.Concat(Enumerable.Repeat(corners[..1], 4)), Corners(again.Bitmap));
    }

    /// <summary>どの順で回し・反転しても、「今見えている絵」を回した・反転したものになる（枠も一緒に動く）。</summary>
    [Fact]
    public void TurnAndMirror_ActOnWhatIsSeen()
    {
        using var picture = new SKBitmap(new SKImageInfo(40, 24, SKColorType.Rgba8888, SKAlphaType.Opaque, SKColorSpace.CreateSrgb()));
        for (var y = 0; y < 24; y++)
            for (var x = 0; x < 40; x++)
                picture.SetPixel(x, y, new((byte)(x * 6), (byte)(y * 10), (byte)((x * y) % 251)));
        var random = new Random(7);
        for (var run = 0; run < 20; run++)
        {
            var edit = new PictureEdit { Crop = new(0.25, 0.125, 0.5, 0.625) };
            for (var step = 0; step < 6; step++)
            {
                using var before = PictureEditor.Render(picture, edit);
                var kind = random.Next(3);
                edit = kind == 0 ? edit.Turn(1) : kind == 1 ? edit.Turn(-1) : edit.Mirror();
                using var after = PictureEditor.Render(picture, edit);
                Assert.Equal(kind == 2 ? (before.Width, before.Height) : (before.Height, before.Width), (after.Width, after.Height));
                for (var y = 0; y < after.Height; y++)
                    for (var x = 0; x < after.Width; x++)
                        Assert.Equal(kind switch
                        {
                            0 => before.GetPixel(y, before.Height - 1 - x),
                            1 => before.GetPixel(before.Width - 1 - y, x),
                            _ => before.GetPixel(before.Width - 1 - x, y),
                        }, after.GetPixel(x, y));
            }
        }
    }

    [Theory]
    [InlineData(4000, 3000, 1920, 1920, 1440)]
    [InlineData(3000, 4000, 1080, 810, 1080)]
    [InlineData(640, 480, 1920, 640, 480)] // 小さい絵は広げない
    [InlineData(5000, 1, 720, 720, 1)]
    public void Size_IsTheLongSide_AndNeverGrows(int width, int height, int side, int w, int h) =>
        Assert.Equal((w, h), new PictureEdit { LongSide = side }.Result(width, height));

    [Fact]
    public void Color_MovesTheRightWay_AndZeroChangesNothing()
    {
        using var picture = Quarters();
        SKColor At(PictureEdit edit, int x, int y)
        {
            using var made = PictureEditor.Render(picture, edit);
            return made.GetPixel(x, y);
        }
        Assert.Equal(Red, At(PictureEdit.None, 2, 2));
        Assert.True(At(new() { Brightness = 40 }, 2, 2).Green > Red.Green);
        Assert.True(At(new() { Contrast = 50 }, 2, 2).Green < Red.Green);
        var gray = At(new() { Saturation = -100 }, 2, 2);
        Assert.InRange(gray.Red - gray.Green, -1, 1);
        Assert.InRange(gray.Red - gray.Blue, -1, 1);
        var warm = At(new() { Warmth = 80 }, 2, 30);
        Assert.True(warm.Red > Blue.Red && warm.Blue < Blue.Blue);
    }

    // ---- 撮影の情報・文字の記録 ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Jpeg_KeepsDateAndPlace_ButNotTheOldThumbnail(bool little)
    {
        using var stored = Quarters();
        var path = Save("架空の旅.jpg", stored, SKEncodedImageFormat.Jpeg, b => WithExif(b, Exif(6, little)));
        Assert.True(Has(File.ReadAllBytes(path), Thumb) && Has(File.ReadAllBytes(path), Maker));
        using var source = Load(path);
        var made = PictureEditor.Encode(source, new PictureEdit { Crop = new(0, 0, 1, 0.5) });
        Assert.False(Has(made, Thumb));
        Assert.False(Has(made, Maker));
        var frame = BitmapDecoder.Create(new MemoryStream(made), BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        var record = (BitmapMetadata)frame.Metadata;
        Assert.Equal((ushort)1, record.GetQuery("/app1/ifd/{ushort=274}"));
        Assert.Equal("Kakuu Cam X", record.GetQuery("/app1/ifd/{ushort=272}"));
        Assert.Equal("2026:05:04 03:02:01", record.GetQuery("/app1/ifd/exif/{ushort=36867}"));
        Assert.Equal((32u, 32u), ((uint)record.GetQuery("/app1/ifd/exif/{ushort=40962}"), (uint)record.GetQuery("/app1/ifd/exif/{ushort=40963}")));
        Assert.Equal("N", record.GetQuery("/app1/ifd/gps/{ushort=1}"));
        Assert.Equal(3, ((ulong[])record.GetQuery("/app1/ifd/gps/{ushort=2}")).Length);
    }

    [Fact]
    public void BrokenExif_IsNotCopied()
    {
        Assert.Null(ExifCopy.ForEdited([], 1, 1));
        Assert.Null(ExifCopy.ForEdited(Encoding.ASCII.GetBytes("II*\0\xff\xff\xff\x7f"), 1, 1));
        var random = new Random(3);
        for (var i = 0; i < 2000; i++)
        {
            var bytes = Exif(6, i % 2 == 0);
            for (var n = 0; n < 6; n++)
                bytes[random.Next(4, 200)] = (byte)random.Next(256);
            _ = ExifCopy.ForEdited(bytes, 1, 1); // 例外にならない
        }
    }

    private static byte[] PngChunk(string type, byte[] content)
    {
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. content];
        var size = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, content.Length);
        var crc = new byte[4];
        var sum = uint.MaxValue;
        foreach (var one in body)
        {
            sum ^= one;
            for (var i = 0; i < 8; i++)
                sum = (sum & 1) != 0 ? 0xEDB88320 ^ (sum >> 1) : sum >> 1;
        }
        BinaryPrimitives.WriteUInt32BigEndian(crc, ~sum);
        return [.. size, .. body, .. crc];
    }

    [Fact]
    public void Png_KeepsTheAiPrompt_TheColorSpace_AndThePixels()
    {
        using var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var picture = Quarters(space: p3);
        var path = Save("架空の生成.png", picture, SKEncodedImageFormat.Png, b =>
            [.. b[..33], .. PngChunk("tEXt", Encoding.Latin1.GetBytes("parameters\0kakuu no umi, Steps: 20")), .. PngChunk("iTXt", Encoding.UTF8.GetBytes("XML:com.adobe.xmp\0\0\0\0\0<x/>")), .. b[33..]]);
        using var source = Load(path);
        var made = PictureEditor.Encode(source, new PictureEdit { Crop = new(0.5, 0, 0.5, 0.5) });
        Assert.True(Has(made, "parameters\0kakuu no umi, Steps: 20"));
        Assert.False(Has(made, "com.adobe.xmp"));
        using var codec = SKCodec.Create(new MemoryStream(made));
        Assert.False(codec.Info.ColorSpace!.IsSrgb);
        using var again = SKBitmap.Decode(codec);
        Assert.Equal((32, 16, Green), (again.Width, again.Height, again.GetPixel(5, 5)));
        // WPF でも開ける（記録の並びと印の検査）
        Assert.Equal(32, BitmapDecoder.Create(new MemoryStream(made), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0].PixelWidth);
    }

    [Fact]
    public void Webp_KeepsTransparency_AndLosslessStaysExact()
    {
        using var picture = new SKBitmap(new SKImageInfo(30, 20, SKColorType.Rgba8888, SKAlphaType.Unpremul, SKColorSpace.CreateSrgb()));
        picture.Erase(new SKColor(200, 100, 50, 128));
        picture.SetPixel(3, 4, new SKColor(1, 2, 3, 255));
        using var pixels = picture.PeekPixels();
        using var data = pixels.Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossless, 75));
        var path = _temp.Combine("架空の絵.webp");
        File.WriteAllBytes(path, data!.ToArray());
        using var source = Load(path);
        var made = _temp.Combine("できたもの.webp");
        File.WriteAllBytes(made, PictureEditor.Encode(source, PictureEdit.None.Mirror()));
        using var again = Load(made);
        Assert.Equal(new SKColor(1, 2, 3, 255), again.Bitmap.GetPixel(26, 4));
        Assert.Equal(128, again.Bitmap.GetPixel(0, 0).Alpha);
    }

    [Fact]
    public void WhatCannotBeEdited_SaysWhy()
    {
        Assert.Equal("ファイルが見つかりません", PictureEditor.Load(_temp.Combine("ない.png")).Problem);
        var text = _temp.Combine("文字.png");
        File.WriteAllText(text, "画像ではない");
        Assert.Equal("画像として読めません", PictureEditor.Load(text).Problem);
        using var picture = Quarters();
        var cut = Save("途中.jpg", picture, SKEncodedImageFormat.Png, b => b[..(b.Length / 2)]);
        Assert.NotNull(PictureEditor.Load(cut).Problem);
        Assert.True(PictureEditor.Supports("架空.JPG"));
        Assert.True(PictureEditor.Supports("架空.gif"));
        Assert.False(PictureEditor.Supports("架空.heic"));
        Assert.Equal(".png", PictureEditor.ExtensionFor("架空.bmp"));
    }

    // ---- 枠 ----

    [Fact]
    public void Frame_StaysInside_AndKeepsItsRatio()
    {
        var random = new Random(11);
        CropGrip[] grips = [CropGrip.Left, CropGrip.Right, CropGrip.Top, CropGrip.Bottom, CropGrip.Left | CropGrip.Top, CropGrip.Right | CropGrip.Top, CropGrip.Left | CropGrip.Bottom, CropGrip.Right | CropGrip.Bottom, CropGrip.All];
        foreach (var aspect in new[] { 0, 0.4, 1, 2.3 })
            for (var i = 0; i < 3000; i++)
            {
                var width = 0.1 + (random.NextDouble() * 0.3);
                var start = new CropArea(random.NextDouble() * 0.5, random.NextDouble() * 0.2, width, aspect > 0 ? width / aspect * 0.5 : 0.3);
                if (aspect > 0)
                    start = start with { Width = width * 0.5 };
                var to = CropFrame.Drag(start, grips[i % grips.Length], (random.NextDouble() * 4) - 2, (random.NextDouble() * 4) - 2, aspect);
                Assert.True(to.X >= -1e-9 && to.Y >= -1e-9 && to.X + to.Width <= 1 + 1e-9 && to.Y + to.Height <= 1 + 1e-9, $"{start} {grips[i % grips.Length]} {aspect} → {to}");
                Assert.True(to.Width > 0.005 && to.Height > 0.005, to.ToString());
                if (aspect > 0)
                    Assert.Equal(aspect, to.Width / to.Height, 6);
            }
        // 右下の角を動かしても、左上は動かない
        var corner = CropFrame.Drag(new(0.2, 0.2, 0.4, 0.4), CropGrip.Right | CropGrip.Bottom, 0.1, 0.3, 1);
        Assert.Equal((0.2, 0.2), (corner.X, corner.Y));
        Assert.Equal(0.7, corner.Width, 6);
    }
}
