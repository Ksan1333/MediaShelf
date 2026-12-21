using System.Diagnostics;
using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Reading;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>容量を減らす変換の中身。動画は、この PC に ffmpeg があるときだけ本物で確かめる。</summary>
public sealed class ShrinkTests : IDisposable
{
    private static readonly string Ffmpeg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".ksanhub\MediaShelf\collect\tools\ffmpeg.exe");
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static void Make(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(Ffmpeg, "-hide_banner -nostdin -loglevel error -y " + arguments) { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static string Describe(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(Ffmpeg, $"-hide_banner -nostdin -i \"{path}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
        return process.StandardError.ReadToEnd();
    }

    [Theory]
    [InlineData(ShrinkKind.Video, "hevc")]
    [InlineData(ShrinkKind.SmallerVideo, "av1")]
    public void Video_IsSmaller_AndKeepsLengthSoundAndInformation(ShrinkKind kind, string codec)
    {
        if (!File.Exists(Ffmpeg))
            return;
        var source = _temp.Combine("架空 の旅.mov");
        Make($"-f lavfi -i testsrc2=s=640x360:r=30:d=4 -f lavfi -i sine=d=4 -c:v libx264 -qp 4 -c:a pcm_s16le -metadata creation_time=2020-05-04T03:02:01Z -metadata location=+35.0+135.0/ -movflags use_metadata_tags \"{source}\"");
        var before = File.ReadAllBytes(source);
        var steps = new List<double>();
        var result = new VideoShrinker(Ffmpeg).Convert(source, _temp.Combine("後"), kind, progress: new Now(steps.Add));
        Assert.Null(result.Problem);
        Assert.Equal((".mp4", new FileInfo(result.Path!).Length), (Path.GetExtension(result.Path), result.Size));
        Assert.True(result.Size < before.Length);
        Assert.Equal(before, File.ReadAllBytes(source));
        Assert.NotEmpty(steps);
        var text = Describe(result.Path!);
        Assert.Contains($"Video: {codec}", text);
        Assert.Contains("640x360", text);
        Assert.Contains("Audio: aac", text); // mp4 に入らない音声だけを変える
        Assert.Contains("2020-05-04T03:02:01", text);
        Assert.Contains("+35.0", text);
    }

    [Fact]
    public void Trial_ConvertsOnlyThePart()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var source = _temp.Combine("長い.mkv");
        Make($"-f lavfi -i testsrc2=s=320x180:r=30:d=12 -c:v libx264 \"{source}\"");
        var result = new VideoShrinker(Ffmpeg).Convert(source, _temp.Combine("試し"), ShrinkKind.Video, (5, 3));
        Assert.Null(result.Problem);
        Assert.Equal(3, FfmpegVideoReader.Parse(Describe(result.Path!))!.Seconds, 0.2);
        using var frame = SKBitmap.Decode(new ToolShrinker(Ffmpeg).Frame(result.Path!, 1, default));
        Assert.Equal((320, 180), (frame.Width, frame.Height));
    }

    [Fact]
    public void BrokenOrUselessVideo_LeavesNothing()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var shrinker = new VideoShrinker(Ffmpeg);
        var text = _temp.Combine("動画ではない.mp4");
        File.WriteAllText(text, "架空");
        Assert.Equal("動画として読めません", shrinker.Convert(text, _temp.Combine("後1"), ShrinkKind.Video).Problem);

        // 見出しの長さより中身が短い（途中で切れた）動画
        var whole = _temp.Combine("元.mp4");
        Make($"-f lavfi -i testsrc2=s=320x180:r=30:d=10 -c:v libx264 -movflags +faststart \"{whole}\"");
        var cut = _temp.Combine("切れた.mp4");
        File.WriteAllBytes(cut, File.ReadAllBytes(whole)[..(int)(new FileInfo(whole).Length / 2)]);
        Assert.NotNull(shrinker.Convert(cut, _temp.Combine("後2"), ShrinkKind.Video).Problem);

        var small = _temp.Combine("もう小さい.mp4");
        Make($"-f lavfi -i testsrc2=s=320x180:r=30:d=3 -c:v libx265 -crf 45 -x265-params log-level=error \"{small}\"");
        Assert.Equal("変換しても小さくなりませんでした", shrinker.Convert(small, _temp.Combine("後3"), ShrinkKind.Video).Problem);
        Assert.Throws<OperationCanceledException>(() => shrinker.Convert(whole, _temp.Combine("後4"), ShrinkKind.Video, cancel: new(true)));
        Assert.Empty(Directory.GetFiles(_temp.Path, "後*"));
    }

    /// <summary>縦の動画も同じ枠に収める。枠より小さいものは、そのまま。縦横は偶数。</summary>
    [Theory]
    [InlineData(3840, 2160, 2560, 1440)]
    [InlineData(2160, 3840, 1440, 2560)]
    [InlineData(4096, 2160, 2560, 1350)]
    [InlineData(1920, 1080, 1920, 1080)]
    [InlineData(2560, 1440, 2560, 1440)]
    [InlineData(5120, 1440, 2560, 720)]
    public void Fit_KeepsTheShape_AndOnlyShrinks(int width, int height, int fitWidth, int fitHeight)
    {
        var fit = new ShrinkFit(2560, 1440);
        Assert.Equal((fitWidth, fitHeight), fit.Apply(width, height));
        Assert.Equal((width, height) != (fitWidth, fitHeight), fit.Shrinks(width, height));
    }

    [Fact]
    public void Saving_IsBigger_WhenFittedToTheScreen()
    {
        var uhd = new VideoInfo(100, 3840, 2160, 25_000_000, "h264");
        Assert.Equal(0, VideoShrinker.ExpectedSaving(uhd, 300, ShrinkKind.Video)); // 4K のままでは 2 割も減らない
        Assert.True(VideoShrinker.ExpectedSaving(uhd, 300, ShrinkKind.Video, new(2560, 1440)) > 100);
        var hd = new VideoInfo(100, 1920, 1080, 24_000_000, "h264");
        Assert.Equal(VideoShrinker.ExpectedSaving(hd, 300, ShrinkKind.Video), VideoShrinker.ExpectedSaving(hd, 300, ShrinkKind.Video, new(2560, 1440)));
    }

    /// <summary>本物の ffmpeg で縮める。向きの印のある縦の動画も、回したあとの絵を枠に収める。</summary>
    [Theory]
    [InlineData(ShrinkKind.Video)]
    [InlineData(ShrinkKind.SmallerVideo)]
    public void Video_FitsTheScreen(ShrinkKind kind)
    {
        if (!File.Exists(Ffmpeg))
            return;
        var wide = _temp.Combine("横.mp4");
        Make($"-f lavfi -i testsrc2=s=640x360:r=30:d=3 -c:v libx264 -qp 4 \"{wide}\"");
        var result = new VideoShrinker(Ffmpeg).Convert(wide, _temp.Combine("横の後"), kind, fit: new(320, 180));
        Assert.Null(result.Problem);
        Assert.Contains("320x180", Describe(result.Path!));

        var tall = _temp.Combine("縦.mp4");
        Make($"-f lavfi -i testsrc2=s=640x360:r=30:d=3 -c:v libx264 -qp 4 -metadata:s:v rotate=90 \"{tall}\"");
        var turned = new VideoShrinker(Ffmpeg).Convert(tall, _temp.Combine("縦の後"), kind, fit: new(320, 180));
        Assert.Null(turned.Problem);
        var text = Describe(turned.Path!);
        Assert.True(text.Contains("180x320") || text.Contains("320x180"), text);

        var small = new VideoShrinker(Ffmpeg).Convert(wide, _temp.Combine("小さい枠の外"), kind, fit: new(2560, 1440));
        Assert.Null(small.Problem);
        Assert.Contains("640x360", Describe(small.Path!)); // 枠より小さいものは、そのまま
    }

    [Fact]
    public void Saving_IsExpectedOnlyForHighBitRates()
    {
        var high = new VideoInfo(100, 1920, 1080, 24_000_000, "h264");
        Assert.Equal(200, VideoShrinker.ExpectedSaving(high, 300, ShrinkKind.Video));
        Assert.True(VideoShrinker.ExpectedSaving(high, 300, ShrinkKind.SmallerVideo) > 200);
        Assert.Equal(0, VideoShrinker.ExpectedSaving(high with { BitRate = 9_000_000 }, 300, ShrinkKind.Video));
    }

    // ---- 画像 ----

    private string Png(SKColorSpace? space = null, Func<byte[], byte[]>? change = null)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(200, 120, SKColorType.Rgba8888, SKAlphaType.Unpremul, space));
        for (var y = 0; y < 120; y++)
            for (var x = 0; x < 200; x++)
                bitmap.SetPixel(x, y, new((byte)x, (byte)(y * 2), (byte)(x ^ y), (byte)(x < 20 ? 0 : x < 40 ? 128 : 255)));
        using var data = bitmap.PeekPixels()!.Encode(new SKPngEncoderOptions(SKPngEncoderFilterFlags.NoFilters, 0))!;
        var path = _temp.Combine(Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, change is null ? data.ToArray()! : change(data.ToArray()!));
        return path;
    }

    /// <summary>見出し（IHDR）のすぐ後ろに塊を足す。</summary>
    private static byte[] WithChunk(byte[] png, string type, byte[] content)
    {
        byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. content];
        var crc = uint.MaxValue;
        foreach (var b in body)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc >> 1) ^ ((crc & 1) * 0xEDB88320);
        }
        static byte[] Big(uint v) => [(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
        return [.. png[..33], .. Big((uint)content.Length), .. body, .. Big(~crc), .. png[33..]];
    }

    [Fact]
    public void Picture_IsTheSame_AndSmaller()
    {
        var source = Png();
        var result = PictureShrinker.Convert(source, _temp.Combine("絵"));
        Assert.Null(result.Problem);
        Assert.True(result.Size < new FileInfo(source).Length);
        using var before = Read(source);
        using var after = Read(result.Path!);
        for (var y = 0; y < 120; y += 7)
            for (var x = 20; x < 200; x += 3)
                Assert.Equal(before.GetPixel(x, y), after.GetPixel(x, y));
        Assert.Equal(0, after.GetPixel(5, 5).Alpha);
    }

    [Fact]
    public void Picture_KeepsTheColorProfile()
    {
        using var wide = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        var source = Png(space: wide);
        using var before = SKCodec.Create(source);
        Assert.False(before.Info.ColorSpace.IsSrgb);
        var result = PictureShrinker.Convert(source, _temp.Combine("色"));
        Assert.Null(result.Problem);
        using var after = SKCodec.Create(result.Path);
        Assert.True(SKColorSpace.Equal(before.Info.ColorSpace, after.Info.ColorSpace));
        Assert.Equal((200, 120), (after.Info.Width, after.Info.Height));
    }

    /// <summary>色を変えず、透明度も掛け合わせずに読む（掛け合わせると、形式ごとに丸めが違う）。</summary>
    private static SKBitmap Read(string path)
    {
        using var codec = SKCodec.Create(path);
        var bitmap = new SKBitmap(new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(bitmap.Info, bitmap.GetPixels()));
        return bitmap;
    }

    [Theory]
    [InlineData("eXIf", "撮影の情報が読めない")]
    [InlineData("acTL", "動く PNG")]
    public void Picture_WithMoreThanPixels_IsLeftAlone(string chunk, string reason)
    {
        var source = Png(change: png => WithChunk(png, chunk, [1, 2, 3, 4, 5, 6, 7, 8]));
        var result = PictureShrinker.Convert(source, _temp.Combine("残す"));
        Assert.Contains(reason, result.Problem);
        Assert.False(File.Exists(_temp.Combine("残す.webp")));
    }

    private static byte[] Text(string key, string value) => [.. System.Text.Encoding.Latin1.GetBytes(key), 0, .. System.Text.Encoding.UTF8.GetBytes(value)];

    /// <summary>向き（1 つ目の表）と撮影日時（EXIF の表）だけの、撮影の情報。</summary>
    private static byte[] Exif(byte orientation) =>
    [
        .. "MM\0*\0\0\0\b"u8, 0, 2, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, orientation, 0, 0, 0x87, 0x69, 0, 4, 0, 0, 0, 1, 0, 0, 0, 38, 0, 0, 0, 0,
        0, 1, 0x90, 0x03, 0, 2, 0, 0, 0, 20, 0, 0, 0, 56, 0, 0, 0, 0, .. "2024:05:06 07:08:09\0"u8,
    ];

    [Fact]
    public void Picture_CarriesItsRecords()
    {
        const string Made = "架空の猫, 雨\nNegative prompt: 犬\nSteps: 20, Sampler: Euler";
        const string Xmp = "<x:xmpmeta xmlns:x='adobe:ns:meta/'>架空</x:xmpmeta>";
        var source = Png(change: png => WithChunk(WithChunk(WithChunk(WithChunk(png, "tEXt", Text("Software", "架空のソフト")), "tEXt", Text("parameters", Made)),
            "iTXt", [.. "XML:com.adobe.xmp"u8, 0, 0, 0, 0, 0, .. System.Text.Encoding.UTF8.GetBytes(Xmp)]), "eXIf", Exif(1)));
        var result = PictureShrinker.Convert(source, _temp.Combine("記録"));
        Assert.Null(result.Problem);
        using (var before = Read(source))
        using (var after = Read(result.Path!))
            Assert.Equal(before.GetPixel(120, 60), after.GetPixel(120, 60));
        Assert.Equal(AiPromptReader.Read(source), AiPromptReader.Read(result.Path!));
        Assert.Equal("架空の猫, 雨", AiPromptReader.Read(result.Path!)!.Prompt);
        using (var stream = File.OpenRead(result.Path!))
            Assert.Equal("架空のソフト", AiPromptReader.ReadTexts(stream)["Software"]);
        Assert.Equal(new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.Zero).ToUnixTimeMilliseconds(), MediaShelf.Remote.Files.MediaInfo.ReadTaken(result.Path!, TimeZoneInfo.Utc)?.AtMs);
        Assert.True(File.ReadAllBytes(result.Path!).AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Xmp)) > 0);
    }

    /// <summary>AI の作り方は、ほかの道具が読む形でも入れる。</summary>
    [Fact]
    public void Picture_MadeByAi_IsReadableByOtherTools()
    {
        const string Graph = "{\"1\":{\"class_type\":\"CLIPTextEncode\",\"inputs\":{\"text\":\"架空の海\"}}}";
        var source = Png(change: png => WithChunk(WithChunk(WithChunk(png, "tEXt", Text("prompt", Graph)), "tEXt", Text("workflow", "{\"nodes\":[]}")), "tEXt", Text("parameters", "架空の猫")));
        var made = PictureShrinker.Convert(source, _temp.Combine("作った絵")).Path!;
        var bytes = File.ReadAllBytes(made).AsSpan();
        Assert.True(bytes.IndexOf(System.Text.Encoding.UTF8.GetBytes("prompt:" + Graph + "\0")) > 0);
        Assert.True(bytes.IndexOf("workflow:{\"nodes\":[]}\0"u8) > 0);
        Assert.True(bytes.IndexOf((byte[])[.. "UNICODE\0"u8, .. System.Text.Encoding.BigEndianUnicode.GetBytes("架空の猫")]) > 0);
        if (Environment.GetEnvironmentVariable("SHRINK_SAMPLE") is { Length: > 0 } keep)
            File.Copy(made, keep, overwrite: true);
    }

    [Fact]
    public void Picture_ThatMayLookTurned_IsLeftAlone() =>
        Assert.Contains("向き", PictureShrinker.Convert(Png(change: png => WithChunk(png, "eXIf", Exif(6))), _temp.Combine("向き")).Problem);

    private sealed class Now(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
