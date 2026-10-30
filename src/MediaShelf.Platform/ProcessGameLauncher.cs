using System.ComponentModel;
using System.Diagnostics;
using MediaShelf.Games;

namespace MediaShelf.Platform;

/// <summary>
/// ゲームの EXE を起動する（§5.8）。シェルを通さず（UseShellExecute = false）、引数は配列で渡す。
/// 管理者権限が必要な EXE は昇格せず ElevationRequired を返す。起動したプロセスは待たず、終了もさせない。
/// 遊んだ時間（v0.37.0）は、起動したプロセスが終わるまでの時間を測る（子のプロセスは追わない）。
/// </summary>
public sealed class ProcessGameLauncher(Func<ProcessStartInfo, Process?>? start = null) : IGameLauncher
{
    private const int ErrorElevationRequired = 740;
    private readonly Func<ProcessStartInfo, Process?> _start = start ?? Process.Start;

    public LaunchResult Launch(GameLaunch launch, Action<TimeSpan>? exited = null)
    {
        if (!File.Exists(launch.ExePath) || !Directory.Exists(launch.WorkingDirectory))
            return LaunchResult.NotFound;
        var info = new ProcessStartInfo(launch.ExePath)
        {
            UseShellExecute = false,
            WorkingDirectory = launch.WorkingDirectory,
        };
        foreach (var argument in launch.Arguments)
            info.ArgumentList.Add(argument);
        Process? process;
        try
        {
            process = _start(info);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
        {
            return LaunchResult.ElevationRequired;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return LaunchResult.Failed;
        }
        if (process is null)
            return LaunchResult.Started;
        if (exited is null)
        {
            process.Dispose();
            return LaunchResult.Started;
        }
        WatchExit(process, exited);
        return LaunchResult.Started;
    }

    /// <summary>プロセスが終わったら動いていた時間を 1 回だけ渡す（すでに終わっていても渡す）。</summary>
    private static void WatchExit(Process process, Action<TimeSpan> exited)
    {
        var stopwatch = Stopwatch.StartNew();
        var reported = 0;
        void Report()
        {
            if (Interlocked.Exchange(ref reported, 1) != 0)
                return;
            stopwatch.Stop();
            process.Dispose();
            exited(stopwatch.Elapsed);
        }
        try
        {
            process.EnableRaisingEvents = true;
            process.Exited += (_, _) => Report();
            if (process.HasExited)
                Report();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // 追えないプロセス（すぐに終わった・権限がない）は時間を数えない
            if (Interlocked.Exchange(ref reported, 1) == 0)
                process.Dispose();
        }
    }
}
