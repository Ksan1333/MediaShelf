using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.App.Services;

/// <summary>ffmpeg を、窓を出さずに低い優先度で動かす（動画の変換と編集）。計算が進まなくなったら止める。</summary>
internal sealed class FfmpegTool(string exe)
{
    /// <summary>エラーだけを書かせる。</summary>
    public static readonly string[] Quiet = ["-hide_banner", "-nostdin", "-loglevel", "error"];

    /// <summary>コマの出る時刻を変えない。付けないと、間隔がまちまちな動画や速さを変えた動画で、時刻がそろえられてずれる。</summary>
    public static readonly string[] KeepTimes = ["-fps_mode", "passthrough", "-enc_time_base", "filter"];

    /// <summary>秒を渡すときの形。</summary>
    public static string Number(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture);

    /// <summary>動画の中身を調べる。動画として読めなければ null。</summary>
    public VideoStreams? Look(string path, CancellationToken cancel)
    {
        Start(["-hide_banner", "-nostdin", "-i", path], null, out var text, cancel);
        return VideoStreams.Of(text);
    }

    /// <summary>動かす。だめなら理由の 1 行。</summary>
    /// <param name="progress">できた長さ（秒）。引数に「-progress pipe:1」を付けたときに届く。</param>
    public string? Run(IEnumerable<string> arguments, Action<double>? progress, CancellationToken cancel)
    {
        var code = Start(arguments, progress, out var text, cancel);
        return code == 0 ? null : text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? $"ffmpeg が {code} で終わりました";
    }

    /// <summary>終わりまで読めるかを確かめる。だめなら理由の 1 行。</summary>
    /// <param name="last">読めた長さ（秒）。</param>
    public string? Play(string path, out double last, CancellationToken cancel, Action<double>? progress = null)
    {
        var reached = 0d;
        var error = Run([.. Quiet, "-xerror", "-progress", "pipe:1", "-i", path, "-map", "0:v", "-map", "0:a?", "-f", "null", "-"], t =>
        {
            reached = t;
            progress?.Invoke(t);
        }, cancel);
        last = reached;
        return error;
    }

    private int Start(IEnumerable<string> arguments, Action<double>? progress, out string errors, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(exe)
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
        errors = Volatile.Read(ref isStalled) ? "途中で進まなくなったので、止めました" : said;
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
}

/// <summary>「ffmpeg -i」の説明から読んだ、動画の中身。</summary>
internal sealed partial record VideoStreams(VideoInfo Info, IReadOnlyList<string> Audio, int Subtitles, bool IsTenBit, bool IsHdr, bool IsInterlaced)
{
    /// <summary>1 秒のコマの数。</summary>
    public double Rate { get; init; } = 30;

    /// <summary>ffmpeg が、変換するときに 1 秒のコマの数とみなすもの（間隔がまちまちな動画では、Rate と違う）。</summary>
    public double AssumedRate { get; init; } = 30;

    /// <summary>1 点の形（横 ÷ 縦）。</summary>
    public double PixelAspect { get; init; } = 1;

    /// <summary>見える向きにするまでに、右へ 90°回す数（向きの印）。</summary>
    public int Turns { get; init; }

    /// <summary>色の決まり（bt709 など）が書いてある。</summary>
    public bool KnowsColors { get; init; }

    public static VideoStreams? Of(string text)
    {
        if (FfmpegVideoReader.Parse(text) is not { } info)
            return null;
        var lines = text.Split('\n');
        var video = lines.First(l => l.Contains(": Video: ", StringComparison.Ordinal) && !l.Contains("(attached pic)", StringComparison.Ordinal));
        var rates = RatesOf(video);
        return new(info, [.. lines.Select(l => AudioPattern().Match(l)).Where(m => m.Success).Select(m => m.Groups[1].Value)],
            lines.Count(l => l.Contains(": Subtitle: ", StringComparison.Ordinal)),
            TenBitPattern().IsMatch(video), video.Contains("smpte2084", StringComparison.Ordinal) || video.Contains("arib-std-b67", StringComparison.Ordinal),
            video.Contains("top first", StringComparison.Ordinal) || video.Contains("bottom first", StringComparison.Ordinal))
        {
            Rate = rates.Rate, AssumedRate = rates.Assumed, PixelAspect = AspectOf(video), Turns = TurnsOf(text), KnowsColors = ColorsPattern().IsMatch(video),
        };
    }

    private static double Parse(string number) => double.Parse(number, CultureInfo.InvariantCulture);

    private static (double Rate, double Assumed) RatesOf(string video)
    {
        double? Of(string unit) => RatePattern().Matches(video).FirstOrDefault(m => m.Groups[3].Value == unit) is { } m ? Parse(m.Groups[1].Value) * (m.Groups[2].Length > 0 ? 1000 : 1) : null;
        var (average, finest) = (Of("fps"), Of("tbr"));
        var rate = (average ?? finest) is > 0 and <= 480 and var known ? known : 30;
        return (rate, average is < 70 && finest is > 210 ? rate : finest ?? rate); // ffmpeg の av_guess_frame_rate と同じ選び方
    }

    /// <summary>入れ物と中身で違うときは、入れ物のほう（あとに書いてある）。</summary>
    private static double AspectOf(string video) =>
        AspectPattern().Matches(video) is [.., var aspect] && Parse(aspect.Groups[1].Value) is > 0 and var wide && Parse(aspect.Groups[2].Value) is > 0 and var high ? wide / high : 1;

    /// <summary>ffmpeg は、左へ回す角度で書く。</summary>
    private static int TurnsOf(string text) =>
        TurnPattern().Match(text) is { Success: true } turn ? (((int)Math.Round(-Parse(turn.Groups[1].Value) / 90) % 4) + 4) % 4 : 0;

    [GeneratedRegex(@": Audio: (\w+)")]
    private static partial Regex AudioPattern();

    [GeneratedRegex(@"p1[02]([lb]e)?\b")]
    private static partial Regex TenBitPattern();

    [GeneratedRegex(@"([\d.]+)(k?) (fps|tbr)\b")]
    private static partial Regex RatePattern();

    [GeneratedRegex(@"\bSAR (\d+):(\d+)")]
    private static partial Regex AspectPattern();

    [GeneratedRegex(@"display ?matrix: rotation of (-?[\d.]+) degrees", RegexOptions.IgnoreCase)]
    private static partial Regex TurnPattern();

    [GeneratedRegex(@"[(, ](bt709|smpte170m|bt470bg|bt2020n?c|fcc|smpte240m|gbr|ycgco)[,/)]")]
    private static partial Regex ColorsPattern();
}
