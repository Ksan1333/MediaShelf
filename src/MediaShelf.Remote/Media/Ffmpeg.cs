using System.Diagnostics;

namespace MediaShelf.Remote.Media;

/// <summary>
/// ffmpeg（HEIC と動画のサムネイル・表示用の JPEG・動画の低画質版・ページを縮めた JPEG を作る）。
/// 設定に場所があればそれを、なければ PATH から探す。黒い窓を出さずに起動する。
/// </summary>
public static class Ffmpeg
{
    private static string ExeName => OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";

    /// <summary>ffmpeg の場所。見つからなければ null。</summary>
    public static string? Find(string? configured)
    {
        var c = configured?.Trim();
        if (!string.IsNullOrEmpty(c)) return File.Exists(c) ? c : null;
        return FindInPath(ExeName);
    }

    internal static string? FindInPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var d in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(d.Trim('"'), name);
                if (File.Exists(p)) return p;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public static ProcessStartInfo Command(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>版（ffmpeg version 7.1-full_build ... の 7.1-full_build）。</summary>
    public static async Task<string?> VersionAsync(string exe)
    {
        try
        {
            using var p = Process.Start(Command(exe, ["-version"]));
            if (p is null) return null;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var first = await p.StandardOutput.ReadLineAsync(cts.Token);
            await p.WaitForExitAsync(cts.Token);
            return first is null ? null : ParseVersion(first.Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or OperationCanceledException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static string ParseVersion(string line)
    {
        const string Prefix = "ffmpeg version ";
        if (!line.StartsWith(Prefix, StringComparison.Ordinal)) return line;
        var rest = line[Prefix.Length..];
        var sp = rest.IndexOf(' ');
        return sp > 0 ? rest[..sp] : rest;
    }

    /// <summary>ffmpeg を動かす。時間がかかりすぎたら止める。失敗したら説明を返す（成功は null）。</summary>
    public static async Task<string?> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        string[] all = ["-hide_banner", "-loglevel", "error", "-nostdin", "-y", .. args];
        Process? p;
        try { p = Process.Start(Command(exe, all)); }
        catch (System.ComponentModel.Win32Exception e) { return $"ffmpeg を起動できません: {e.Message}"; }
        if (p is null) return "ffmpeg を起動できません";
        using (p)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            var err = p.StandardError.ReadToEndAsync(cts.Token);
            var outp = p.StandardOutput.ReadToEndAsync(cts.Token);
            try
            {
                await p.WaitForExitAsync(cts.Token);
                await Task.WhenAll(err, outp);
            }
            catch (OperationCanceledException)
            {
                try { p.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return ct.IsCancellationRequested ? "やめました" : "ffmpeg が時間内に終わりませんでした";
            }
            return p.ExitCode == 0 ? null : $"ffmpeg が失敗しました: {(await err).Trim()}";
        }
    }
}
