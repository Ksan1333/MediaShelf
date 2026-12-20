using System.Diagnostics;
using System.IO;
using MediaShelf.App.Services;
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
    [InlineData("tEXt", "文字の記録")]
    [InlineData("eXIf", "撮影の情報")]
    [InlineData("acTL", "動く PNG")]
    public void Picture_WithMoreThanPixels_IsLeftAlone(string chunk, string reason)
    {
        var source = Png(change: png => WithChunk(png, chunk, [1, 2, 3, 4, 5, 6, 7, 8]));
        var result = PictureShrinker.Convert(source, _temp.Combine("残す"));
        Assert.Contains(reason, result.Problem);
        Assert.False(File.Exists(_temp.Combine("残す.webp")));
    }

    private sealed class Now(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
