using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Media;

public abstract record LiteStatus
{
    public sealed record Ready(long Size) : LiteStatus;
    /// <summary>作っている（0〜1。長さが分からなければ null）。</summary>
    public sealed record Working(double? Progress) : LiteStatus;
    public sealed record Failed(string Message) : LiteStatus;
}

/// <summary>
/// 動画の低画質版（外出先・モバイル通信のときにスマホで見る用）。MediaRelay の lite.rs を移した。
/// ffmpeg で、長い辺 1280 px まで・映像 約 2 Mbps の H.264・音声 96 kbps の AAC の MP4 を作り、置き場所に置く。元のファイルは変えない。
/// - エンコーダーは GPU のもの（NVENC・Quick Sync・AMF・Media Foundation）を先に試し、だめなら libx264。使えたものを覚える
/// - 一度に作るのは 1 つだけ。別の動画を頼まれたら、前の変換はやめる
/// - 2 分のあいだ進み具合を聞かれなければ（画面を閉じた）、やめる。30 分を超えてもやめる
/// </summary>
public sealed class LiteVideos(string dir)
{
    public const long MaxBytes = 1024L * 1024 * 1024;
    public const long KeepBytes = 800L * 1024 * 1024;
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(120);
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(30);
    private static readonly string[] Encoders = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264"];
    private const string Scale = "scale='min(1280,iw)':'min(1280,ih)':force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuv420p";

    private sealed class Job
    {
        public required string Key;
        public double? Progress = 0;
        public string? Failed;
        public long LastPollTicks = Stopwatch.GetTimestamp();
        public required CancellationTokenSource Cts;
        public Task Task = Task.CompletedTask;
    }

    private readonly Lock _lock = new();
    private Job? _job;
    private string? _encoder;

    public string Dir => dir;

    private static string? KeyOf(string src)
    {
        var info = new FileInfo(src);
        if (!info.Exists) return null;
        var h = SHA256.HashData(Encoding.UTF8.GetBytes($"{src}|{info.Length}|{FileTimes.ToMs(info.LastWriteTimeUtc)}|lite-v1"));
        return Convert.ToHexStringLower(h)[..32];
    }

    /// <summary>この動画から作ったものの場所（元がなければ null）。</summary>
    internal string? MadeFrom(string src) => File.Exists(src) && KeyOf(src) is { } key ? OutPath(key) : null;

    private string OutPath(string key) => Path.Combine(dir, key[..2], key + ".mp4");

    /// <summary>できていれば、その場所。</summary>
    public string? ReadyPath(string src)
    {
        var key = KeyOf(src);
        if (key is null) return null;
        var p = OutPath(key);
        if (!File.Exists(p)) return null;
        Thumbs.TouchIfOld(p);
        return p;
    }

    /// <summary>低画質版の状態を返す。できていなければ作り始める（ffmpeg がなければ失敗）。画面はこれを 1〜2 秒ごとに呼ぶ。</summary>
    public LiteStatus StartOrStatus(string src, string? ffmpeg)
    {
        var key = KeyOf(src);
        if (key is null) return new LiteStatus.Failed("動画を読めません");
        var outPath = OutPath(key);
        if (File.Exists(outPath))
        {
            Thumbs.TouchIfOld(outPath);
            return new LiteStatus.Ready(new FileInfo(outPath).Length);
        }
        lock (_lock)
        {
            if (_job is { } job && job.Key == key)
            {
                Interlocked.Exchange(ref job.LastPollTicks, Stopwatch.GetTimestamp());
                if (job.Failed is { } msg)
                {
                    _job = null; // 次に頼まれたら作り直す
                    return new LiteStatus.Failed(msg);
                }
                if (!job.Task.IsCompleted) return new LiteStatus.Working(job.Progress);
                _job = null;
                return File.Exists(outPath) ? new LiteStatus.Ready(new FileInfo(outPath).Length) : new LiteStatus.Failed("低画質版を作れませんでした");
            }
            // 別の動画を見始めたので、前の変換はやめる（ffmpeg も止まる）
            _job?.Cts.Cancel();
            _job = null;
            if (ffmpeg is null)
                return new LiteStatus.Failed("PC に ffmpeg がないので、低画質版を作れません（PC の MediaShelf の「スマホから見る」で、ffmpeg の場所を決めてください）");
            var j = new Job { Key = key, Cts = new CancellationTokenSource() };
            j.Task = Task.Run(async () =>
            {
                var err = await ConvertAsync(ffmpeg, src, outPath, j);
                if (err is not null) j.Failed = err;
            });
            _job = j;
            return new LiteStatus.Working(0);
        }
    }

    /// <summary>置き場所を上限の中に収める（裏で、まれに動かす）。</summary>
    public int Prune() => Thumbs.PruneDir(dir, MaxBytes, KeepBytes, ".part.mp4");

    private async Task<string?> ConvertAsync(string ff, string src, string outPath, Job job)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        var tmp = Path.ChangeExtension(outPath, ".part.mp4");
        var first = _encoder;
        var order = (first is null ? Array.Empty<string>() : new[] { first }).Concat(Encoders.Where(e => e != first)).ToList();
        var last = "ffmpeg を動かしていません";
        foreach (var enc in order)
        {
            job.Progress = 0;
            var (ok, encoderFailed, message) = await RunFfmpegAsync(ff, src, tmp, enc, job);
            if (ok)
            {
                _encoder = enc;
                File.Move(tmp, outPath, overwrite: true);
                return null;
            }
            if (!encoderFailed)
            {
                TryDelete(tmp);
                return message;
            }
            if (first == enc) _encoder = null;
            last = message;
        }
        TryDelete(tmp);
        return $"この動画を変換できませんでした（{last}）";
    }

    private static void TryDelete(string p)
    {
        try { File.Delete(p); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string[] EncoderArgs(string enc) => enc switch
    {
        "h264_nvenc" => ["-preset", "p4"],
        "h264_qsv" or "libx264" => ["-preset", "veryfast"],
        "h264_amf" => ["-quality", "speed"],
        _ => [],
    };

    /// <summary>戻り値：（できた, エンコーダーが使えなかった（次を試す）, 説明）。</summary>
    private static async Task<(bool Ok, bool EncoderFailed, string Message)> RunFfmpegAsync(string ff, string src, string tmp, string enc, Job job)
    {
        string[] args =
        [
            "-hide_banner", "-nostdin", "-y", "-loglevel", "info", "-nostats", "-progress", "pipe:1", "-i", src,
            "-map", "0:v:0", "-map", "0:a:0?", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", "-vf", Scale, "-c:v", enc,
            .. EncoderArgs(enc),
            "-b:v", "2000k", "-maxrate", "2500k", "-bufsize", "4000k", "-c:a", "aac", "-aac_coder", "fast", "-b:a", "96k", "-ac", "2", "-movflags", "+faststart", "-f", "mp4", tmp,
        ];
        Process? p;
        try { p = Process.Start(Ffmpeg.Command(ff, args)); }
        catch (System.ComponentModel.Win32Exception e) { return (false, false, $"ffmpeg を起動できません: {e.Message}"); }
        if (p is null) return (false, false, "ffmpeg を起動できません");
        using (p)
        {
            long? durationUs = null;
            var tail = new Queue<string>();
            var errTask = Task.Run(async () =>
            {
                while (await p.StandardError.ReadLineAsync() is { } line)
                {
                    if (durationUs is null && ParseDurationUs(line) is long d) durationUs = d;
                    lock (tail)
                    {
                        tail.Enqueue(line);
                        if (tail.Count > 6) tail.Dequeue();
                    }
                }
            });
            var started = Stopwatch.GetTimestamp();
            var moved = false;
            string? stop = null;
            var readTask = p.StandardOutput.ReadLineAsync();
            while (true)
            {
                var done = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(3), job.Cts.Token).ContinueWith(_ => { }, TaskScheduler.Default));
                if (done == readTask)
                {
                    var line = await readTask;
                    if (line is null) break;
                    if (ParseFrames(line) is > 0) moved = true;
                    if (ParseOutTimeUs(line) is long t)
                        job.Progress = durationUs is long d && d > 0 ? Math.Min(t, d) / (double)d : null;
                    readTask = p.StandardOutput.ReadLineAsync();
                }
                if (job.Cts.IsCancellationRequested) stop = "別の動画を見始めたので、低画質版を作るのをやめました";
                else if (Stopwatch.GetElapsedTime(Interlocked.Read(ref job.LastPollTicks)) > IdleLimit) stop = "見ている画面が閉じられたので、低画質版を作るのをやめました";
                else if (Stopwatch.GetElapsedTime(started) > RunLimit) stop = "時間がかかりすぎるので、低画質版を作るのをやめました";
                if (stop is not null)
                {
                    await Ffmpeg.KillAsync(p); // 終わるのを待つ（つかんだままだと、作りかけを消せない）
                    await Task.WhenAny(errTask, Task.Delay(2000));
                    return (false, false, stop);
                }
            }
            await p.WaitForExitAsync();
            await errTask;
            var made = File.Exists(tmp) && new FileInfo(tmp).Length > 0;
            if (p.ExitCode == 0 && made)
            {
                job.Progress = 1;
                return (true, false, "");
            }
            string msg;
            lock (tail) msg = $"{enc}: {string.Join(" / ", tail).Trim()}";
            return (false, !moved, msg);
        }
    }

    /// <summary>ffmpeg の -progress の frame=…（作った映像のコマの数）。</summary>
    internal static long? ParseFrames(string line)
        => line.StartsWith("frame=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(6).Trim(), CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>ffmpeg の -progress の out_time_us=…（古い版は out_time_ms=…。どちらもマイクロ秒）。</summary>
    internal static long? ParseOutTimeUs(string line)
    {
        ReadOnlySpan<char> v;
        if (line.StartsWith("out_time_us=", StringComparison.Ordinal)) v = line.AsSpan(12);
        else if (line.StartsWith("out_time_ms=", StringComparison.Ordinal)) v = line.AsSpan(12);
        else return null;
        return long.TryParse(v.Trim(), CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>ffmpeg の Duration: 00:01:23.45, start: … の長さ（マイクロ秒）。</summary>
    internal static long? ParseDurationUs(string line)
    {
        var t = line.TrimStart();
        if (!t.StartsWith("Duration: ", StringComparison.Ordinal)) return null;
        var hms = t[10..].Split(',')[0].Trim().Split(':');
        if (hms.Length != 3) return null;
        if (!double.TryParse(hms[0], CultureInfo.InvariantCulture, out var h) || !double.TryParse(hms[1], CultureInfo.InvariantCulture, out var m)
            || !double.TryParse(hms[2], CultureInfo.InvariantCulture, out var s)) return null;
        var us = Math.Round((h * 3600 + m * 60 + s) * 1_000_000);
        return us > 0 ? (long)us : null;
    }
}
