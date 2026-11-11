using System.ComponentModel;
using System.Diagnostics;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.Platform;

/// <summary>
/// ファイルを既定のアプリで、フォルダーをエクスプローラーで開く。EXE・スクリプトは開かない（ゲーム起動は P2 の別経路）。
/// プロセス起動はテストで差し替えられるように委譲する。
/// </summary>
public sealed class ShellFileOpener(Func<ProcessStartInfo, Process?>? start = null) : IFileOpener
{
    private readonly Func<ProcessStartInfo, Process?> _start = start ?? Process.Start;

    public OpenResult Open(string fullPath)
    {
        ProcessStartInfo info;
        if (Directory.Exists(fullPath))
        {
            info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            info.ArgumentList.Add(fullPath);
        }
        else if (!File.Exists(fullPath))
        {
            return OpenResult.NotFound;
        }
        else if (FileClassifier.IsLaunchBlocked(Path.GetFileName(fullPath)))
        {
            return OpenResult.Blocked;
        }
        else
        {
            info = new ProcessStartInfo(fullPath) { UseShellExecute = true };
        }

        return Start(info);
    }

    public OpenResult Reveal(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return OpenResult.NotFound;
        // explorer は「/select,"パス"」を 1 つの引数として解釈する（ArgumentList の引用符付けでは選べない）。パスに " は含まれない
        return Start(new ProcessStartInfo("explorer.exe", "/select,\"" + fullPath + "\"") { UseShellExecute = false });
    }

    public OpenResult OpenRecycleBin()
    {
        var info = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        info.ArgumentList.Add("shell:RecycleBinFolder");
        return Start(info);
    }

    public OpenResult OpenWith(string fullPath)
    {
        if (!File.Exists(fullPath))
            return OpenResult.NotFound;
        // OpenAs_RunDLL は残りの引数全体をパスとして読む（引用符は付けない）
        return Start(new ProcessStartInfo("rundll32.exe", "shell32.dll,OpenAs_RunDLL " + fullPath) { UseShellExecute = false });
    }

    /// <remarks>プロパティの画面はこのプロセスの中に出る（UI のスレッドから呼ぶ）。</remarks>
    public OpenResult ShowProperties(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return OpenResult.NotFound;
        try
        {
            return SHObjectProperties(IntPtr.Zero, SHOP_FILEPATH, fullPath, null) ? OpenResult.Opened : OpenResult.Failed;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return OpenResult.Failed;
        }
    }

    private const uint SHOP_FILEPATH = 0x2;

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SHObjectProperties(IntPtr hwnd, uint shopObjectType, string pszObjectName, string? pszPropertyPage);

    private OpenResult Start(ProcessStartInfo info)
    {
        try
        {
            using var process = _start(info);
            return OpenResult.Opened;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return OpenResult.Failed;
        }
    }
}
