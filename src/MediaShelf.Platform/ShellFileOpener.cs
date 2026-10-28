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
