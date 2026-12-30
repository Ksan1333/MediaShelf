using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.Platform;

/// <summary>窓の四角（実際の画素）。</summary>
internal readonly record struct WindowBox(int Left, int Top, int Right, int Bottom)
{
    public bool Covers(WindowBox other) => Left <= other.Left && Top <= other.Top && Right >= other.Right && Bottom >= other.Bottom;
}

/// <summary>開いている窓 1 つ（画面を覆っているかを決めるのに要る分だけ）。</summary>
/// <param name="IsOwn">MediaShelf の窓。</param>
/// <param name="IsOverlay">デスクトップの背景・押しても通り抜ける重ね表示など、アプリの画面ではないもの。</param>
/// <param name="IsMaximized">タイトルバーのある窓を、ふつうに最大化したもの（タスクバーを自動で隠していると、画面いっぱいになる）。</param>
internal readonly record struct OpenWindow(uint Pid, WindowBox Box, WindowBox Monitor, WindowBox Work, bool IsOwn = false, bool IsOverlay = false, bool IsMaximized = false);

/// <summary>
/// 画面いっぱいに出している、ほかのアプリ（ゲーム・動画・発表など）を探す。Windows の答え（SHQueryUserNotificationState）は、
/// どのアプリも全画面でないのに「全画面のアプリがある」のままになることがある（2026-12-30。自動の作業がずっと休んでいた）ので、
/// 画面を覆っている窓が本当にあるときだけ、あることにする。
/// </summary>
internal static class FullScreenApp
{
    private static readonly ConcurrentDictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>アプリの名前（名前が分からなければ空、なければ null）。</summary>
    public static string? Find() => Covering(OpenWindows()) is { } window ? NameOf(window.Pid) : null;

    /// <summary>画面を覆っているほかのアプリの窓。窓は手前から順に渡す。画面ごとに、いちばん手前の大きな窓だけを見る（その後ろに隠れたものは使っていない）。</summary>
    internal static OpenWindow? Covering(IEnumerable<OpenWindow> frontToBack)
    {
        HashSet<WindowBox> seen = [];
        foreach (var window in frontToBack)
        {
            if (window.IsOverlay || !window.Box.Covers(window.Work) || !seen.Add(window.Monitor))
                continue;
            if (!window.IsOwn && !window.IsMaximized && window.Box.Covers(window.Monitor))
                return window;
        }
        return null;
    }

    private static List<OpenWindow> OpenWindows()
    {
        var before = SetThreadDpiAwarenessContext(-4); // 窓と画面の大きさを、同じ実際の画素で比べる
        try
        {
            List<OpenWindow> list = [];
            EnumWindows((hwnd, _) =>
            {
                if (Read(hwnd) is { } window)
                    list.Add(window);
                return true;
            }, 0);
            return list;
        }
        finally
        {
            if (before != 0)
                SetThreadDpiAwarenessContext(before);
        }
    }

    private static OpenWindow? Read(nint hwnd)
    {
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || !GetWindowRect(hwnd, out var r))
            return null;
        // 見えない所（ほかの仮想デスクトップ・閉じたストアのアプリ）にある窓
        if (DwmGetWindowAttribute(hwnd, DwmCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
            return null;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(hwnd, MonitorNearest), ref info))
            return null;
        GetWindowThreadProcessId(hwnd, out var pid);
        var (style, extra) = (GetWindowLong(hwnd, GwlStyle), GetWindowLong(hwnd, GwlExStyle));
        var box = Box(r);
        return new(pid, box, Box(info.Monitor), Box(info.Work), IsOwn: pid == Environment.ProcessId,
            IsOverlay: (extra & (ExTransparent | ExToolWindow | ExNoActivate)) != 0 || ClassOf(hwnd) is "Progman" or "WorkerW",
            IsMaximized: IsZoomed(hwnd) && (style & Caption) == Caption && box != Box(info.Monitor));
    }

    private static WindowBox Box(Rect r) => new(r.Left, r.Top, r.Right, r.Bottom);

    private static string ClassOf(nint hwnd)
    {
        var name = new StringBuilder(64);
        return GetClassName(hwnd, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    /// <summary>
    /// 見せる名前（「Google Chrome」）。EXE の中の説明は裏で読み、読めるまでは EXE の名前にする（画面のスレッドで、眠っているディスクを待たない）。
    /// </summary>
    private static string NameOf(uint pid)
    {
        if (GameWindows.ImagePath(pid) is not { } path)
            return "";
        var file = Path.GetFileNameWithoutExtension(path);
        if (file.Equals("ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
            return ""; // ストアのアプリの枠。中のアプリの名前ではない
        if (Names.TryGetValue(path, out var name))
            return name;
        if (Names.TryAdd(path, file))
            Task.Run(() =>
            {
                try
                {
                    if (FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim() is { Length: > 0 and <= 40 } description)
                        Names[path] = description;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // EXE の名前のまま
                }
            });
        return file;
    }

    private const int GwlStyle = -16, GwlExStyle = -20, DwmCloaked = 14;
    private const int Caption = 0x00C00000, ExTransparent = 0x20, ExToolWindow = 0x80, ExNoActivate = 0x08000000;
    private const uint MonitorNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint hwnd, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder name, int length);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
}
