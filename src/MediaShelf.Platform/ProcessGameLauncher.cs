using System.ComponentModel;
using System.Diagnostics;
using MediaShelf.Games;

namespace MediaShelf.Platform;

/// <summary>
/// ゲームの EXE を起動する（§5.8）。シェルを通さず（UseShellExecute = false）、引数は配列で渡す。
/// 管理者権限が必要な EXE は昇格せず ElevationRequired を返す。起動したプロセスは待たず、終了もさせない。
/// </summary>
public sealed class ProcessGameLauncher(Func<ProcessStartInfo, Process?>? start = null) : IGameLauncher
{
    private const int ErrorElevationRequired = 740;
    private readonly Func<ProcessStartInfo, Process?> _start = start ?? Process.Start;

    public LaunchResult Launch(GameLaunch launch)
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
        try
        {
            using var process = _start(info);
            return LaunchResult.Started;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorElevationRequired)
        {
            return LaunchResult.ElevationRequired;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return LaunchResult.Failed;
        }
    }
}
