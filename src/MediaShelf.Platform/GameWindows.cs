using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.Platform;

/// <summary>
/// 起動したゲームの窓（2026-12-18 ユーザー「1、2はお願いしたい」：Go から起動したら、窓が出るまで見張って知らせ、主の画面の外に出たら主の画面へ移す）。
/// ゲームはランチャーから別の EXE を起こすことがあるので、プロセスの番号ではなく、EXE の場所がゲームのフォルダーの下にある窓を探す。
/// Moonlight（Sunshine）が送るのは主の画面だけなので、ほかの画面に出た窓は見えない。
/// </summary>
public static partial class GameWindows
{
    /// <summary>folder の下の EXE が持つ、見えている大きな窓（ほかの窓に属さないもの）。なければ 0。</summary>
    public static nint Find(string folder)
    {
        var prefix = folder.TrimEnd('\\', '/') + "\\";
        nint found = 0;
        var paths = new Dictionary<uint, string?>();
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != 0 || !GetWindowRect(hwnd, out var r) || r.Right - r.Left < 160 || r.Bottom - r.Top < 120)
                return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (!paths.TryGetValue(pid, out var path))
                paths[pid] = path = ImagePath(pid);
            if (path is not null && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, 0);
        return found;
    }

    /// <summary>窓が主の画面の外にあれば、大きさを変えずに主の画面の左上へ移す（最大化していれば、主の画面で最大化し直す）。移したら true。</summary>
    public static bool MoveToPrimary(nint hwnd)
    {
        var primary = MonitorFromPoint(new Point(0, 0), MonitorDefaultToPrimary);
        if (hwnd == 0 || MonitorFromWindow(hwnd, MonitorDefaultToNearest) == primary)
            return false;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(primary, ref info))
            return false;
        var zoomed = IsZoomed(hwnd);
        if (zoomed)
            ShowWindow(hwnd, SwRestore);
        var moved = SetWindowPos(hwnd, 0, info.Work.Left, info.Work.Top, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        if (zoomed)
            ShowWindow(hwnd, SwMaximize);
        return moved;
    }

    private static string? ImagePath(uint pid)
    {
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == 0)
            return null;
        try
        {
            var buffer = new StringBuilder(1024);
            var size = buffer.Capacity;
            return QueryFullProcessImageName(process, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private const uint GwOwner = 4, ProcessQueryLimitedInformation = 0x1000, MonitorDefaultToPrimary = 1, MonitorDefaultToNearest = 2;
    private const int SwRestore = 9, SwMaximize = 3;
    private const uint SwpNoSize = 0x1, SwpNoZOrder = 0x4, SwpNoActivate = 0x10;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point(int x, int y) { public int X = x, Y = y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor; public Rect Work; public uint Flags; }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point pt, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder name, ref int size);
}
