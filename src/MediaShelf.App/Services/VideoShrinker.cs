using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.App.Services;

/// <summary>容量を減らす変換の型。</summary>
public enum ShrinkKind
{
    /// <summary>動画「おすすめ」（H.265）。</summary>
    Video,

    /// <summary>動画「より小さく」（AV1）。</summary>
    SmallerVideo,

    /// <summary>画像「劣化なし」（可逆の WebP）。</summary>
    Picture,
}

/// <summary>
/// 動画を縮める先の大きさ（2026-12-21 ユーザー「4K 動画もあると思うんだけど、ディスプレイ性能的にそこまで描けてない」）。
/// 長い辺と短い辺で比べるので、縦の動画も同じ枠に収まる。枠より小さい動画は、そのまま。
/// </summary>
public readonly record struct ShrinkFit(int Long, int Short)
{
    /// <summary>縮める割合（1 なら縮めない）。</summary>
    private double Scale(int width, int height) =>
        Math.Min(1, Math.Min(Long / (double)Math.Max(width, height), Short / (double)Math.Max(1, Math.Min(width, height))));

    /// <summary>この枠に収めたときの縦横（偶数にそろえる。ffmpeg の式と同じ計算）。</summary>
    public (int Width, int Height) Apply(int width, int height) =>
        Scale(width, height) is var s && s >= 1 ? (width, height) : (Even(width * s), Even(height * s));

    public bool Shrinks(int width, int height) => width > 0 && height > 0 && Scale(width, height) < 1;

    /// <summary>ffmpeg の scale に渡す式（向きの印で回したあとの絵に効くので、縦横を決め打ちしない）。</summary>
    internal string Filter()
    {
        var s = string.Create(CultureInfo.InvariantCulture, $"min(1\\,min({Long}/max(iw\\,ih)\\,{Short}/min(iw\\,ih)))");
        return $"scale=w=trunc(iw*{s}/2)*2:h=trunc(ih*{s}/2)*2:flags=lanczos";
    }

    private static int Even(double value) => Math.Max(2, (int)Math.Floor(value / 2) * 2);

    public override string ToString() => $"{Long}×{Short}";
}

/// <param name="Problem">できなかった理由（できたら null）。元のファイルはどちらでも変えていない。</param>
public sealed record ShrinkResult(string? Path, long Size, string? Problem);

/// <summary>
/// 動画を小さい形式に変換する（docs/design/features/shrink.md）。元は読むだけで、変換したものを別の場所に書き、
/// 終わりまで再生できること・長さ・大きさ・音声の数が元と同じことを確かめてから渡す。
/// </summary>
public sealed partial class VideoShrinker(string ffmpeg)
{
    // 画質の値（2026-12-21 に持ち主が実際に変換して見て決めた）
    private const string HevcGpuQuality = "24", HevcCpuQuality = "22", Av1Quality = "28";

    /// <summary>1 秒の長さのずれまでは同じとみなす（コマの境目で、入れ物の書く長さが少し変わる）。</summary>
    private const double SameLength = 1;

    private static readonly string[] AudioForMp4 = ["aac", "mp3", "ac3", "eac3", "opus", "alac", "flac"];

    /// <summary>変換後のビットレートの見込み（縦横から。実際は絵の細かさで変わる）。</summary>
    public static long ExpectedBitRate(int width, int height, ShrinkKind kind) =>
        (long)(8_000_000 * Math.Pow(width * (double)height / (1920 * 1080), 0.75) * (kind == ShrinkKind.SmallerVideo ? 0.7 : 1));

    /// <summary>減る見込みの大きさ（バイト）。2 割より減らないなら 0（候補に出さない）。</summary>
    /// <param name="fit">縮める先（null なら縦横を変えない）。</param>
    public static long ExpectedSaving(VideoInfo info, long size, ShrinkKind kind, ShrinkFit? fit = null)
    {
        var rate = info.BitRate > 0 ? info.BitRate : (long)(size * 8 / info.Seconds);
        var (width, height) = fit?.Apply(info.Width, info.Height) ?? (info.Width, info.Height);
        var after = ExpectedBitRate(width, height, kind);
        return after > rate * 0.8 ? 0 : (long)(size * (1 - (after / (double)rate)));
    }

    /// <summary>変換して確かめる。できたファイルは、拡張子を付けて output の隣に置く（できなければ残さない）。</summary>
    /// <param name="output">書き出し先（拡張子なし）。</param>
    /// <param name="from">「試しに変換」の始まりの秒と長さ（null なら全部）。</param>
    /// <param name="fit">縮める先（null なら縦横を変えない）。</param>
    public ShrinkResult Convert(string source, string output, ShrinkKind kind, (double Start, double Seconds)? from = null, IProgress<double>? progress = null, CancellationToken cancel = default, ShrinkFit? fit = null)
    {
        var before = Streams.Of(Probe(source, cancel));
        if (before is null)
            return new(null, 0, "動画として読めません");
        if (before.IsHdr)
            return new(null, 0, "HDR の動画は、色が変わるおそれがあるので変換しません");
        var seconds = from?.Seconds ?? before.Info.Seconds;
        var path = output + (before.Subtitles > 0 ? ".mkv" : ".mp4"); // mp4 には入らない字幕がある
        if (fit is { } box && !box.Shrinks(before.Info.Width, before.Info.Height))
            fit = null; // 枠より小さい
        var made = false;
        try
        {
            string? error = null;
            foreach (var encoder in Encoders(kind, before.IsTenBit))
            {
                error = Run(Arguments(source, path, before, encoder, from, fit), t => progress?.Report(Math.Clamp(t / seconds, 0, 1)), cancel);
                if (error is null)
                    break; // GPU で変換できない PC・大きさの動画は、次の CPU で変換する
            }
            if (error is not null)
                return new(null, 0, "変換できませんでした: " + error);
            if (Check(path, before, seconds, fit, cancel) is { } problem)
                return new(null, 0, problem);
            var size = new FileInfo(path).Length;
            if (from is null && size >= new FileInfo(source).Length)
                return new(null, 0, "変換しても小さくなりませんでした");
            made = true;
            return new(path, size, null);
        }
        finally
        {
            if (!made)
                File.Delete(path);
        }
    }

    /// <summary>その秒の絵（PNG）。取り出せなければ null。</summary>
    public byte[]? Frame(string path, double seconds, CancellationToken cancel = default)
    {
        var picture = Path.Combine(Path.GetTempPath(), $"MediaShelf-{Guid.NewGuid():N}.png");
        try
        {
            return Run(["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-ss", seconds.ToString("0.###", CultureInfo.InvariantCulture), "-i", path, "-map", "0:V:0", "-frames:v", "1", picture],
                _ => { }, cancel) is null && File.Exists(picture) ? File.ReadAllBytes(picture) : null;
        }
        finally
        {
            File.Delete(picture);
        }
    }

    private static IEnumerable<string[]> Encoders(ShrinkKind kind, bool tenBit)
    {
        if (kind == ShrinkKind.SmallerVideo)
        {
            yield return ["-c:v", "libsvtav1", "-preset", "6", "-crf", Av1Quality, "-pix_fmt", tenBit ? "yuv420p10le" : "yuv420p"];
            yield break;
        }
        yield return ["-c:v", "hevc_nvenc", "-preset", "p6", "-tune", "hq", "-rc", "vbr", "-cq", HevcGpuQuality, "-b:v", "0", "-spatial-aq", "1", "-pix_fmt", tenBit ? "p010le" : "yuv420p"];
        yield return ["-c:v", "libx265", "-preset", "medium", "-crf", HevcCpuQuality, "-x265-params", "log-level=error", "-pix_fmt", tenBit ? "yuv420p10le" : "yuv420p"];
    }

    private static List<string> Arguments(string source, string path, Streams streams, string[] encoder, (double Start, double Seconds)? from, ShrinkFit? fit)
    {
        static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
        List<string> arguments = ["-hide_banner", "-nostdin", "-loglevel", "error", "-progress", "pipe:1", "-y"];
        if (from is { } part)
            arguments.AddRange(["-ss", Number(part.Start), "-t", Number(part.Seconds)]);
        arguments.AddRange(["-i", source, "-map", "0:V:0", "-map", "0:a?", "-map", "0:s?", "-map_metadata", "0", "-map_chapters", "0", "-fps_mode", "passthrough"]);
        List<string> filters = [];
        if (streams.IsInterlaced)
            filters.Add("bwdif=mode=send_frame"); // H.265・AV1 は、飛び越し走査のままでは横じまが残る
        if (fit is { } box)
            filters.Add(box.Filter());
        if (filters.Count > 0)
            arguments.AddRange(["-vf", string.Join(',', filters)]);
        arguments.AddRange(encoder);
        if (path.EndsWith(".mp4", StringComparison.Ordinal))
            arguments.AddRange(["-tag:v", encoder[1] == "libsvtav1" ? "av01" : "hvc1", "-movflags", "+faststart+use_metadata_tags"]); // 撮影日・位置を残す
        if (path.EndsWith(".mkv", StringComparison.Ordinal))
            arguments.AddRange(["-c:a", "copy", "-c:s", "copy"]);
        else if (streams.Audio.All(a => AudioForMp4.Contains(a)))
            arguments.AddRange(["-c:a", "copy"]);
        else
            arguments.AddRange(["-c:a", "aac", "-aac_coder", "fast", "-b:a", "256k"]); // 標準の twoloop は、音によって計算が終わらなくなる（2026-12-23）
        arguments.Add(path);
        return arguments;
    }

    /// <summary>元と同じものができたか。終わりまで読んで確かめる。だめなら理由。</summary>
    private string? Check(string path, Streams before, double seconds, ShrinkFit? fit, CancellationToken cancel)
    {
        if (Streams.Of(Probe(path, cancel)) is not { } after)
            return "変換したものを再生できませんでした";
        if (Math.Abs(after.Info.Seconds - seconds) > SameLength)
            return $"変換したものの長さが違います（{seconds:0.0} 秒 → {after.Info.Seconds:0.0} 秒）";
        var (w, h) = (after.Info.Width, after.Info.Height);
        var wanted = fit?.Apply(before.Info.Width, before.Info.Height) ?? (before.Info.Width, before.Info.Height);
        if ((w, h) != wanted && (h, w) != wanted) // 向きの印は、変換すると絵のほうを回す
            return "変換したものの縦横が違います";
        if (after.Audio.Count != before.Audio.Count || after.Subtitles != before.Subtitles)
            return "変換したものの音声か字幕の数が違います";
        var last = 0d;
        if (Run(["-hide_banner", "-nostdin", "-loglevel", "error", "-xerror", "-progress", "pipe:1", "-i", path, "-map", "0:v", "-map", "0:a?", "-f", "null", "-"], t => last = t, cancel) is { } error)
            return "変換したものを終わりまで再生できませんでした: " + error;
        return Math.Abs(last - seconds) > SameLength ? $"変換したものが途中で終わっています（{last:0.0} 秒まで）" : null;
    }

    private string Probe(string path, CancellationToken cancel)
    {
        var text = "";
        Start(["-hide_banner", "-nostdin", "-i", path], null, t => text = t, cancel);
        return text;
    }

    /// <summary>動かす。だめなら理由の 1 行。</summary>
    private string? Run(IEnumerable<string> arguments, Action<double> progress, CancellationToken cancel)
    {
        var text = "";
        var code = Start(arguments, progress, t => text = t, cancel);
        return code == 0 ? null : text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"ffmpeg が {code} で終わりました";
    }

    private int Start(IEnumerable<string> arguments, Action<double>? progress, Action<string> errors, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardErrorEncoding = Encoding.UTF8, StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("ffmpeg を起動できませんでした");
        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal; // 変換中もほかの作業を重くしない
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // もう終わっている
        }
        using var stop = cancel.Register(() => Kill(process));
        using var rest = ProcessRest.Follow(process);
        var (at, isStalled) = (0L, false);
        using var stall = StallWatch.Follow(process, () => Interlocked.Read(ref at), () =>
        {
            Volatile.Write(ref isStalled, true);
            Kill(process);
        });
        var text = process.StandardError.ReadToEndAsync(CancellationToken.None);
        while (process.StandardOutput.ReadLine() is { } line)
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var us))
            {
                Interlocked.Exchange(ref at, us);
                progress?.Invoke(us / 1e6);
            }
        process.WaitForExit();
        var said = text.GetAwaiter().GetResult();
        errors(Volatile.Read(ref isStalled) ? "途中で進まなくなったので、止めました" : said);
        cancel.ThrowIfCancellationRequested();
        return process.ExitCode;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            // もう終わっている
        }
    }

    /// <summary>「ffmpeg -i」の説明から読んだ、動画の中身。</summary>
    internal sealed partial record Streams(VideoInfo Info, IReadOnlyList<string> Audio, int Subtitles, bool IsTenBit, bool IsHdr, bool IsInterlaced)
    {
        public static Streams? Of(string text)
        {
            if (FfmpegVideoReader.Parse(text) is not { } info)
                return null;
            var lines = text.Split('\n');
            var video = lines.First(l => l.Contains(": Video: ", StringComparison.Ordinal) && !l.Contains("(attached pic)", StringComparison.Ordinal));
            return new(info, [.. lines.Select(l => AudioPattern().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value)],
                lines.Count(l => l.Contains(": Subtitle: ", StringComparison.Ordinal)),
                TenBitPattern().IsMatch(video), video.Contains("smpte2084", StringComparison.Ordinal) || video.Contains("arib-std-b67", StringComparison.Ordinal),
                video.Contains("top first", StringComparison.Ordinal) || video.Contains("bottom first", StringComparison.Ordinal));
        }

        [GeneratedRegex(@": Audio: (\w+)")]
        private static partial Regex AudioPattern();

        [GeneratedRegex(@"p1[02]([lb]e)?\b")]
        private static partial Regex TenBitPattern();
    }
}
