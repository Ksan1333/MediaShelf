using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.App.AiTagging;

namespace MediaShelf.App.Services;

/// <summary>動画の長さ（秒）・縦横・ビットレート・形式（「h264」など）。</summary>
public sealed record VideoInfo(double Seconds, int Width, int Height, long BitRate, string Codec)
{
    public string BitRateText => BitRate >= 10_000_000 ? $"{BitRate / 1e6:0} Mbps" : $"{BitRate / 1e6:0.0} Mbps";

    public string CodecText => Codec switch { "h264" => "H.264", "hevc" => "H.265", "av1" => "AV1", "vp9" => "VP9", "vp8" => "VP8", "prores" => "ProRes", _ => Codec.ToUpperInvariant() };
}

/// <summary>動画を読む（テスト・見本の画面では偽物に替える）。元のファイルは読むだけ。</summary>
public interface IVideoReader
{
    /// <summary>動画でない・壊れていて読めないなら null。</summary>
    VideoInfo? Probe(string path, CancellationToken cancel);

    /// <summary>その秒のコマ（<see cref="OnnxImageEmbedder.Size"/> 四方に縮めた RGB）。取り出せなかったものは null。</summary>
    IReadOnlyList<byte[]?> Frames(string path, IReadOnlyList<double> seconds, CancellationToken cancel);
}

/// <summary>ffmpeg を窓を出さずに動かして読む（「集める」の道具をそのまま使う）。</summary>
public sealed partial class FfmpegVideoReader(string ffmpeg) : IVideoReader
{
    /// <summary>1 回の起動で取り出すコマの数（コマごとに起動すると、起動のほうが長くなる）。</summary>
    private const int FramesPerRun = 10;

    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(3);

    public VideoInfo? Probe(string path, CancellationToken cancel) => Parse(Run(["-hide_banner", "-nostdin", "-i", path], cancel));

    /// <summary>「ffmpeg -i」の説明から読む（ffprobe は置いていない人もいる）。</summary>
    public static VideoInfo? Parse(string text)
    {
        if (DurationPattern().Match(text) is not { Success: true } duration)
            return null;
        var seconds = int.Parse(duration.Groups[1].ValueSpan, CultureInfo.InvariantCulture) * 3600
            + int.Parse(duration.Groups[2].ValueSpan, CultureInfo.InvariantCulture) * 60
            + double.Parse(duration.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
        var line = text.Split('\n').FirstOrDefault(l => l.Contains(": Video: ", StringComparison.Ordinal) && !l.Contains("(attached pic)", StringComparison.Ordinal));
        if (seconds <= 0 || line is null || SizePattern().Match(line) is not { Success: true } size)
            return null;
        var rate = RatePattern().Match(line) is { Success: true } own ? own : RatePattern().Match(duration.Groups[4].Value);
        return new(seconds, int.Parse(size.Groups[1].ValueSpan, CultureInfo.InvariantCulture), int.Parse(size.Groups[2].ValueSpan, CultureInfo.InvariantCulture),
            rate.Success ? long.Parse(rate.Groups[1].ValueSpan, CultureInfo.InvariantCulture) * 1000 : 0, CodecPattern().Match(line).Groups[1].Value);
    }

    public IReadOnlyList<byte[]?> Frames(string path, IReadOnlyList<double> seconds, CancellationToken cancel)
    {
        const int Side = OnnxImageEmbedder.Size;
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "MediaShelf", "frames", Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var frames = new byte[]?[seconds.Count];
            Parallel.ForEach(Enumerable.Range(0, seconds.Count).Chunk(FramesPerRun),
                new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 4) }, part =>
                {
                    List<string> arguments = ["-hide_banner", "-nostdin", "-loglevel", "error", "-y"];
                    foreach (var i in part)
                        arguments.AddRange(["-threads", "1", "-ss", seconds[i].ToString("0.###", CultureInfo.InvariantCulture), "-i", path]);
                    for (var n = 0; n < part.Length; n++) // V は表紙の絵を除いた映像
                        arguments.AddRange(["-map", $"{n}:V:0", "-frames:v", "1", "-vf", $"scale={Side}:{Side}:flags=area,format=rgb24", "-f", "rawvideo", Path.Combine(folder, part[n] + ".rgb")]);
                    Run(arguments, cancel);
                    foreach (var i in part)
                        if (new FileInfo(Path.Combine(folder, i + ".rgb")) is { Exists: true, Length: Side * Side * 3 } file)
                            frames[i] = File.ReadAllBytes(file.FullName);
                });
            return frames;
        }
        finally
        {
            try
            {
                Directory.Delete(folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>動かして、標準エラーの文を返す。止めたときは OperationCanceledException。</summary>
    private string Run(IEnumerable<string> arguments, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        Core.Jobs.JobPause.Checkpoint(); // 1 回は数秒なので、始める前に見る
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException("ffmpeg を起動できませんでした");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(Longest);
        using var stop = limit.Token.Register(() =>
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            {
            }
        });
        var text = process.StandardError.ReadToEnd();
        process.WaitForExit();
        cancel.ThrowIfCancellationRequested();
        return text;
    }

    [GeneratedRegex(@"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)(.*)")]
    private static partial Regex DurationPattern();

    [GeneratedRegex(@"[ ,](\d{2,5})x(\d{2,5})\b")]
    private static partial Regex SizePattern();

    [GeneratedRegex(@"(\d+) kb/s")]
    private static partial Regex RatePattern();

    [GeneratedRegex(@": Video: (\w+)")]
    private static partial Regex CodecPattern();
}
