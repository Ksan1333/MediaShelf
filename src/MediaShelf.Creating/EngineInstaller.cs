using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace MediaShelf.Creating;

/// <summary>この MediaShelf に合う生成エンジンの配布物（engine-package.json。tools\build-engine.ps1 が書き、MediaShelf に埋め込む）。</summary>
/// <param name="Release">添付した Release のタグ（v3.2.0 など）。空なら、手元で作った zip からだけ入れられる。</param>
public sealed record EnginePackage(string Version, string Release, string Asset, string Sha256, long Bytes)
{
    public static EnginePackage? Load()
    {
        using var stream = typeof(EnginePackage).Assembly.GetManifestResourceStream("MediaShelf.Creating.engine-package.json");
        var p = stream is null ? null : JsonSerializer.Deserialize<EnginePackage>(stream, EngineProtocol.Json);
        return p is { Sha256.Length: 64, Asset.Length: > 0 } ? p : null;
    }
}

public readonly record struct InstallStep(string Text, double? Percent);

/// <summary>
/// 生成エンジンを MediaShelf の隣（%LOCALAPPDATA%\MediaShelf\engine）に入れる。
/// 配布物は MediaShelf に埋め込んだ SHA-256 と同じものだけを受け付け、起動して版を確かめてから前のものと入れ替える。
/// </summary>
/// <param name="exe">入れる先の kiln-engine.exe。</param>
public sealed class EngineInstaller(string exe, EnginePackage? package)
{
    const string Repository = "Ksan1333/MediaShelf";

    string Folder => Path.GetDirectoryName(exe)!;

    public EnginePackage? Package => package;

    /// <summary>GitHub CLI の場所（MediaShelf の Release は非公開なので、サインイン済みの gh で取る）。</summary>
    public static string? FindGh()
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI"));
        return folders.Where(Path.IsPathFullyQualified).Select(f => Path.Combine(f.Trim(), "gh.exe")).FirstOrDefault(File.Exists);
    }

    /// <summary>Release から取って入れる。</summary>
    public async Task DownloadAsync(IProgress<InstallStep>? progress, CancellationToken ct)
    {
        if (package is not { Release.Length: > 0 }) throw new EngineException("この MediaShelf に合う生成エンジンは、まだ配布されていません");
        var gh = FindGh() ?? throw new EngineException("GitHub CLI（gh）が見つかりません。配布物の zip を手で取り、「手元の zip から入れる」を使ってください");
        var temp = Directory.CreateTempSubdirectory("mediashelf-engine-").FullName;
        try
        {
            var info = new ProcessStartInfo(gh) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var a in (string[])["release", "download", package.Release, "--repo", Repository, "--pattern", package.Asset, "--dir", temp])
                info.ArgumentList.Add(a);
            using var p = Process.Start(info) ?? throw new EngineException("GitHub CLI を起動できませんでした");
            var error = p.StandardError.ReadToEndAsync(ct);
            var file = new FileInfo(Path.Combine(temp, package.Asset));
            try
            {
                while (!p.HasExited)
                {
                    file.Refresh();
                    progress?.Report(new("ダウンロードしています", file.Exists && package.Bytes > 0 ? Math.Min(99, file.Length * 100.0 / package.Bytes) : null));
                    await Task.Delay(300, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
                throw;
            }
            if (p.ExitCode != 0) throw new EngineException("ダウンロードできませんでした: " + (await error.ConfigureAwait(false)).Trim());
            await InstallAsync(file.FullName, progress, ct).ConfigureAwait(false);
        }
        finally { TryDelete(temp); }
    }

    /// <summary>手元の zip から入れる。中身が、この MediaShelf 用に作ったものと同じでなければ断る。</summary>
    public async Task InstallAsync(string zip, IProgress<InstallStep>? progress, CancellationToken ct)
    {
        if (package is null) throw new EngineException("この MediaShelf に合う生成エンジンは、まだ配布されていません");
        progress?.Report(new("中身を確かめています", null));
        await using (var stream = File.OpenRead(zip))
            if (!Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)).Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new EngineException("このファイルは、この MediaShelf 用の生成エンジンではありません（SHA-256 が違います）");
        progress?.Report(new("入れています", null));
        var (next, old) = (Folder + ".new", Folder + ".old");
        TryDelete(next);
        TryDelete(old);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(zip, next, ct).ConfigureAwait(false);
            await using (var host = new EngineHost(Path.Combine(next, Path.GetFileName(exe)), next, TimeSpan.Zero))
            {
                var found = await host.VersionAsync(ct).ConfigureAwait(false) ?? throw new EngineException("生成エンジンを起動できませんでした");
                if (found.Protocol != EngineProtocol.Version) throw new EngineException("生成エンジンの版が、この MediaShelf と合いません");
            }
            if (Directory.Exists(Folder)) Directory.Move(Folder, old);
            try { Directory.Move(next, Folder); }
            catch when (Directory.Exists(old))
            {
                Directory.Move(old, Folder);
                throw;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new EngineException("生成エンジンを入れられませんでした: " + e.Message);
        }
        finally
        {
            TryDelete(next);
            TryDelete(old);
        }
    }

    static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
