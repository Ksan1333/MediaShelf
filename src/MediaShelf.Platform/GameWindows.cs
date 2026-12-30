using System.Runtime.InteropServices;
using System.Text;

namespace MediaShelf.Platform;

/// <summary>
/// 起動したゲームの窓（2026-12-18。ADR 0022）。Go から起動したゲームの窓を探し、窓だけを撮り、端末のボタン・タップをキーとマウスとして伝える。
/// ゲームはランチャーから別の EXE を起こすことがあるので、プロセスの番号ではなく、EXE の場所がゲームのフォルダーの下にある窓を探す。
/// 窓の場所・大きさは、画面ごとの倍率を知っている扱いで（実際の画素で）読み書きする。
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

    /// <summary>窓がいちばん前にあるか（画面から写してよいのは、このときだけ。ほかの窓が重なっていると、その窓を写してしまう）。</summary>
    public static bool IsFront(nint hwnd) => hwnd != 0 && GetForegroundWindow() == hwnd;

    /// <summary>窓がまだあるか。</summary>
    public static bool IsAlive(nint hwnd) => hwnd != 0 && IsWindow(hwnd) && IsWindowVisible(hwnd);

    // ---------- 撮る ----------

    /// <summary>
    /// 窓の中身（枠を除いた所）を撮る。fromScreen が false なら、ほかの窓に隠れていても撮れる PrintWindow（DWM の絵）を使う。
    /// DirectX のゲームでそれが真っ黒になるときは、fromScreen で画面に映っている所を写す。撮れなければ null。
    /// </summary>
    public static WindowFrame? Capture(nint hwnd, bool fromScreen)
    {
        using var _ = PerMonitor();
        if (!IsWindow(hwnd) || IsIconic(hwnd) || !GetClientRect(hwnd, out var client))
            return null;
        int w = client.Right - client.Left, h = client.Bottom - client.Top;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192)
            return null;
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var info = new BitmapInfo { Size = 40, Width = w, Height = -h, Planes = 1, BitCount = 32 };
        var bitmap = CreateDIBSection(screen, ref info, 0, out var bits, 0, 0);
        try
        {
            if (bitmap == 0 || bits == 0)
                return null;
            var old = SelectObject(memory, bitmap);
            bool ok;
            if (fromScreen)
            {
                var origin = new Point(0, 0);
                ok = ClientToScreen(hwnd, ref origin) && BitBlt(memory, 0, 0, w, h, screen, origin.X, origin.Y, SrcCopy | CaptureBlt);
            }
            else
            {
                ok = PrintWindow(hwnd, memory, PwClientOnly | PwRenderFullContent);
            }
            SelectObject(memory, old);
            if (!ok)
                return null;
            var pixels = new byte[w * h * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return new WindowFrame(pixels, w, h);
        }
        finally
        {
            if (bitmap != 0)
                DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    // ---------- 伝える ----------

    /// <summary>
    /// ゲームの窓を前に出す（キーは前にある窓に届く。ツクールなどは前にないと止まる）。最小化していれば戻す。前に出せたら true。
    /// ほかのプロセスの窓は、ふつうは前に出せないので、今前にある窓のスレッドに入力をつないでから頼む。
    /// </summary>
    public static bool Focus(nint hwnd)
    {
        if (!IsWindow(hwnd))
            return false;
        if (IsIconic(hwnd))
            ShowWindow(hwnd, SwRestore);
        if (OwnsFront(hwnd))
            return true;
        var front = GetForegroundWindow();
        var mine = GetCurrentThreadId();
        var theirs = front == 0 ? 0 : GetWindowThreadProcessId(front, out _);
        var attached = theirs != 0 && theirs != mine && AttachThreadInput(mine, theirs, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
            if (!OwnsFront(hwnd))
            {
                // 前に出すのを断られたら、何も起きないキーの入力を 1 つ入れてから頼み直す（最後に入力をしたプロセスとして許される）
                var nothing = new Input { Type = InputKeyboard, Data = new InputData { Keyboard = new KeyboardInput { Vk = 0xFF } } };
                var release = nothing with { Data = new InputData { Keyboard = new KeyboardInput { Vk = 0xFF, Flags = KeyUp } } };
                SendInput(2, [nothing, release], Marshal.SizeOf<Input>());
                SetForegroundWindow(hwnd);
            }
            if (!OwnsFront(hwnd))
                SwitchToThisWindow(hwnd, true); // Alt+Tab で選んだのと同じ扱いで替える
        }
        finally
        {
            if (attached)
                AttachThreadInput(mine, theirs, false);
        }
        return OwnsFront(hwnd);
    }

    /// <summary>キーを押す・離す（スキャンコードで送る。DirectInput で読むゲームにも届く）。知らないキーは何もしない。</summary>
    public static void Key(string key, bool down)
    {
        if (!Scan.TryGetValue(key, out var code))
            return;
        var flags = KeyScanCode | (code.Extended ? KeyExtended : 0) | (down ? 0 : KeyUp);
        var input = new Input { Type = InputKeyboard, Data = new InputData { Keyboard = new KeyboardInput { Scan = code.Code, Flags = flags } } };
        SendInput(1, [input], Marshal.SizeOf<Input>());
    }

    /// <summary>マウス：x・y（窓の中身の 0〜1）へ動かし、act が down なら左ボタンを押し、up なら離す。</summary>
    public static void Pointer(nint hwnd, string act, double x, double y)
    {
        using var _ = PerMonitor();
        if (!GetClientRect(hwnd, out var client))
            return;
        var point = new Point((int)Math.Round(x * Math.Max(0, client.Right - 1)), (int)Math.Round(y * Math.Max(0, client.Bottom - 1)));
        if (!ClientToScreen(hwnd, ref point))
            return;
        SetCursorPos(point.X, point.Y);
        var flags = act switch { "down" => MouseLeftDown, "up" => MouseLeftUp, _ => 0u };
        if (flags == 0)
            return;
        var input = new Input { Type = InputMouse, Data = new InputData { Mouse = new MouseInput { Flags = flags } } };
        SendInput(1, [input], Marshal.SizeOf<Input>());
    }

    /// <summary>キーの名前 → スキャンコード（英語・日本語のキーボードで同じ所）。</summary>
    private static readonly Dictionary<string, (ushort Code, bool Extended)> Scan = BuildScan();

    private static Dictionary<string, (ushort Code, bool Extended)> BuildScan()
    {
        var scan = new Dictionary<string, (ushort Code, bool Extended)>(StringComparer.Ordinal)
        {
            ["up"] = (0x48, true), ["down"] = (0x50, true), ["left"] = (0x4B, true), ["right"] = (0x4D, true),
            ["shift"] = (0x2A, false), ["ctrl"] = (0x1D, false), ["alt"] = (0x38, false), ["enter"] = (0x1C, false), ["esc"] = (0x01, false),
            ["space"] = (0x39, false), ["tab"] = (0x0F, false), ["backspace"] = (0x0E, false),
            ["pageup"] = (0x49, true), ["pagedown"] = (0x51, true), ["home"] = (0x47, true), ["end"] = (0x4F, true), ["insert"] = (0x52, true), ["delete"] = (0x53, true),
            ["0"] = (0x0B, false), ["f11"] = (0x57, false), ["f12"] = (0x58, false),
        };
        // キーボードの並び順に、続いた番号が振られている
        foreach (var (row, first) in new[] { ("qwertyuiop", 0x10), ("asdfghjkl", 0x1E), ("zxcvbnm", 0x2C), ("123456789", 0x02) })
            for (var i = 0; i < row.Length; i++)
                scan[row[i].ToString()] = ((ushort)(first + i), false);
        for (var n = 1; n <= 10; n++)
            scan[$"f{n}"] = ((ushort)(0x3A + n), false);
        return scan;
    }

    /// <summary>文字を打つ（名前の入力など。キーボードの並びに関係なく、その文字として届く）。</summary>
    public static void Text(string text)
    {
        var inputs = new List<Input>();
        foreach (var c in text.Replace("\r\n", "\n"))
        {
            if (c == '\n')
            {
                Key("enter", true);
                Key("enter", false);
                continue;
            }
            inputs.Add(new Input { Type = InputKeyboard, Data = new InputData { Keyboard = new KeyboardInput { Scan = c, Flags = KeyUnicode } } });
            inputs.Add(new Input { Type = InputKeyboard, Data = new InputData { Keyboard = new KeyboardInput { Scan = c, Flags = KeyUnicode | KeyUp } } });
            SendInput((uint)inputs.Count, [.. inputs], Marshal.SizeOf<Input>());
            inputs.Clear();
        }
    }

    /// <summary>
    /// 前にある窓がゲームのものか（窓そのものか、同じプロセスの窓。ゲームが出した確認の小さな窓が前にあっても、キーはゲームに届く）。
    /// </summary>
    public static bool OwnsFront(nint hwnd)
    {
        var front = GetForegroundWindow();
        if (front == 0 || hwnd == 0)
            return false;
        if (front == hwnd)
            return true;
        GetWindowThreadProcessId(front, out var theirs);
        GetWindowThreadProcessId(hwnd, out var mine);
        return theirs == mine;
    }

    /// <summary>窓を持つプロセスの番号（なければ 0）。</summary>
    public static uint ProcessOf(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd))
            return 0;
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    /// <summary>
    /// PC がロックされているか（ロック中は前に出せる窓がなく、キーもマウスもゲームに届かない）。
    /// 入力を受けている画面（デスクトップ）を開けなければ、ロックの画面に替わっている。
    /// </summary>
    public static bool IsLocked()
    {
        var desktop = OpenInputDesktop(0, false, DesktopSwitchDesktop);
        if (desktop == 0)
            return true;
        CloseDesktop(desktop);
        return false;
    }

    /// <summary>窓に「閉じて」と頼む（ゲームによっては終わる前に確かめる）。</summary>
    public static bool Close(nint hwnd) => hwnd != 0 && IsWindow(hwnd) && PostMessage(hwnd, WmClose, 0, 0);

    /// <summary>
    /// folder の下の EXE で動いているプロセスを、子のプロセスごと終わらせる（Go の「ゲームを終わる」「起動し直す」で、閉じても終わらないとき）。
    /// 終わらせたプロセスの数を返す。
    /// </summary>
    public static int KillUnder(string folder)
    {
        // ドライブそのものや、深さ 1 のフォルダー（E:\Games など、ほかのゲームも入っている所）の下は終わらせない
        var full = Path.GetFullPath(folder).TrimEnd('\\', '/');
        if (full.Count(c => c == '\\') < 2)
            return 0;
        var prefix = full + "\\";
        var killed = 0;
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    if (process.Id != Environment.ProcessId && ImagePath((uint)process.Id) is { } path && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        process.Kill(entireProcessTree: true);
                        killed++;
                    }
                }
                catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
                {
                    // もう終わった・終わらせられない（管理者で動いているなど）
                }
            }
        }
        return killed;
    }

    // ---------- 下回り ----------

    internal static string? ImagePath(uint pid)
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

    private const uint GwOwner = 4, ProcessQueryLimitedInformation = 0x1000;
    private const int SwRestore = 9;
    private const uint PwClientOnly = 1, PwRenderFullContent = 2, SrcCopy = 0x00CC0020, CaptureBlt = 0x40000000;
    private const uint InputMouse = 0, InputKeyboard = 1;
    private const uint KeyExtended = 0x1, KeyUp = 0x2, KeyUnicode = 0x4, KeyScanCode = 0x8, MouseLeftDown = 0x2, MouseLeftUp = 0x4;
    private const uint DesktopSwitchDesktop = 0x0100, WmClose = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point(int x, int y) { public int X = x, Y = y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant;
        public int Colors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int Dx, Dy; public uint MouseData, Flags, Time; public nint ExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput { public ushort Vk, Scan; public uint Flags, Time; public nint ExtraInfo; }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(nint hwnd, bool altTab);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint dc, uint flags);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, uint rop);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder name, ref int size);
}

/// <summary>撮った窓の中身（BGRA。上から下）。</summary>
public sealed record WindowFrame(byte[] Pixels, int Width, int Height)
{
    private int Step => Math.Max(1, Pixels.Length / 4 / 8192) * 4;

    /// <summary>ほとんど真っ黒か（DirectX のゲームを PrintWindow で撮ると、こうなることがある）。</summary>
    public bool IsBlack()
    {
        for (var i = 0; i + 2 < Pixels.Length; i += Step)
            if (Pixels[i] > 8 || Pixels[i + 1] > 8 || Pixels[i + 2] > 8)
                return false;
        return true;
    }

    /// <summary>変わったかを見るための指紋（全部の画素。小さなカーソルの動きも拾う）。</summary>
    public ulong Print()
    {
        var hash = 14695981039346656037UL;
        foreach (var word in MemoryMarshal.Cast<byte, ulong>(Pixels))
            hash = (hash ^ word) * 1099511628211UL;
        return hash;
    }
}
