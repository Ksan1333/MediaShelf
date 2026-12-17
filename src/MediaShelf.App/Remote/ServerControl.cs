using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace MediaShelf.App.Remote;

/// <summary>
/// スマホから見るためのサーバー（<c>MediaShelf.exe --server</c>。常駐してタスクトレイにいる）を、ほかのプロセスから操作する。
/// MediaShelf 本体の設定・Velopack のフック・tools\publish-local.ps1（<c>--server-quit</c>）が使う。
/// サーバーは 1 つだけ動かす（名前付きの Mutex）。起こし直す・終わらせるは名前付きのイベントで頼む（プロセスは終了させない）。
/// 2026-11-30: サーバーの窓はやめ、設定は MediaShelf 本体の「ツール › スマホから見る」のページで行う（<see cref="ServerLink"/>）。
/// </summary>
public static class ServerControl
{
    public const string ServerArg = "--server";
    public const string HiddenArg = "--hidden";
    public const string QuitArg = "--server-quit";

    /// <summary>
    /// MediaShelf 本体を「ツール › スマホから見る」のページで開く（2026-11-30。トレイの「設定を開く」から）。
    /// 本体がもう動いていれば、<see cref="Services.SingleInstance"/> が <see cref="RemotePageMessage"/> を渡す。
    /// </summary>
    public const string RemotePageArg = "--remote-page";

    /// <summary>動いている MediaShelf 本体に「スマホから見るのページを開いて」と頼む知らせ（ファイルのパスにはならない形）。</summary>
    public const string RemotePageMessage = "<remote-page>";

    /// <summary>
    /// MediaShelf 本体を、窓を出さずに起こす（2026-12-17。スマホから整理・集めるを使ったとき。App.RunHidden）。
    /// 本体がもう動いていれば、<see cref="BackgroundMessage"/> を渡すだけで何もしない（窓も前に出さない）。
    /// </summary>
    public const string BackgroundArg = "--background";

    public const string BackgroundMessage = "<background>";

    /// <summary>窓を出さずに動いている本体に「終わって」と頼む知らせ（サーバーが終わるとき。窓を出していれば何もしない）。</summary>
    public const string QuitBackgroundMessage = "<quit-background>";

    internal const string MutexName = @"Local\MediaShelf.Server";
    internal const string RestartEventName = @"Local\MediaShelf.Server.Restart";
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

    /// <summary>動いているサーバーに「止めて起こし直して」と頼む（ポートを変えた・始められなかった。動いていなければ false）。</summary>
    public static bool RequestRestart() => Signal(RestartEventName);

    /// <summary>MediaShelf 本体を「スマホから見る」のページで開く（動いていれば、そちらが前に出てページを開く）。</summary>
    public static bool OpenRemotePage() => StartApp(RemotePageArg);

    /// <summary>MediaShelf 本体を、引数を付けて起こす（動いていれば、そちらに渡る）。</summary>
    public static bool StartApp(string argument)
    {
        if (Environment.ProcessPath is not { } exe)
            return false;
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false };
            start.ArgumentList.Add(argument);
            using var _ = Process.Start(start);
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return false;
        }
    }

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
