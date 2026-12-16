using System.Runtime.InteropServices;

namespace MediaShelf.App.Services;

/// <summary>Win+E だけを見分ける（Win を押したままの E。Ctrl・Alt・Shift も押していれば別の操作）。ほかのキーは見ずに通す。</summary>
public sealed class WinEKeys
{
    public const int E = 0x45;

    private bool _took;

    /// <summary>このキーを受け取る（Windows に渡さない）か。open は、今が押した瞬間か（押したままの繰り返しでは false）。</summary>
    public bool Take(int key, bool down, bool win, bool other, out bool open)
    {
        open = false;
        if (key != E)
            return false;
        if (!down)
        {
            var mine = _took;
            _took = false;
            return mine; // 押したほうを受け取ったら、離したほうも渡さない
        }
        if (_took)
            return true;
        if (!win || other)
            return false;
        return _took = open = true;
    }
}

/// <summary>
/// Win+E を受け取るキーボードフック（2026-12-16）。Windows が登録（<see cref="FolderHandler"/>）を見ずに Win+E をエクスプローラーへ直接送る PC があるため、
/// 設定で入れているときだけ、動いている間だけ使う。E と Win の組み合わせだけに反応し、押したキーは記録しない。
/// フックの中で待たせるとパソコン全体のキー入力が遅れるので、自分だけのスレッドで受け、仕事は外で行う。
/// </summary>
public sealed class WinEHook : IDisposable
{
    private readonly Action _open;
    private readonly Func<bool>? _leaveToOther;
    private readonly WinEKeys _keys = new();
    private readonly HookProc _proc; // 使っている間、回収されないように持つ
    private readonly Thread _thread;
    private uint _threadId;
    private volatile bool _stopped;

    /// <param name="open">Win+E を押した（裏のスレッドで呼ぶ）。</param>
    /// <param name="leaveToOther">ほかの MediaShelf（本体）が受け持っているか（true なら、何もせずに通す）。</param>
    public WinEHook(Action open, Func<bool>? leaveToOther = null)
    {
        _open = open;
        _leaveToOther = leaveToOther;
        _proc = OnKey;
        _thread = new Thread(Run) { IsBackground = true, Name = "Win+E" };
        _thread.Start();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        var hook = SetWindowsHookEx(WhKeyboardLl, _proc, GetModuleHandle(null), 0);
        if (hook == 0)
            return;
        while (!_stopped && GetMessage(out _, 0, 0, 0) > 0)
        {
        }
        UnhookWindowsHookEx(hook);
    }

    private nint OnKey(int code, nint message, nint data)
    {
        if (code == 0)
        {
            var key = Marshal.ReadInt32(data);
            if (key == WinEKeys.E)
            {
                var down = message is WmKeyDown or WmSysKeyDown;
                var win = IsDown(VkLwin) || IsDown(VkRwin);
                var other = IsDown(VkControl) || IsDown(VkMenu) || IsDown(VkShift);
                if ((!win || _leaveToOther?.Invoke() != true) && _keys.Take(key, down, win, other, out var open))
                {
                    if (open)
                    {
                        // Win だけを押して離したことになると、スタートメニューが開く。割り当てのないキーを 1 つはさんで防ぐ
                        keybd_event(VkUnassigned, 0, 0, 0);
                        keybd_event(VkUnassigned, 0, KeyUp, 0);
                        ThreadPool.QueueUserWorkItem(_ => _open());
                    }
                    return 1;
                }
            }
        }
        return CallNextHookEx(0, code, message, data);
    }

    private static bool IsDown(int key) => (GetAsyncKeyState(key) & 0x8000) != 0;

    public void Dispose()
    {
        _stopped = true;
        if (_threadId != 0)
            PostThreadMessage(_threadId, WmQuit, 0, 0);
    }

    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x100, WmSysKeyDown = 0x104;
    private const uint WmQuit = 0x12;
    private const int VkLwin = 0x5B, VkRwin = 0x5C, VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12;
    private const byte VkUnassigned = 0xE8;
    private const uint KeyUp = 2;

    private delegate nint HookProc(int code, nint message, nint data);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, uint thread);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(nint hook);

    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out Msg message, nint window, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
    }
}
