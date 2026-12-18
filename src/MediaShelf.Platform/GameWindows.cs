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
        using var _ = PerMonitor();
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
        using var _ = PerMonitor();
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

    /// <summary>
    /// ゲームだけを映す（2026-12-18 ユーザー指摘「パソコン全体の画面がでてしまう」）：窓の枠を外し、中身の縦横の比を保って主の画面いっぱいに広げ、真ん中に置く。
    /// 大きさを戻すゲーム（中身の大きさが決まっているもの）は、元の大きさのまま主の画面の真ん中に置く。もう画面いっぱいなら何もしない（null）。
    /// 戻すときは <see cref="Unfit"/> に返したものを渡す。
    /// </summary>
    public static GameFit? Fit(nint hwnd, TimeSpan settle)
    {
        using var _ = PerMonitor();
        if (hwnd == 0 || !GetWindowRect(hwnd, out var before) || !GetClientRect(hwnd, out var client) || !PrimaryBounds(out var screen))
            return null;
        int cw = client.Right - client.Left, ch = client.Bottom - client.Top, sw = screen.Right - screen.Left, sh = screen.Bottom - screen.Top;
        if (cw <= 0 || ch <= 0 || (before.Left <= screen.Left && before.Top <= screen.Top && before.Right >= screen.Right && before.Bottom >= screen.Bottom))
            return null;
        var zoomed = IsZoomed(hwnd);
        var fit = new GameFit(GetWindowLongPtr(hwnd, GwlStyle), GetWindowLongPtr(hwnd, GwlExStyle), before.Left, before.Top, before.Right - before.Left, before.Bottom - before.Top, zoomed);
        if (zoomed)
        {
            ShowWindow(hwnd, SwRestore);
            GetClientRect(hwnd, out client);
            (cw, ch) = (client.Right - client.Left, client.Bottom - client.Top);
        }
        SetWindowLongPtr(hwnd, GwlStyle, (fit.Style & ~Frame) | WsPopup);
        SetWindowLongPtr(hwnd, GwlExStyle, fit.ExStyle & ~FrameEx);
        var scale = Math.Min((double)sw / cw, (double)sh / ch);
        int w = (int)Math.Round(cw * scale), h = (int)Math.Round(ch * scale);
        SetWindowPos(hwnd, 0, screen.Left + (sw - w) / 2, screen.Top + (sh - h) / 2, w, h, SwpNoZOrder | SwpFrameChanged | SwpNoActivate);
        Thread.Sleep(settle);
        // 大きさを戻された：今の大きさのまま真ん中へ
        if (GetWindowRect(hwnd, out var now) && (Math.Abs(now.Right - now.Left - w) > 2 || Math.Abs(now.Bottom - now.Top - h) > 2))
        {
            int nw = now.Right - now.Left, nh = now.Bottom - now.Top;
            SetWindowPos(hwnd, 0, screen.Left + (sw - nw) / 2, screen.Top + (sh - nh) / 2, 0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
        }
        return fit;
    }

    /// <summary>Fit の前の枠・場所・大きさに戻す。</summary>
    public static void Unfit(nint hwnd, GameFit fit)
    {
        using var _ = PerMonitor();
        SetWindowLongPtr(hwnd, GwlStyle, fit.Style);
        SetWindowLongPtr(hwnd, GwlExStyle, fit.ExStyle);
        SetWindowPos(hwnd, 0, fit.Left, fit.Top, fit.Width, fit.Height, SwpNoZOrder | SwpFrameChanged | SwpNoActivate);
        if (fit.Zoomed)
            ShowWindow(hwnd, SwMaximize);
    }

    /// <summary>cover（黒い幕）を主の画面いっぱいにし、ゲームの窓のすぐ後ろに置く（ゲームの周りのデスクトップを隠す）。</summary>
    public static void CoverBehind(nint cover, nint game)
    {
        using var _ = PerMonitor();
        if (PrimaryBounds(out var screen))
            SetWindowPos(cover, game, screen.Left, screen.Top, screen.Right - screen.Left, screen.Bottom - screen.Top, SwpNoActivate);
    }

    /// <summary>幕を、押しても下に通す（押されて前に出てゲームを隠さない）・タスクバーと Alt+Tab に出さない窓にする。</summary>
    public static void MakeCover(nint cover) =>
        SetWindowLongPtr(cover, GwlExStyle, GetWindowLongPtr(cover, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate | WsExLayered);

    private static bool PrimaryBounds(out Rect bounds)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var ok = GetMonitorInfo(MonitorFromPoint(new Point(0, 0), MonitorDefaultToPrimary), ref info);
        bounds = info.Monitor;
        return ok;
    }

    /// <summary>このスレッドだけ、画面ごとの倍率を知っている扱いにする（ほかのアプリの窓の場所を実際の画素で読み書きする）。</summary>
    private static DpiScope PerMonitor() => new(SetThreadDpiAwarenessContext(-4));

    private readonly struct DpiScope(nint previous) : IDisposable
    {
        public void Dispose()
        {
            if (previous != 0)
                SetThreadDpiAwarenessContext(previous);
        }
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
    private const uint SwpNoSize = 0x1, SwpNoZOrder = 0x4, SwpNoActivate = 0x10, SwpFrameChanged = 0x20;
    private const int GwlStyle = -16, GwlExStyle = -20;
    private const long WsPopup = 0x80000000L, Frame = 0x00C00000L | 0x00040000L | 0x00080000L | 0x00020000L | 0x00010000L;
    private const long FrameEx = 0x1L | 0x100L | 0x200L | 0x20000L;
    private const long WsExTransparent = 0x20L, WsExToolWindow = 0x80L, WsExLayered = 0x80000L, WsExNoActivate = 0x08000000L;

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
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern long GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern long SetWindowLongPtr(nint hwnd, int index, long value);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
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

/// <summary>ゲームだけを映す前の窓の枠・場所・大きさ（<see cref="GameWindows.Unfit"/> で戻す）。</summary>
public sealed record GameFit(long Style, long ExStyle, int Left, int Top, int Width, int Height, bool Zoomed);
