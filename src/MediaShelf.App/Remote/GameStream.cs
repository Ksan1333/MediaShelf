using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.Remote;

/// <summary>
/// スマホで PC のゲームを遊ぶためのソフト（2026-12-17。ADR 0019・0020）。映像と音を送るのは Sunshine（PC）と Moonlight（スマホ）で、MediaShelf は
/// 入っているかを見て、頼まれたら winget で Sunshine を入れる。入れるときは Windows の許可（UAC）が PC の画面に出る。
/// </summary>
internal static class GameStream
{
    public const string PackageId = "LizardByte.Sunshine", SetupAddress = "https://localhost:47990", ReleasesAddress = "https://github.com/LizardByte/Sunshine/releases";

    private static readonly Lock Gate = new();
    private static Task<string?>? _installing;
    private static string _problem = "";

    /// <summary>Sunshine があるか（テストで差し替える）。</summary>
    internal static Func<bool> Find { get; set; } = () => new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 }
        .Any(f => File.Exists(Path.Combine(Environment.GetFolderPath(f), "Sunshine", "sunshine.exe")));

    /// <summary>winget を動かして、終わりの番号を返す（動かせなければ null。テストで差し替える）。</summary>
    internal static Func<Task<int?>> Run { get; set; } = RunWingetAsync;

    public static bool IsInstalled => Find();

    public static bool IsInstalling => _installing is { IsCompleted: false };

    /// <summary>前に入れようとして、できなかった理由（なければ空）。</summary>
    public static string Problem => IsInstalling || IsInstalled ? "" : _problem;

    /// <summary>Sunshine を入れる。できたら null、できなければ理由。入れている途中なら、それが終わるのを待つ。</summary>
    public static Task<string?> InstallAsync()
    {
        lock (Gate)
        {
            if (!IsInstalling)
            {
                _problem = "";
                _installing = InstallCoreAsync();
            }
            return _installing!;
        }
    }

    private static async Task<string?> InstallCoreAsync()
    {
        if (IsInstalled)
            return null;
        var code = await Run();
        _problem = IsInstalled ? "" : code is null ? "この PC では winget を使えません。Sunshine の配布ページから入れてください"
            : $"Sunshine を入れられませんでした。PC の画面に出る Windows の許可で「はい」を押したか、確かめてください（winget の番号 0x{code:X8}）";
        return _problem.Length > 0 ? _problem : null;
    }

    private static async Task<int?> RunWingetAsync()
    {
        var start = new ProcessStartInfo("winget.exe") { UseShellExecute = false, CreateNoWindow = true };
        // 使用許諾（GPL-3.0）は、頼む前の確認に書いてある
        foreach (var arg in new[] { "install", "--id", PackageId, "--exact", "--source", "winget", "--accept-source-agreements", "--accept-package-agreements" })
            start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;
            await process.WaitForExitAsync();
            return process.ExitCode;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>スマホからの頼みごと（game-ready・game-install）。</summary>
    public static DeskReply Answer(string op)
    {
        if (op == "game-install" && !IsInstalled)
            _ = InstallAsync();
        return new DeskReply(200, new JsonObject { ["sunshine"] = IsInstalled, ["installing"] = IsInstalling, ["problem"] = Problem });
    }
}
