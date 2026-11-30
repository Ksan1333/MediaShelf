using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace MediaShelf.App.Remote;

/// <summary>
/// タスクトレイのアイコン（Shell_NotifyIcon を直接呼ぶ。WinForms の NotifyIcon を使うと UseWindowsForms で型の名前がぶつかるため）。
/// ダブルクリックで「スマホから見る」の窓、右クリックでメニュー（WPF の ContextMenu）。Explorer が再起動したら付け直す。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 1;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    private const uint NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_SHOWTIP = 0x80;
    private const uint NOTIFYICON_VERSION_4 = 4;

    private readonly HwndSource _window;
    private readonly IntPtr _icon;
    private readonly uint _taskbarCreated;
    private readonly Func<ContextMenu> _menu;
    private readonly Action _open;
    private string _tip;
    private bool _added;

    public TrayIcon(string tip, Action open, Func<ContextMenu> menu)
    {
        _tip = tip;
        _open = open;
        _menu = menu;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        // 見えない窓（メッセージを受け取るだけ）
        _window = new HwndSource(new HwndSourceParameters("MediaShelf.Server.Tray") { Width = 0, Height = 0, WindowStyle = 0, ParentWindow = IntPtr.Zero });
        _window.AddHook(Hook);
        _icon = LoadAppIcon();
        Add();
    }

    public string Tip
    {
        get => _tip;
        set
        {
            _tip = value;
            if (_added)
            {
                var data = Data(NIF_TIP | NIF_SHOWTIP);
                Shell_NotifyIcon(NIM_MODIFY, ref data);
            }
        }
    }

    private void Add()
    {
        var data = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        _added = Shell_NotifyIcon(NIM_ADD, ref data);
        if (_added)
        {
            data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, ref data);
        }
    }

    private NOTIFYICONDATA Data(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _window.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_APP_TRAY,
        hIcon = _icon,
        szTip = _tip.Length > 127 ? _tip[..127] : _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    private IntPtr Hook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_APP_TRAY)
        {
            // NOTIFYICON_VERSION_4 では、下位の 16 ビットがマウスのメッセージ
            var ev = (int)(lParam.ToInt64() & 0xFFFF);
            if (ev == WM_LBUTTONDBLCLK)
                _open();
            // NOTIFYICON_VERSION_4 では右クリックで WM_RBUTTONUP のあとに WM_CONTEXTMENU も来る（キーボードの Shift+F10 は WM_CONTEXTMENU だけ）。
            // 両方で開くとメニューが 2 回開くので、WM_CONTEXTMENU だけで開く
            else if (ev == WM_CONTEXTMENU)
                ShowMenu();
            handled = true;
        }
        else if (_taskbarCreated != 0 && msg == (int)_taskbarCreated)
        {
            // Explorer が再起動した：アイコンを付け直す
            _added = false;
            Add();
        }
        return IntPtr.Zero;
    }

    private void ShowMenu()
    {
        // 前に出しておかないと、メニューの外をクリックしても閉じない（Windows の決まり）
        SetForegroundWindow(_window.Handle);
        var menu = _menu();
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static IntPtr LoadAppIcon()
    {
        var small = new IntPtr[1];
        if (Environment.ProcessPath is { } exe && ExtractIconEx(exe, 0, null, small, 1) > 0 && small[0] != IntPtr.Zero)
            return small[0];
        return LoadIcon(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION
    }

    public void Dispose()
    {
        if (_added)
        {
            var data = Data(0);
            Shell_NotifyIcon(NIM_DELETE, ref data);
            _added = false;
        }
        _window.RemoveHook(Hook);
        _window.Dispose();
        if (_icon != IntPtr.Zero)
            DestroyIcon(_icon);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[]? small, uint count);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string name);
}
