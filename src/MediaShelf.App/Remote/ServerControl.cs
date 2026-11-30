using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace MediaShelf.App.Remote;

/// <summary>
/// スマホから見るためのサーバー（<c>MediaShelf.exe --server</c>。常駐してタスクトレイにいる）を、ほかのプロセスから操作する。
/// MediaShelf 本体の設定・Velopack のフック・tools\publish-local.ps1（<c>--server-quit</c>）が使う。
/// サーバーは 1 つだけ動かす（名前付きの Mutex）。前に出す・終わらせるは名前付きのイベントで頼む（プロセスは終了させない）。
/// </summary>
public static class ServerControl
{
    public const string ServerArg = "--server";
    public const string HiddenArg = "--hidden";
    public const string QuitArg = "--server-quit";

    internal const string MutexName = @"Local\MediaShelf.Server";
    internal const string ShowEventName = @"Local\MediaShelf.Server.Show";
    internal const string QuitEventName = @"Local\MediaShelf.Server.Quit";

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "MediaShelf Server";

    /// <summary>サーバーが動いているか。</summary>
    public static bool IsRunning()
    {
        try
        {
            using var mutex = Mutex.OpenExisting(MutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>サーバーを起こす（もう動いていれば、そちらが受け取って何もしない・窓を出す）。</summary>
    public static bool Start(bool hidden)
    {
        if (Environment.ProcessPath is not { } exe)
            return false;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add(ServerArg);
            if (hidden)
                start.ArgumentList.Add(HiddenArg);
            using var _ = Process.Start(start);
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    /// <summary>動いているサーバーに「窓を出して」と頼む（動いていなければ false。起こさない）。</summary>
    public static bool RequestShow() => Signal(ShowEventName);

    /// <summary>MediaShelf 本体（窓のあるほう）が動いているか。</summary>
    public static bool IsAppRunning()
    {
        try
        {
            using var mutex = Mutex.OpenExisting(Services.SingleInstance.DefaultMutexName);
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>「スマホから見る」の窓を出す（サーバーが動いていなければ起こす）。</summary>
    public static bool ShowOrStart() => Signal(ShowEventName) || Start(hidden: false);

    /// <summary>
    /// サーバーに終わってもらい、終わるまで待つ（終わった・動いていなければ true）。
    /// Velopack の更新とアンインストールの前、publish-local.ps1 の入れ替えの前に呼ぶ（動いているとファイルを置き換えられない）。
    /// </summary>
    public static bool Quit(TimeSpan wait)
    {
        if (!Signal(QuitEventName))
            return !IsRunning();
        var until = DateTime.UtcNow + wait;
        while (DateTime.UtcNow < until)
        {
            if (!IsRunning())
                return true;
            Thread.Sleep(200);
        }
        return !IsRunning();
    }

    private static bool Signal(string name)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(name);
            e.Set();
            return true;
        }
        catch (Exception e) when (e is WaitHandleCannotBeOpenedException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ---- Windows の起動時に起動（HKCU の Run） ----

    /// <summary>Windows の起動時にサーバーを起動するか（登録の値がこの exe を指していれば true）。</summary>
    public static bool AutostartEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string v && v.Contains(ServerArg, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    public static bool SetAutostart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled)
            {
                if (Environment.ProcessPath is not { } exe)
                    return false;
                key.SetValue(RunValue, $"\"{exe}\" {ServerArg} {HiddenArg}", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(RunValue, throwOnMissingValue: false);
            }
            return true;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// MediaShelf を開いたときに呼ぶ: 「Windows の起動時に起動」が入っていて、サーバーが動いていなければ、裏で起こす
    /// （更新のあと・終了したあとに戻す）。一度も「スマホから見る」を開いていなければ、登録がないので何もしない。
    /// </summary>
    public static void StartIfEnabled()
    {
        if (AutostartEnabled() && !IsRunning())
            Start(hidden: true);
    }
}
