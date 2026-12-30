using System.Globalization;
using System.IO;
using MediaShelf.Core.Jobs;
using SkiaSharp;

namespace MediaShelf.App.Services;

/// <summary>編集する動画（docs/design/features/edit.md）。</summary>
/// <param name="Width">見えるとおりの縦横（点の形と、向きの印を反映したあと）。</param>
/// <param name="Turns">入っている絵を、見える向きにするまでに右へ 90°回す数。</param>
/// <param name="Rate">1 秒のコマの数。</param>
public sealed record EditVideo(double Seconds, int Width, int Height, int Turns, double Rate, bool HasSound, bool HasSubtitles)
{
    /// <summary>長さ（1/1000 秒）。前後を切る所は、この目盛りで持つ。</summary>
    public int Length => Math.Max(1, (int)Math.Round(Seconds * 1000));

    /// <summary>入っている向きのままの縦横（再生部品が描く向き）。</summary>
    public (int Width, int Height) Stored => Turns % 2 == 0 ? (Width, Height) : (Height, Width);

    internal VideoStreams? Streams { get; init; }

    internal static EditVideo Of(VideoStreams s)
    {
        // 点が正方形でないときは、足りないほうを広げる（再生部品と同じ）
        var (w, h) = s.PixelAspect >= 1 ? ((int)Math.Round(s.Info.Width * s.PixelAspect), s.Info.Height) : (s.Info.Width, (int)Math.Round(s.Info.Height / s.PixelAspect));
        return new(s.Info.Seconds, s.Turns % 2 == 0 ? w : h, s.Turns % 2 == 0 ? h : w, s.Turns, s.Rate, s.Audio.Count > 0, s.Subtitles > 0) { Streams = s };
    }
}

/// <summary>編集した動画から作るもの。</summary>
public enum VideoForm
{
    /// <summary>動画（MP4）。</summary>
    Video,

    Gif,

    /// <summary>1 つの場面の画像（PNG）。</summary>
    Still,
}

/// <param name="LongSide">GIF の長い辺（編集で選んだ大きさのほうが小さければ、そちら）。</param>
/// <param name="At">画像にする場面（1/1000 秒の目盛り）。</param>
public sealed record VideoMake(VideoForm Form, int LongSide = 0, int At = 0)
{
    public string Extension => Form switch { VideoForm.Gif => ".gif", VideoForm.Still => ".png", _ => ".mp4" };
}

/// <summary>
/// 動画の編集（ffmpeg）。元のファイルは読むだけ。
/// 前後を切る所（<see cref="MotionEdit.Skip"/>・<see cref="MotionEdit.Cut"/>）と場面は、1/1000 秒の目盛りで持つ。コマは、出る時刻にいちばん近い目盛りのもの。
/// </summary>
public sealed class VideoEditor(string ffmpeg)
{
    /// <summary>この目盛りのコマから先を使うときの時刻（秒）。</summary>
    public static double TimeOf(int at) => Math.Max(0, (at - 0.5) / 1000);

    /// <summary>これより多いコマは抜く（速くしたときと、GIF）。</summary>
    private const int MostRate = 60, GifRate = 15;

    /// <summary>1 秒の量（ビット）の上限として H.264 に書けるのは、このくらいまで。これより多ければ、上限を付けない。</summary>
    private const double MostBits = 240e6;

    /// <summary>GIF にできる長さ（秒）。長いと、とても重いファイルになる。</summary>
    public const int LongestGif = 30;

    /// <summary>書き出すまでを、進み具合のこの割合とみなす（残りは、終わりまで読めるかの確認）。</summary>
    private const double WritePart = 0.85;

    /// <summary>小さい絵を 1 回の起動で取り出す数（1 枚ずつ起動すると、起動のほうが長くなる）。</summary>
    private const int TilesPerRun = 6;

    private readonly FfmpegTool _ffmpeg = new(ffmpeg);

    /// <summary>編集のために調べる。できなければ理由。</summary>
    public (EditVideo? Video, string? Problem) Open(string path, CancellationToken cancel = default) => _ffmpeg.Look(path, cancel) switch
    {
        null => (null, "動画として読めません"),
        { IsHdr: true } => (null, "HDR の動画は、色が変わるおそれがあるので編集できません"),
        var streams => (EditVideo.Of(streams), null),
    };

    // ---- できあがり ----

    /// <summary>できあがりの長さ（秒）。</summary>
    public static double LengthOf(EditVideo video, PictureEdit edit) => (video.Length - edit.Motion.Skip - edit.Motion.Cut) / 1000d / edit.Motion.Speed;

    /// <summary>できあがりの縦横（動画の形式に合わせて、偶数にそろえる）。</summary>
    public static (int Width, int Height) SizeOf(EditVideo video, PictureEdit edit)
    {
        var crop = CropOf(video, edit);
        var scale = edit.LongSide > 0 ? Math.Min(1, edit.LongSide / (double)Math.Max(crop.Width, crop.Height)) : 1;
        return (Even(crop.Width * scale), Even(crop.Height * scale));
        static int Even(double value) => Math.Max(2, (int)Math.Round(value / 2) * 2);
    }

    private static (int X, int Y, int Width, int Height) CropOf(EditVideo video, PictureEdit edit)
    {
        var crop = edit.CropPixels(video.Width, video.Height);
        return (crop.Left, crop.Top, Math.Max(2, crop.Width / 2 * 2), Math.Max(2, crop.Height / 2 * 2));
    }

    // ---- 書き出す ----

    /// <summary>作って確かめる。できなければ理由（output は、呼んだ側が片付ける）。</summary>
    /// <param name="output">書き出し先（拡張子は見ない）。</param>
    /// <param name="folder">途中の小さいファイルを置く所。</param>
    public string? Make(string source, EditVideo video, PictureEdit edit, VideoMake make, string output, string folder, Action<double>? progress, CancellationToken cancel)
    {
        if (make.Form == VideoForm.Gif && make.LongSide > 0 && (edit.LongSide == 0 || edit.LongSide > make.LongSide))
            edit = edit with { LongSide = make.LongSide };
        var seconds = LengthOf(video, edit);
        if (make.Form == VideoForm.Gif && seconds > LongestGif)
            return $"GIF にできるのは {LongestGif} 秒までです";
        string? problem = null;
        foreach (var steps in Ways(source, video, edit, make, output, Path.Combine(folder, "palette.png")))
        {
            foreach (var arguments in steps)
            {
                problem = _ffmpeg.Run([.. FfmpegTool.Quiet, "-progress", "pipe:1", "-y", .. arguments], t => progress?.Invoke(Math.Clamp(t / seconds, 0, 1) * WritePart), cancel);
                if (problem is not null)
                    break;
            }
            problem = problem is not null ? "書き出せませんでした: " + problem
                : make.Form switch
                {
                    VideoForm.Video => CheckVideo(output, video, edit, seconds, t => progress?.Invoke(WritePart + (Math.Clamp(t / seconds, 0, 1) * (1 - WritePart))), cancel),
                    VideoForm.Gif => CheckGif(output, SizeOf(video, edit), seconds, cancel),
                    _ => CheckStill(output, SizeOf(video, edit)),
                };
            if (problem is null)
                return null;
            JobPause.Checkpoint();
        }
        return problem;
    }

    /// <summary>書き出し方。先のものからためす（GPU で変換できない PC・大きさの動画は、CPU で変換する）。</summary>
    private static IEnumerable<string[][]> Ways(string source, EditVideo video, PictureEdit edit, VideoMake make, string output, string palette)
    {
        string[] input = [.. PartOf(video, edit), "-i", source];
        switch (make.Form)
        {
            case VideoForm.Gif:
                // 色の表を先に作る。1 回で済ませると、表ができるまで全部のコマをメモリに持つ
                var chain = string.Join(',', [.. End(video, edit), .. Filters(video, edit), .. Motion(video, edit, GifRate)]);
                yield return
                [
                    [.. input, "-map", "0:V:0", "-vf", chain + ",palettegen=stats_mode=diff", "-frames:v", "1", "-update", "1", palette],
                    [.. input, "-i", palette, "-lavfi", $"[0:V:0]{chain}[v];[v][1:v]paletteuse=dither=bayer:bayer_scale=5:diff_mode=rectangle", .. FfmpegTool.KeepTimes, "-loop", "0", "-f", "gif", output],
                ];
                break;
            case VideoForm.Still:
                string[] still = ["-i", source, "-map", "0:V:0", "-vf", string.Join(',', [.. Filters(video, edit), .. ToPicture(video)]), "-update", "1", "-f", "image2", "-c:v", "png"];
                yield return [["-ss", FfmpegTool.Number(TimeOf(make.At)), .. still, "-frames:v", "1", output]];
                yield return [["-ss", FfmpegTool.Number(TimeOf(make.At - 1000)), .. still, output]]; // 終わりまで来ていて、ここから先にコマがない: 最後に出たコマ
                break;
            default:
                string[] head = [.. input, "-map", "0:V:0", .. edit.Mute ? [] : new[] { "-map", "0:a?" }, "-map_metadata", "0"];
                if (edit.Motion != MotionEdit.None)
                    head = [.. head, "-map_chapters", "-1"]; // 章の時刻が合わなくなる
                string[] tail = ["-movflags", "+faststart+use_metadata_tags", "-f", "mp4", output]; // 撮影日・位置を残す
                if (edit.Mute && edit with { Mute = false } == PictureEdit.None)
                    yield return [[.. head, "-c:v", "copy", .. tail]]; // 音を消すだけなら、絵はそのまま写す
                string[] filters = ["-vf", string.Join(',', [.. End(video, edit), .. Filters(video, edit), .. Motion(video, edit, MostRate), "format=yuv420p"]), .. FfmpegTool.KeepTimes];
                string[] sound = edit.Mute ? [] : [.. Sound(video, edit)];
                yield return [[.. head, .. filters, "-c:v", "h264_nvenc", "-preset", "p6", "-tune", "hq", "-rc", "vbr", "-cq", "20", "-b:v", "0", .. Limit(video, edit, gpu: true), "-spatial-aq", "1", "-profile:v", "high", .. sound, .. tail]];
                yield return [[.. head, .. filters, "-c:v", "libx264", "-preset", "medium", "-crf", "18", .. Limit(video, edit, gpu: false), .. sound, .. tail]];
                break;
        }
    }

    /// <summary>使う所だけを読む。</summary>
    private static IEnumerable<string> PartOf(EditVideo video, PictureEdit edit)
    {
        var start = TimeOf(edit.Motion.Skip);
        if (edit.Motion.Skip > 0)
            foreach (var word in new[] { "-ss", FfmpegTool.Number(start) })
                yield return word;
        if (edit.Motion.Cut > 0)
            foreach (var word in new[] { "-t", FfmpegTool.Number(TimeOf(video.Length - edit.Motion.Cut) - start) })
                yield return word;
    }

    /// <summary>終わりより後のコマを落とす。「-t」は最初に使うコマから数えるので、1 コマ多く入ることがある。</summary>
    private static IEnumerable<string> End(EditVideo video, PictureEdit edit)
    {
        if (edit.Motion.Cut > 0)
            yield return "trim=end=" + FfmpegTool.Number(TimeOf(video.Length - edit.Motion.Cut) - TimeOf(edit.Motion.Skip));
    }

    /// <summary>絵の直し方（向きの印は、ffmpeg が先に反映している）。</summary>
    private static IEnumerable<string> Filters(EditVideo video, PictureEdit edit)
    {
        if (video.Streams is { IsInterlaced: true })
            yield return "bwdif=mode=send_frame"; // 飛び越し走査のままでは、横じまが残る
        if (video.Streams is { PixelAspect: not 1 })
            yield return Text($"scale={video.Width}:{video.Height}:flags=lanczos,setsar=1");
        if (edit.Turns > 0)
            yield return edit.Turns switch { 1 => "transpose=clock", 2 => "hflip,vflip", _ => "transpose=cclock" };
        if (edit.Flip)
            yield return "hflip";
        var (x, y, width, height) = CropOf(video, edit);
        if ((width, height) != edit.Turned(video.Width, video.Height))
            yield return Text($"crop={width}:{height}:{x}:{y}");
        if (SizeOf(video, edit) is var (w, h) && (w, h) != (width, height))
            yield return Text($"scale={w}:{h}:flags=lanczos,setsar=1"); // 偶数にそろえた分を、点の形で補わせない
    }

    /// <summary>速さと、1 秒のコマの数。</summary>
    private static IEnumerable<string> Motion(EditVideo video, PictureEdit edit, int most)
    {
        if (edit.Motion.Speed != 1)
            yield return "settb=1/90000,setpts=PTS/" + FfmpegTool.Number(edit.Motion.Speed); // 時刻の目盛りが、コマの間隔と同じ動画（AVI）がある
        if (IsTooMany(video, edit, most))
            yield return Text($"fps={most}");
    }

    private static bool IsTooMany(EditVideo video, PictureEdit edit, int most) => video.Rate * edit.Motion.Speed > most * 1.01;

    /// <summary>元の細かいざらつきまで写して、元よりずっと重くならないように、1 秒の量に上限を付ける。</summary>
    private static string[] Limit(EditVideo video, PictureEdit edit, bool gpu)
    {
        if (video.Streams is not { Info: { BitRate: > 0 } from } streams)
            return [];
        var (width, height) = SizeOf(video, edit);
        var rate = video.Rate * edit.Motion.Speed;
        var most = Math.Max(from.BitRate * (from.Codec == "h264" ? 1.5 : 2.2) * edit.Motion.Speed, // H.265 や AV1 と同じ見た目には、もっと要る
            width * (double)height * Math.Min(MostRate, rate) * 0.04); // 元がとても軽くても、これだけは使う
        if (gpu && !IsTooMany(video, edit, MostRate))
            most *= streams.AssumedRate / rate; // GPU の変換は、上限を ffmpeg がみなすコマの数で分けて、1 コマの量にする
        return most > MostBits ? [] : ["-maxrate", Text($"{most / 1000:0}k"), "-bufsize", Text($"{most / 500:0}k")];
    }

    private static IEnumerable<string> Sound(EditVideo video, PictureEdit edit)
    {
        if (edit.Motion.Speed != 1)
            foreach (var word in new[] { "-af", "atempo=" + FfmpegTool.Number(edit.Motion.Speed) }) // 音の高さは変えない
                yield return word;
        foreach (var word in edit.Motion == MotionEdit.None && video.Streams is { } streams && streams.Audio.All(a => a is "aac" or "mp3")
            ? new[] { "-c:a", "copy" } : ["-c:a", "aac", "-aac_coder", "fast", "-b:a", "256k"]) // 標準の計算のしかたは、音によって終わらなくなる
            yield return word;
    }

    /// <summary>画像の色にする。色の決まりが書いていない動画は、再生部品と同じ見なし方で。</summary>
    private static IEnumerable<string> ToPicture(EditVideo video)
    {
        if (video.Streams is { KnowsColors: false, Info: var info } && (info.Width >= 1280 || info.Height > 576))
            yield return "scale=in_color_matrix=bt709";
        yield return "format=rgb24";
    }

    private static string Text(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);

    // ---- できたものを読み直す ----

    private string? CheckVideo(string path, EditVideo video, PictureEdit edit, double seconds, Action<double> progress, CancellationToken cancel)
    {
        if (_ffmpeg.Look(path, cancel) is not { } streams)
            return "できた動画を読み直せませんでした";
        var made = EditVideo.Of(streams);
        if ((made.Width, made.Height) != SizeOf(video, edit) && (made.Width, made.Height) != edit.Turned(video.Width, video.Height)) // 絵をそのまま写したときは、奇数のまま
            return "できた動画の縦横が、編集した内容と合いません";
        // コマの境目と音の区切りで、少しは変わる
        var margin = Math.Min(1, 0.15 + (seconds / 4));
        if (Math.Abs(made.Seconds - seconds) > margin)
            return Text($"できた動画の長さが、編集した内容と合いません（{seconds:0.0} 秒のはずが {made.Seconds:0.0} 秒）");
        if (edit.Mute && made.HasSound)
            return "できた動画に、音が残っています";
        if (!edit.Mute && video.HasSound && !made.HasSound)
            return "できた動画に、音が入っていません。選んだ所に音がないときは「音を消す」にしてください";
        if (_ffmpeg.Play(path, out var last, cancel, progress) is { } error)
            return "できた動画を終わりまで再生できませんでした: " + error;
        return Math.Abs(last - seconds) > margin ? Text($"できた動画が途中で終わっています（{last:0.0} 秒まで）") : null;
    }

    private string? CheckGif(string path, (int Width, int Height) size, double seconds, CancellationToken cancel)
    {
        if (_ffmpeg.Look(path, cancel)?.Info is not { } made)
            return "できた GIF を読み直せませんでした";
        if (_ffmpeg.Play(path, out var last, cancel) is { } error)
            return "できた GIF を終わりまで再生できませんでした: " + error;
        return (made.Width, made.Height) == size && Math.Abs(last - seconds) < 0.3 + (seconds / 10) ? null : "できた GIF の長さか縦横が、編集した内容と合いません";
    }

    private static string? CheckStill(string path, (int Width, int Height) size)
    {
        using var made = File.Exists(path) ? SKBitmap.Decode(path) : null;
        return made is null ? "この場面を取り出せませんでした" : (made.Width, made.Height) == size ? null : "できた画像の縦横が、編集した内容と合いません";
    }

    // ---- 下の帯に並べる小さい絵 ----

    /// <summary>等しい間隔の場面を、小さい絵（青・緑・赤・使わない 1 バイト）で取り出す。取れたものから made に渡す（別のスレッドから届く）。</summary>
    public void ReadTiles(string path, EditVideo video, int count, (int Width, int Height) size, Action<int, byte[]> made, CancellationToken cancel)
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MediaShelf", "frames", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var every = video.Seconds / count;
            string[] near = every > 5 ? ["-noaccurate_seek", "-skip_frame", "nokey"] : []; // 長い動画は、近くのすぐ出せるコマで足りる
            Parallel.ForEach(Enumerable.Range(0, count).Chunk(TilesPerRun), new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = 2 }, part =>
            {
                List<string> arguments = [.. FfmpegTool.Quiet, "-y"];
                foreach (var i in part)
                    arguments.AddRange([.. near, "-ss", FfmpegTool.Number(every * (i + 0.5)), "-i", path]);
                for (var n = 0; n < part.Length; n++)
                    arguments.AddRange(["-map", $"{n}:V:0", "-frames:v", "1", "-fps_mode", "passthrough", "-vf", Text($"scale={size.Width}:{size.Height}:flags=area,format=bgr0"), "-f", "rawvideo", Path.Combine(folder, part[n] + ".raw")]);
                _ffmpeg.Run(arguments, null, cancel);
                foreach (var i in part)
                    if (new FileInfo(Path.Combine(folder, i + ".raw")) is { Exists: true } file && file.Length == size.Width * size.Height * 4L)
                        made(i, File.ReadAllBytes(file.FullName));
            });
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 一時フォルダーなので、残っても Windows が片付ける
            }
        }
    }
}
