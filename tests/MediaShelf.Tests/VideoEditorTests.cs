using System.Diagnostics;
using System.IO;
using MediaShelf.App.Services;
using SkiaSharp;

namespace MediaShelf.Tests;

/// <summary>動画の編集の書き出し（docs/design/features/edit.md）。この PC に ffmpeg があるときだけ、本物で確かめる。</summary>
public sealed class VideoEditorTests : IDisposable
{
    internal static readonly string Ffmpeg = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".ksanhub\MediaShelf\collect\tools\ffmpeg.exe");

    private const int Width = 320, Height = 240;

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    // ---- 見本の動画 ----

    /// <summary>上の半分の明るさがコマの番号（16 + 番号）、左下が 60、右下が 200 の動画（30 コマ/秒）。</summary>
    internal static void Write(string path, double seconds = 4, bool sound = true, string video = "-c:v libx264 -qp 4", string before = "")
    {
        var picture = $"nullsrc=s={Width}x{Height}:r=30:d={seconds},geq=lum='if(lt(Y,{Height / 2}),16+N,if(lt(X,{Width / 2}),60,200))':cb=128:cr=128,format=yuv420p{before}";
        Run($"-f lavfi -i \"{picture}\"" + (sound ? $" -f lavfi -i sine=d={seconds}" : "") + $" {video} -pix_fmt yuv420p" + (sound ? " -c:a aac" : "") + $" \"{path}\"");
    }

    internal static void Run(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(Ffmpeg, "-hide_banner -nostdin -loglevel error -y " + arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true })!;
        var said = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, said);
    }

    private (string Path, EditVideo Video) Sample(string name = "架空 の旅.mp4", Action<string>? write = null)
    {
        var path = _temp.Combine(name);
        (write ?? (p => Write(p)))(path);
        var (video, problem) = new VideoEditor(Ffmpeg).Open(path);
        Assert.Null(problem);
        return (path, video!);
    }

    private (string Path, EditVideo Video) Make(string source, EditVideo video, PictureEdit edit, VideoMake? make = null)
    {
        var folder = Directory.CreateDirectory(_temp.Combine(Guid.NewGuid().ToString("N"))).FullName;
        var output = Path.Combine(folder, "できたもの" + (make?.Extension ?? ".mp4"));
        var before = (File.ReadAllBytes(source), File.GetLastWriteTimeUtc(source));
        List<double> steps = [];
        Assert.Null(new VideoEditor(Ffmpeg).Make(source, video, edit, make ?? new(VideoForm.Video), output, folder, steps.Add, default));
        Assert.Equal(before.Item1, File.ReadAllBytes(source));
        Assert.Equal(before.Item2, File.GetLastWriteTimeUtc(source));
        Assert.All(steps, s => Assert.InRange(s, 0, 1));
        return (output, make?.Form == VideoForm.Still ? video : new VideoEditor(Ffmpeg).Open(output).Video!);
    }

    /// <summary>コマごとの、明るさの面。</summary>
    private List<byte[]> Frames(string path, int width, int height)
    {
        var raw = _temp.Combine(Guid.NewGuid().ToString("N") + ".raw");
        Run($"-i \"{path}\" -map 0:V:0 -fps_mode passthrough -f rawvideo -pix_fmt yuv420p \"{raw}\"");
        return [.. File.ReadAllBytes(raw).Chunk(width * height * 3 / 2).Select(f => f[..(width * height)])];
    }

    /// <summary>コマが出る時刻（秒）。</summary>
    private List<double> Times(string path)
    {
        var text = _temp.Combine(Guid.NewGuid().ToString("N") + ".txt");
        Run($"-i \"{path}\" -map 0:V:0 -c copy -f framecrc \"{text}\"");
        var lines = File.ReadAllLines(text);
        var unit = lines.First(l => l.StartsWith("#tb 0: ", StringComparison.Ordinal))[7..].Split('/').Select(double.Parse).ToList();
        return [.. lines.Where(l => !l.StartsWith('#')).Select(l => long.Parse(l.Split(',')[2]) * unit[0] / unit[1]).Order()];
    }

    private static int At(byte[] frame, int width, int x, int y) => frame[(y * width) + x];

    private static void Near(int wanted, int actual) => Assert.InRange(actual, wanted - 2, wanted + 2);

    // ---- 前後を切る ----

    [Fact]
    public void Trim_KeepsExactlyTheChosenFrames_AndTheSound()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        Assert.Equal((Width, Height, 0, true, 4000), (video.Width, video.Height, video.Turns, video.HasSound, video.Length));
        Assert.Equal(30, video.Rate, 0.01);
        var (path, made) = Make(source, video, new PictureEdit { Motion = new() { Skip = 1000, Cut = 1500 } });
        Assert.Equal(1.5, made.Seconds, 0.05);
        Assert.True(made.HasSound);
        var frames = Frames(path, Width, Height);
        Assert.Equal(45, frames.Count);
        Near(16 + 30, At(frames[0], Width, 100, 40));
        Near(16 + 74, At(frames[^1], Width, 100, 40));
    }

    [Fact]
    public void Speed_ChangesTheLength_AndKeepsTheRateWatchable()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        var (path, fast) = Make(source, video, new PictureEdit { Motion = new() { Speed = 2 } });
        Assert.Equal(2, fast.Seconds, 0.05);
        Assert.Equal(120, Frames(path, Width, Height).Count); // 30 コマ/秒を 2 倍なら 60 コマ/秒で、抜かずに済む
        Assert.True(fast.HasSound);
        var (_, slow) = Make(source, video, new PictureEdit { Motion = new() { Speed = 0.5, Cut = 2000 } });
        Assert.Equal(4, slow.Seconds, 0.05);

        var (smooth, smoothVideo) = Sample("なめらか.mp4", p => Run($"-f lavfi -i testsrc2=s=320x240:r=60:d=2 -c:v libx264 \"{p}\""));
        var (fastPath, _) = Make(smooth, smoothVideo, new PictureEdit { Motion = new() { Speed = 2 } });
        Assert.InRange(Frames(fastPath, Width, Height).Count, 59, 61); // 60 コマ/秒まで
    }

    /// <summary>時刻の目盛りがコマの間隔と同じ動画（AVI）でも、時刻が重ならない。</summary>
    [Theory]
    [InlineData("架空.mp4", 1.5)]
    [InlineData("架空.mp4", 2)]
    [InlineData("架空.avi", 1.5)]
    [InlineData("架空.avi", 0.5)]
    public void Speed_KeepsTheFramesEvenlySpaced(string name, double speed)
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample(name, p => Write(p, 2, sound: false, video: name.EndsWith(".avi", StringComparison.Ordinal) ? "-c:v mpeg4 -q:v 3" : "-c:v libx264"));
        var (path, _) = Make(source, video, new PictureEdit { Motion = new() { Speed = speed } });
        var times = Times(path);
        Assert.Equal(60, times.Count);
        Assert.All(times.Select((t, i) => t - times[0] - (i / 30d / speed)), gap => Assert.InRange(gap, -0.002, 0.002));

        var (gif, _) = Make(source, video, new PictureEdit { Motion = new() { Speed = speed } }, new(VideoForm.Gif, 160));
        Assert.Equal(2 / speed, GifAnimation.Decode(File.ReadAllBytes(gif), int.MaxValue)!.Delays.Sum(d => d.TotalSeconds), 0.15);
    }

    /// <summary>スマホの動画と画面の録画は、コマの間隔がまちまち。</summary>
    [Fact]
    public void UnevenFrames_KeepTheirTimes()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample("揺れる.mp4", p => Run($"-f lavfi -i testsrc2=s=320x240:r=30:d=3 -vf \"settb=1/90000,setpts=PTS+900*sin(N*1.7)\" -fps_mode passthrough -enc_time_base 1/90000 -c:v libx264 \"{p}\""));
        var before = Times(source);
        var after = Times(Make(source, video, new PictureEdit { Flip = true }).Path);
        Assert.Equal(before.Count, after.Count);
        Assert.All(before.Zip(after), t => Assert.Equal(t.First - before[0], t.Second - after[0], 0.001));
    }

    /// <summary>ざらついた重くない動画を、そのまま細かく写すと、元の何倍にもなる。</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(0.5)]
    public void NoisyVideo_DoesNotBecomeMuchHeavier(double speed)
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample("ざらつき.mp4", p => Run($"-f lavfi -i \"testsrc2=s=640x360:r=30:d=8,noise=alls=40:allf=t\" -c:v libx264 -preset veryfast -b:v 1500k -maxrate 1500k -bufsize 1500k \"{p}\""));
        var (path, _) = Make(source, video, new PictureEdit { Flip = true, Motion = new() { Speed = speed } });
        Assert.InRange(new FileInfo(path).Length / (double)new FileInfo(source).Length, 1, 2);
    }

    // ---- 音 ----

    [Fact]
    public void MuteOnly_CopiesThePictureAsItIs()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        var (path, made) = Make(source, video, new PictureEdit { Mute = true });
        Assert.False(made.HasSound);
        Assert.Equal(4, made.Seconds, 0.05);
        var (before, after) = (Frames(source, Width, Height), Frames(path, Width, Height));
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before[60], after[60]);
    }

    [Fact]
    public void Mute_WorksWithTheOtherEdits_AndSoundOfOtherKindsIsConverted()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample("架空.mkv", p => Run($"-f lavfi -i testsrc2=s=320x240:r=30:d=2 -f lavfi -i sine=d=2 -c:v mpeg4 -c:a libvorbis \"{p}\""));
        Assert.False(Make(source, video, new PictureEdit { Mute = true, Turns = 1 }).Video.HasSound);
        Assert.False(Make(source, video, new PictureEdit { Mute = true }).Video.HasSound);
        Assert.True(Make(source, video, new PictureEdit { Turns = 1 }).Video.HasSound);
    }

    // ---- 切り抜き・向き・大きさ ----

    [Fact]
    public void CropAndTurn_TakeThePartTheFrameShows()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        // 右へ回すと、左下（60）が左上、右下（200）が左下に来る。その左半分を切り抜く
        var edit = PictureEdit.None.Turn(1) with { Crop = new(0, 0, 0.5, 1) };
        var (path, made) = Make(source, video, edit);
        Assert.Equal((120, 320), (made.Width, made.Height));
        var frame = Frames(path, 120, 320)[0];
        Near(60, At(frame, 120, 60, 60));
        Near(200, At(frame, 120, 60, 260));
        // 左右反転も
        var (flippedPath, _) = Make(source, video, PictureEdit.None.Mirror());
        var flipped = Frames(flippedPath, Width, Height)[0];
        Near(200, At(flipped, Width, 40, 200));
        Near(60, At(flipped, Width, 280, 200));
    }

    [Fact]
    public void Size_IsSmaller_AndEven()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        Assert.Equal((100, 76), VideoEditor.SizeOf(video, new PictureEdit { LongSide = 100 })); // 75 は偶数にそろえる
        Assert.Equal((Width, Height), VideoEditor.SizeOf(video, new PictureEdit { LongSide = 1080 })); // 小さい動画は広げない
        var (_, made) = Make(source, video, new PictureEdit { LongSide = 100, Crop = new(0.1, 0.1, 0.51, 0.333) });
        Assert.Equal(VideoEditor.SizeOf(video, new PictureEdit { LongSide = 100, Crop = new(0.1, 0.1, 0.51, 0.333) }), (made.Width, made.Height));
    }

    /// <summary>GPU の変換は幅 4096 まで。</summary>
    [Fact]
    public void TooWideForTheGpu_IsMadeByTheCpu()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample("横長.mp4", p => Run($"-f lavfi -i testsrc2=s=4800x160:r=30:d=0.5 -c:v libx264 -preset ultrafast \"{p}\""));
        var (_, made) = Make(source, video, new PictureEdit { Flip = true });
        Assert.Equal((4800, 160), (made.Width, made.Height));
    }

    [Theory]
    [InlineData(90, 3)] // ffmpeg は左へ回す角度で書く
    [InlineData(-90, 1)]
    [InlineData(180, 2)]
    public void PhoneVideo_IsEditedAsItLooks(int rotation, int turns)
    {
        if (!File.Exists(Ffmpeg))
            return;
        var plain = _temp.Combine("元.mp4");
        Write(plain, 2);
        var (source, video) = Sample("縦の動画.mp4", p => Run($"-display_rotation {rotation} -i \"{plain}\" -c copy \"{p}\""));
        var sideways = turns % 2 == 1;
        Assert.Equal((turns, sideways ? Height : Width, sideways ? Width : Height), (video.Turns, video.Width, video.Height));
        Assert.Equal((Width, Height), video.Stored);
        var (path, made) = Make(source, video, new PictureEdit { Motion = new() { Skip = 500 } });
        Assert.Equal((video.Width, video.Height, 0), (made.Width, made.Height, made.Turns)); // 絵のほうを回し、印は残さない
        // 左下（60）が来る角
        var frame = Frames(path, video.Width, video.Height)[0];
        Near(60, turns switch
        {
            1 => At(frame, video.Width, 40, 40),
            2 => At(frame, video.Width, video.Width - 40, 40),
            _ => At(frame, video.Width, video.Width - 40, video.Height - 40),
        });
        // 音を消すだけなら、印ごと写す
        var (_, muted) = Make(source, video, new PictureEdit { Mute = true });
        Assert.Equal((video.Width, video.Height, turns), (muted.Width, muted.Height, muted.Turns));
        // 小さい絵と、この場面の画像も、見える向き
        var tiles = new byte[]?[4];
        new VideoEditor(Ffmpeg).ReadTiles(source, video, tiles.Length, (video.Width / 4, video.Height / 4), (i, bytes) => tiles[i] = bytes, default);
        Assert.All(tiles, t => Assert.NotNull(t));
        var (stillPath, _) = Make(source, video, PictureEdit.None, new(VideoForm.Still, At: 1000));
        using var still = SKBitmap.Decode(stillPath);
        Assert.Equal((video.Width, video.Height), (still.Width, still.Height));
        var corner = turns switch { 1 => (40, 40), 2 => (video.Width - 40, 40), _ => (video.Width - 40, video.Height - 40) };
        Assert.InRange(still.GetPixel(corner.Item1, corner.Item2).Red, 45, 58); // 明るさ 60 は、画像では 51
        var tile = tiles[0]!;
        Assert.InRange(tile[((corner.Item2 / 4 * (video.Width / 4)) + (corner.Item1 / 4)) * 4], 45, 58);
    }

    [Fact]
    public void WidePixels_BecomeSquare()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample("古い DVD.mkv", p => Run($"-f lavfi -i testsrc2=s=720x480:r=30:d=1 -vf setsar=32/27 -c:v libx264 \"{p}\""));
        Assert.Equal((853, 480), (video.Width, video.Height));
        var (_, made) = Make(source, video, new PictureEdit { Flip = true });
        Assert.Equal((852, 480), (made.Width, made.Height));
    }

    // ---- GIF と画像 ----

    [Fact]
    public void Gif_LoopsAndIsSmall_AndTooLongOnesAreRefused()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        var edit = PictureEdit.None.Turn(1) with { Motion = new() { Skip = 1000, Cut = 1000 } };
        var folder = Directory.CreateDirectory(_temp.Combine("gif")).FullName;
        var output = Path.Combine(folder, "made.gif");
        Assert.Null(new VideoEditor(Ffmpeg).Make(source, video, edit, new(VideoForm.Gif, 160), output, folder, null, default));
        var bytes = File.ReadAllBytes(output);
        var gif = GifAnimation.Decode(bytes, int.MaxValue)!;
        Assert.Equal((120, 160), (gif.Width, gif.Height));
        Assert.Equal(2, gif.Delays.Sum(d => d.TotalSeconds), 0.15);
        Assert.InRange(gif.FrameCount, 28, 32); // 1 秒に 15 コマ
        Assert.Equal(0, MotionEditor.LoopOf(bytes));

        Assert.Equal("GIF にできるのは 30 秒までです", new VideoEditor(Ffmpeg).Make(source, video with { Seconds = 40 }, PictureEdit.None, new(VideoForm.Gif, 160), output, folder, null, default));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1567, 47)] // 47 番目のコマは 1.56667 秒
    [InlineData(1568, 48)]
    [InlineData(3967, 119)]
    [InlineData(3999, 119)] // 最後のコマが出たまま、音だけが続いている
    public void Still_IsTheFrameOnTheScreen(int at, int frame)
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        var (path, _) = Make(source, video, PictureEdit.None, new(VideoForm.Still, At: at));
        using var still = SKBitmap.Decode(path);
        Assert.Equal((Width, Height), (still.Width, still.Height));
        Assert.InRange(still.GetPixel(100, 40).Red, (frame * 255 / 219d) - 1.6, (frame * 255 / 219d) + 1.6);
    }

    // ---- 帯の小さい絵 ----

    [Fact]
    public void Tiles_AreEvenlySpaced_AndLongVideosHaveAllOfThem()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var (source, video) = Sample();
        var tiles = new byte[]?[8];
        new VideoEditor(Ffmpeg).ReadTiles(source, video, tiles.Length, (40, 30), (i, bytes) => tiles[i] = bytes, default);
        for (var i = 0; i < tiles.Length; i++) // 0.25 秒から 0.5 秒ごと
            Assert.InRange(tiles[i]![((8 * 40) + 20) * 4], ((7.5 + (i * 15)) * 255 / 219) - 2.5, ((7.5 + (i * 15)) * 255 / 219) + 2.5);

        var (big, bigVideo) = Sample("長い動画.mp4", p => Run($"-f lavfi -i testsrc2=s=160x120:r=10:d=150 -c:v libx264 -preset ultrafast -g 600 \"{p}\"")); // キーフレームは 1 分ごと
        tiles = new byte[]?[24];
        new VideoEditor(Ffmpeg).ReadTiles(big, bigVideo, tiles.Length, (40, 30), (i, bytes) => tiles[i] = bytes, default);
        Assert.All(tiles, t => Assert.NotNull(t));
    }

    // ---- 編集できないもの・調べた結果 ----

    [Fact]
    public void BrokenFiles_SayWhy()
    {
        if (!File.Exists(Ffmpeg))
            return;
        var text = _temp.Combine("動画ではない.mp4");
        File.WriteAllText(text, "架空");
        Assert.Equal("動画として読めません", new VideoEditor(Ffmpeg).Open(text).Problem);
        var (source, video) = Sample();
        var output = _temp.Combine("途中.mp4");
        Assert.Throws<OperationCanceledException>(() => new VideoEditor(Ffmpeg).Make(source, video, PictureEdit.None.Turn(1), new(VideoForm.Video), output, _temp.Path, null, new(true)));
    }

    private static string Described(string video, string more = "") => $"  Duration: 00:01:52.50, start: 0.000000, bitrate: 5000 kb/s\n  Stream #0:0(und): Video: {video}\n{more}  Stream #0:1(und): Audio: aac (LC), 48000 Hz\n";

    [Fact]
    public void Description_IsRead()
    {
        var phone = VideoStreams.Of(Described("h264 (High) (avc1 / 0x31637661), yuv420p(tv, bt709, progressive), 1920x1080 [SAR 1:1 DAR 16:9], 17000 kb/s, 29.97 fps, 30 tbr, 600 tbn (default)",
            "      Side data:\n        displaymatrix: rotation of -90.00 degrees\n"))!;
        Assert.Equal((29.97, 30d, 1d, 1, true, false), (phone.Rate, phone.AssumedRate, phone.PixelAspect, phone.Turns, phone.KnowsColors, phone.IsHdr));
        var edited = EditVideo.Of(phone);
        Assert.Equal((1080, 1920, 1, 112_500), (edited.Width, edited.Height, edited.Turns, edited.Length));

        // 間隔がまちまちな動画
        Assert.Equal((29.98, 29.98), VideoStreams.Of(Described("h264, yuv420p, 640x360, 1100 kb/s, 29.98 fps, 90k tbr, 90k tbn"))! is var uneven ? (uneven.Rate, uneven.AssumedRate) : default);
        Assert.Equal((29.5, 120d), VideoStreams.Of(Described("h264, yuv420p, 640x360, 1100 kb/s, 29.50 fps, 120 tbr, 90k tbn"))! is var odd ? (odd.Rate, odd.AssumedRate) : default);

        // 入れ物に書いてある点の形が先。コマの数がないとき・おかしいときは 30
        var old = VideoStreams.Of(Described("mpeg2video (Main), yuv420p(tv, unknown/bt709/bt709, top first), 720x480 [SAR 8:9 DAR 4:3], SAR 32:27 DAR 16:9, 1k tbr, 1k tbn"))!;
        Assert.Equal((30d, 32d / 27, 0, false, true), (old.Rate, old.PixelAspect, old.Turns, old.KnowsColors, old.IsInterlaced));
        Assert.True(VideoStreams.Of(Described("hevc (Main 10), yuv420p10le(tv, bt2020nc/bt2020/smpte2084), 3840x2160 [SAR 1:1 DAR 16:9], 60 fps, 60 tbr"))!.IsHdr);
        Assert.Equal((720, 540), (EditVideo.Of(VideoStreams.Of(Described("mpeg2video, yuv420p, 720x480 [SAR 8:9 DAR 4:3], 25 fps"))!) is var narrow ? (narrow.Width, narrow.Height) : default)); // 縮めずに、縦を広げる
    }
}
