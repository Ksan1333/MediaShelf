using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MediaShelf.Remote.Files;

namespace MediaShelf.Remote.Media;

/// <summary>
/// wav・flac の曲の軽い版（スマホに保存する用。2026-12-24）。AAC 256 kbps の M4A に作り直し、置き場所に置く。元のファイルは変えない。
/// 作品の曲を続けて頼まれるので、動画（<see cref="LiteVideos"/>）と違って、別の曲を頼まれても前の曲をやめない。作るのは 3 曲ずつで、ほかは待つ。
/// 2 分のあいだ進み具合を聞かれなければ（画面を閉じた）、やめる。
/// </summary>
public sealed class LiteSounds(string dir)
{
    private const int Together = 3;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, LiteJob> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _slots = new(Together, Together);

    public string Dir => dir;

    /// <summary>軽い版を作るファイルか（mp3 などは、もう軽い）。</summary>
    public static bool IsFor(string name) => Path.GetExtension(name).ToLowerInvariant() is ".wav" or ".flac";

    private static string? KeyOf(string src)
    {
        var info = new FileInfo(src);
        if (!info.Exists) return null;
        var h = SHA256.HashData(Encoding.UTF8.GetBytes($"{src}|{info.Length}|{FileTimes.ToMs(info.LastWriteTimeUtc)}|sound-v1"));
        return Convert.ToHexStringLower(h)[..32];
    }

    private string OutPath(string key) => Path.Combine(dir, key[..2], key + ".m4a");

    /// <summary>この曲から作ったものの場所（元がなければ null）。</summary>
    internal string? MadeFrom(string src) => KeyOf(src) is { } key ? OutPath(key) : null;

    /// <summary>できていれば、その場所。</summary>
    public string? ReadyPath(string src)
    {
        if (MadeFrom(src) is not { } made || !File.Exists(made)) return null;
        Thumbs.TouchIfOld(made);
        return made;
    }

    /// <summary>軽い版の状態を返す。できていなければ作り始める。画面はこれを 1 秒ほどごとに呼ぶ。</summary>
    public LiteStatus StartOrStatus(string src, string? ffmpeg)
    {
        if (KeyOf(src) is not { } key) return new LiteStatus.Failed("曲を読めません");
        var made = OutPath(key);
        lock (_lock)
        {
            if (_jobs.TryGetValue(key, out var job))
            {
                job.Asked();
                if (!job.Task.IsCompleted) return new LiteStatus.Working(job.Progress);
                _jobs.Remove(key); // だめだったら、次に頼まれたときに作り直す
                if (job.Failed is { } message) return new LiteStatus.Failed(message);
            }
            if (File.Exists(made))
            {
                Thumbs.TouchIfOld(made);
                return new LiteStatus.Ready(new FileInfo(made).Length);
            }
            if (ffmpeg is null)
                return new LiteStatus.Failed("PC に ffmpeg がないので、曲を小さくできません（PC の MediaShelf の「スマホから見る」で、ffmpeg の場所を決めてください）");
            foreach (var old in _jobs.Where(j => j.Value.Task.IsCompleted && j.Value.IsForgotten).Select(j => j.Key).ToList())
                _jobs.Remove(old);
            var started = new LiteJob();
            started.Task = Task.Run(async () => started.Failed = await MakeAsync(ffmpeg, src, made, started));
            _jobs[key] = started;
            return new LiteStatus.Working(0);
        }
    }

    /// <summary>置き場所を上限の中に収める（裏で、まれに動かす）。</summary>
    public int Prune() => Thumbs.PruneDir(dir, LiteVideos.MaxBytes, LiteVideos.KeepBytes, ".part.m4a");

    private async Task<string?> MakeAsync(string ffmpeg, string src, string made, LiteJob job)
    {
        while (!await _slots.WaitAsync(TimeSpan.FromSeconds(3)))
            if (job.IsForgotten) return LiteJob.Closed;
        var part = Path.ChangeExtension(made, ".part.m4a");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(made)!);
            var (ok, message) = await job.RunAsync(ffmpeg,
            [
                "-i", src, "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1",
                "-af", "aformat=sample_rates=48000|44100", "-c:a", "aac", "-aac_coder", "fast", "-b:a", "256k", "-movflags", "+faststart", "-f", "mp4",
            ], part);
            if (!ok) return message is LiteJob.Closed ? message : $"この曲を小さくできませんでした（{message}）";
            File.Move(part, made, overwrite: true);
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"この曲を小さくできませんでした（{e.Message}）"; }
        finally
        {
            _slots.Release();
            try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // 残っても、片付けで消える
        }
    }
}

/// <summary>ffmpeg で作っている 1 つ（進み具合と、最後に聞かれた時刻）。</summary>
internal sealed class LiteJob
{
    public const string Closed = "見ている画面が閉じられたので、作るのをやめました";
    private static readonly TimeSpan IdleLimit = TimeSpan.FromSeconds(120), RunLimit = TimeSpan.FromMinutes(30);
    private long _asked = Stopwatch.GetTimestamp();

    public double? Progress { get; private set; } = 0;
    public string? Failed { get; set; }
    public Task Task { get; set; } = Task.CompletedTask;

    public void Asked() => Interlocked.Exchange(ref _asked, Stopwatch.GetTimestamp());

    public bool IsForgotten => Stopwatch.GetElapsedTime(Interlocked.Read(ref _asked)) > IdleLimit;

    /// <summary>ffmpeg を動かして made を作る。戻り値：（できた, だめなときの説明）。</summary>
    public async Task<(bool Ok, string Message)> RunAsync(string ffmpeg, IEnumerable<string> args, string made)
    {
        Process? p;
        try { p = Process.Start(Ffmpeg.Command(ffmpeg, ["-hide_banner", "-nostdin", "-y", "-loglevel", "info", "-nostats", "-progress", "pipe:1", .. args, made])); }
        catch (System.ComponentModel.Win32Exception e) { return (false, $"ffmpeg を起動できません: {e.Message}"); }
        if (p is null) return (false, "ffmpeg を起動できません");
        using (p)
        {
            long? length = null;
            var last = "";
            var errors = Task.Run(async () =>
            {
                while (await p.StandardError.ReadLineAsync() is { } line)
                {
                    length ??= LiteVideos.ParseDurationUs(line);
                    if (line.Trim() is { Length: > 0 } said) last = said;
                }
            });
            var started = Stopwatch.GetTimestamp();
            var reading = p.StandardOutput.ReadLineAsync();
            while (true)
            {
                if (await Task.WhenAny(reading, Task.Delay(TimeSpan.FromSeconds(3))) == reading)
                {
                    if (await reading is not { } line) break;
                    if (LiteVideos.ParseOutTimeUs(line) is { } at) Progress = length is > 0 and var all ? Math.Min(at, all) / (double)all : null;
                    reading = p.StandardOutput.ReadLineAsync();
                }
                if (!IsForgotten && Stopwatch.GetElapsedTime(started) < RunLimit) continue;
                await Ffmpeg.KillAsync(p); // 終わるのを待つ（つかんだままだと、作りかけを消せない）
                await Task.WhenAny(errors, Task.Delay(2000));
                return (false, IsForgotten ? Closed : "時間がかかりすぎるので、やめました");
            }
            await p.WaitForExitAsync();
            await errors;
            return p.ExitCode == 0 && File.Exists(made) && new FileInfo(made).Length > 0 ? (true, "") : (false, last);
        }
    }
}
