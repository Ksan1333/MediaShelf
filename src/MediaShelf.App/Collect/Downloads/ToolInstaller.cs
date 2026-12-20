using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using MediaShelf.App.Services;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// yt-dlp.exe と ffmpeg.exe を公式の配布元（GitHub Releases）から取得し、データフォルダの tools に置く。
/// 配布元が公開している SHA-256 と照合し、一致したものだけを使う。
/// </summary>
public static class ToolInstaller
{
    const string YtDlpUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    const string YtDlpSums = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/SHA2-256SUMS";
    // yt-dlp プロジェクトが yt-dlp 向けに配布している ffmpeg のビルド
    const string FfmpegZip = "ffmpeg-master-latest-win64-gpl.zip";
    const string FfmpegBase = "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest/";

    static readonly HttpClient http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MediaShelf/1.0");
        return c;
    }

    public static string ToolsFolder(string dataFolder) => Path.Combine(dataFolder, "tools");

    /// <summary>yt-dlp の版（yt-dlp --version）。動かせなければ null。</summary>
    public static string? YtDlpVersion(string? exe)
    {
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return null;
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--version")
            { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
            var text = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(15000)) return null;
            return text.Length > 0 ? text : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>yt-dlp.exe を取得して、置いた場所を返す。</summary>
    public static Task<string> InstallYtDlpAsync(string dataFolder, IProgress<string> progress, CancellationToken ct) =>
        InTurnAsync(() => GetYtDlpAsync(dataFolder, progress, ct), ct);

    static async Task<string> GetYtDlpAsync(string dataFolder, IProgress<string> progress, CancellationToken ct)
    {
        var folder = ToolsFolder(dataFolder);
        Directory.CreateDirectory(folder);
        progress.Report("yt-dlp：照合用のハッシュを取得しています…");
        var expected = FindHash(await http.GetStringAsync(YtDlpSums, ct), "yt-dlp.exe")
            ?? throw new InvalidOperationException("配布元のハッシュ一覧に yt-dlp.exe が見つかりません。");
        var temp = Path.Combine(folder, "yt-dlp.exe.download");
        await DownloadAsync(YtDlpUrl, temp, "yt-dlp", progress, ct);
        Verify(temp, expected);
        var target = Path.Combine(folder, "yt-dlp.exe");
        try { File.Move(temp, target, overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 保存中の yt-dlp.exe は置き換えられない（2026-12-01）
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw new InvalidOperationException("yt-dlp を使って保存している最中のため、置き換えられませんでした。保存が終わってから、もう一度押してください。", ex);
        }
        return target;
    }

    /// <summary>ffmpeg.exe（と ffprobe.exe）を取得して、ffmpeg.exe の場所を返す。</summary>
    public static Task<string> InstallFfmpegAsync(string dataFolder, IProgress<string> progress, CancellationToken ct) =>
        InTurnAsync(() => GetFfmpegAsync(dataFolder, progress, ct), ct);

    static async Task<string> GetFfmpegAsync(string dataFolder, IProgress<string> progress, CancellationToken ct)
    {
        var folder = ToolsFolder(dataFolder);
        Directory.CreateDirectory(folder);
        progress.Report("ffmpeg：照合用のハッシュを取得しています…");
        var expected = FindHash(await http.GetStringAsync(FfmpegBase + "checksums.sha256", ct), FfmpegZip)
            ?? throw new InvalidOperationException("配布元のハッシュ一覧に " + FfmpegZip + " が見つかりません。");
        var zip = Path.Combine(folder, FfmpegZip + ".download");
        try
        {
            await DownloadAsync(FfmpegBase + FfmpegZip, zip, "ffmpeg", progress, ct);
            Verify(zip, expected);
            progress.Report("ffmpeg：展開しています…");
            using (var archive = ZipFile.OpenRead(zip))
            {
                foreach (var name in new[] { "ffmpeg.exe", "ffprobe.exe" })
                {
                    var entry = archive.Entries.FirstOrDefault(e =>
                        e.FullName.EndsWith("/bin/" + name, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"配布ファイルの中に {name} が見つかりません。");
                    entry.ExtractToFile(Path.Combine(folder, name), overwrite: true);
                }
            }
            return Path.Combine(folder, "ffmpeg.exe");
        }
        finally
        {
            try { File.Delete(zip); } catch (IOException) { }
        }
    }

    /// <summary>設定・YouTube の画面・文字起こしのどこから頼んでも、同じ名前の途中のファイルに書くので、1 つずつ入れる。</summary>
    static readonly SemaphoreSlim OneAtATime = new(1, 1);

    static async Task<string> InTurnAsync(Func<Task<string>> install, CancellationToken ct)
    {
        await OneAtATime.WaitAsync(ct);
        try { return await install(); }
        finally { OneAtATime.Release(); }
    }

    static async Task DownloadAsync(string url, string path, string name, IProgress<string> progress, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(ct);
            await using var file = File.Create(path);
            var buffer = new byte[81920];
            long done = 0, lastReport = -1;
            int read;
            while ((read = await source.ReadLiveAsync(buffer, ct)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, read), ct);
                done += read;
                var mb = done / (1 << 20);
                if (mb != lastReport)
                {
                    lastReport = mb;
                    progress.Report(total is > 0
                        ? $"{name}：ダウンロード中 {done * 100 / total.Value}%（{mb} / {total.Value >> 20} MB）"
                        : $"{name}：ダウンロード中 {mb} MB");
                }
            }
        }
        catch
        {
            try { File.Delete(path); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>"ハッシュ  ファイル名" 形式の一覧から、指定ファイルのハッシュを探す。</summary>
    internal static string? FindHash(string sums, string fileName)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*', '.', '/').Equals(fileName, StringComparison.OrdinalIgnoreCase))
                return parts[0].ToLowerInvariant();
        }
        return null;
    }

    static void Verify(string path, string expected)
    {
        string actual;
        using (var stream = File.OpenRead(path)) actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        if (actual == expected) return;
        File.Delete(path);
        throw new InvalidOperationException("ダウンロードしたファイルのハッシュが配布元の値と一致しないため、使用を中止しました。");
    }
}
