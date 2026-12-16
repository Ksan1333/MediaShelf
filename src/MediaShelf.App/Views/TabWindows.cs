using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// タブを別の窓に分ける（2026-11-18 ユーザー希望「Google みたいに完全にタブで分離できるようにしてほしい。分離したタブにはサイドバーは表示しない」）。
/// タブを帯の外へドラッグすると、タブの札だけが浮いてマウスについて動き（<see cref="TabFloat"/>）、離した所にそのタブの窓ができる。
/// 別の窓のタブの帯で離すと、その窓に入る。窓のタブが 1 つだけなら、離した所へ窓ごと移る。
/// 2026-12-16 までは引き出した瞬間に窓を作り、窓ごと半透明にして動かしていた（2026-11-24 ユーザー希望「タブをつかんだらそのウィンドウが半透明になって」）。
/// 同日ユーザー希望「タブ分離がもさつくので直して。理想は、タブの角丸長方形だけがフヨフヨする感じ」で、窓を作るのは離したときだけにした。
/// メインの窓を閉じると、分けた窓もすべて閉じてアプリを終える。
/// </summary>
public static class TabWindows
{
    private static ShellWindowGroup? _group;

    /// <summary>窓のまとまりを使い始める（App の起動時）。</summary>
    public static void Attach(ShellWindowGroup group)
    {
        _group = group;
        group.ActivateRequested += shell =>
        {
            if (WindowOf(shell) is not { } window)
                return;
            if (window.WindowState == WindowState.Minimized)
                window.WindowState = WindowState.Normal;
            window.Activate();
        };
    }

    /// <summary>分けた窓をすべて閉じる（メインの窓を閉じるとき）。</summary>
    public static void CloseDetached(Window main)
    {
        foreach (var window in AllWindows().Where(w => !ReferenceEquals(w, main)).ToList())
            window.Close();
    }

    /// <summary>
    /// このドラッグで、タブを帯の外へ引き出せるか。タブが 1 つだけの窓でも引き出せる（離した所へ窓ごと移る・別の窓の帯へ入れる）。
    /// </summary>
    internal static bool CanTearOff(ShellViewModel shell, ScreenTab tab) =>
        _group is not null && (shell.CanDetachTab(tab) || (shell.ScreenTabs.Count == 1 && !shell.IsViewerOnly));

    /// <summary>
    /// 引き出したタブを離した。over は、重ねていた帯（なければ null）と入れる位置。grab はつかんだ場所の、タブの左上からの位置。
    /// </summary>
    internal static void Drop(ListBox list, ShellViewModel shell, ScreenTab tab, Point grab, TabStripPanel? over, int index)
    {
        if (_group is not { } group || Window.GetWindow(list) is not MainWindow source)
            return;
        if (over is not null)
        {
            if (Window.GetWindow(over) is not MainWindow { DataContext: ShellViewModel into } target)
                return;
            if (ReferenceEquals(into, shell))
            {
                shell.MoveTab(tab, index);
                list.SelectedItem = shell.ActiveTab; // 並べ替えで選択が外れないように
                return;
            }
            // メインの窓の最後のタブは移さない（メインの窓を閉じるとアプリが終わる）
            if (shell.TakeTab(tab, allowLast: shell.IsDetachedWindow) is not { } moved)
                return;
            into.AttachTab(moved, index);
            if (shell.ScreenTabs.Count == 0)
                source.Close();
            target.Activate();
            return;
        }
        if (!GetCursorPos(out var cursor))
            return;
        if (shell.ScreenTabs.Count == 1)
        {
            // 自分の窓の中で離したら、何もしない
            var inside = source.PointFromScreen(new Point(cursor.X, cursor.Y));
            if (new Rect(0, 0, source.ActualWidth, source.ActualHeight).Contains(inside))
                return;
            if (source.WindowState == WindowState.Maximized)
                source.WindowState = WindowState.Normal; // 最大化した窓は、元の大きさに戻してから移す
            source.UpdateLayout();
            PlaceUnder(source, GrabInWindow(source, tab, grab), cursor);
            return;
        }
        if (shell.TakeTab(tab) is not { } transfer)
            return;
        var detached = group.CreateDetached();
        detached.AttachTab(transfer, replaceStart: true);
        var bounds = source.WindowState == WindowState.Normal ? new Rect(source.Left, source.Top, source.ActualWidth, source.ActualHeight) : source.RestoreBounds;
        var window = new MainWindow
        {
            DataContext = detached,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Width = Math.Max(bounds.Width, 800),
            Height = Math.Max(bounds.Height, 480),
        };
        // マウスのある画面に置いておき、並べたあとで本当のタブの位置に合わせる
        var scale = VisualTreeHelper.GetDpi(source);
        window.Left = cursor.X / scale.DpiScaleX - 8 - grab.X;
        window.Top = cursor.Y / scale.DpiScaleY - 8 - grab.Y;
        window.Closed += (_, _) => detached.ReleaseWindow();
        BindBeforeShow(window);
        Cloak(window);
        window.Show();
        window.UpdateLayout();
        PlaceUnder(window, GrabInWindow(window, tab, grab), cursor);
        window.Activate();
    }

    /// <summary>窓の左上から、つかんだ場所（タブの左上からの grab）までの位置（DIP）。タブが見つからなければ帯の余白の位置。</summary>
    private static Vector GrabInWindow(MainWindow window, ScreenTab tab, Point grab)
    {
        var box = window.Shell.ScreenTabBox;
        box.UpdateLayout();
        if (box.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement container && container.IsVisible)
        {
            var point = container.TranslatePoint(grab, window);
            return new Vector(point.X, point.Y);
        }
        return new Vector(8 + grab.X, 8 + grab.Y);
    }

    /// <summary>
    /// 窓を出す前に、画面の結びつけ（Binding）を済ませる（2026-11-25 ユーザー指摘「まだ引き出す瞬間が少し重い。タブを外すとききゅっとなる」）。
    /// WPF は結びつけを最初の並べ替えのあとで済ませるので、そのままだと最初の並べ替えでは、表示の切り替え（Visibility）がまだ既定の「見える」のままになる。
    /// すると隠れているはずの設定・フォルダーのツリーなどの画面も全部作って並べてしまう（本物のデータで部品 6,585 個・1.5 秒。済ませてからなら 756 個・0.08 秒）。
    /// 結びつけの仕事（DataBind の優先度）だけを先に回す（0.01 秒ほど）。
    /// </summary>
    internal static void BindBeforeShow(Window window) =>
        window.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.DataBind);

    /// <summary>つかんだ場所が、離した点に来るように窓を置く。画面からはみ出す分は戻す（縦に並べたタブでは、窓の上の端が画面の外へ出て、つかめなくなるため）。</summary>
    private static void PlaceUnder(Window window, Vector offset, NativePoint cursor)
    {
        var scale = VisualTreeHelper.GetDpi(window);
        var wanted = new Rect(cursor.X / scale.DpiScaleX - offset.X, cursor.Y / scale.DpiScaleY - offset.Y, window.ActualWidth, window.ActualHeight);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (GetMonitorInfo(MonitorFromPoint(cursor, MonitorDefaultToNearest), ref info))
            wanted = KeepInside(wanted, new Rect(
                new Point(info.Work.Left / scale.DpiScaleX, info.Work.Top / scale.DpiScaleY), new Point(info.Work.Right / scale.DpiScaleX, info.Work.Bottom / scale.DpiScaleY)));
        (window.Left, window.Top) = (wanted.X, wanted.Y);
    }

    /// <summary>窓が画面（タスクバーを除く）に収まるようにずらす。画面より大きければ、左上をそろえる。</summary>
    internal static Rect KeepInside(Rect window, Rect screen) => new(
        Math.Max(screen.Left, Math.Min(window.Left, screen.Right - window.Width)),
        Math.Max(screen.Top, Math.Min(window.Top, screen.Bottom - window.Height)), window.Width, window.Height);

    /// <summary>マウスの下にあるタブの帯（重なった窓では、いちばん手前の窓だけを見る）と、その帯の中の、並びの向きの位置。</summary>
    internal static TabStripPanel? StripUnderCursor(out double along)
    {
        along = 0;
        if (!GetCursorPos(out var cursor))
            return null;
        var front = GetAncestor(WindowFromPoint(cursor), GaRoot); // 札はマウスを素通しするので、ここには出ない
        var screen = new Point(cursor.X, cursor.Y);
        foreach (var window in AllWindows())
        {
            if (new WindowInteropHelper(window).Handle != front || window.DataContext is not ShellViewModel { IsViewerOnly: false } || !window.Shell.IsOverTabStrip(screen)
                || PanelOf(window.Shell.ScreenTabBox) is not { } panel)
                continue;
            along = panel.Along(panel.PointFromScreen(screen));
            return panel;
        }
        return null;
    }

    /// <summary>タブの一覧の、並べているパネル。</summary>
    internal static TabStripPanel? PanelOf(ItemsControl list)
    {
        var pending = new Stack<DependencyObject>([list]);
        while (pending.TryPop(out var node))
        {
            if (node is TabStripPanel panel)
                return panel;
            for (var i = VisualTreeHelper.GetChildrenCount(node) - 1; i >= 0; i--)
                pending.Push(VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }

    internal static bool IsEscapeDown() => (GetAsyncKeyState(VkEscape) & 0x8000) != 0;

    /// <summary>描き終わるまで窓を見せない（DWM の cloak。最初の描画が済んだら外す）。</summary>
    private static void Cloak(Window window)
    {
        var handle = new WindowInteropHelper(window).EnsureHandle();
        var on = 1;
        if (DwmSetWindowAttribute(handle, DwmwaCloak, ref on, sizeof(int)) != 0)
            return;
        void Uncloak()
        {
            var off = 0;
            DwmSetWindowAttribute(handle, DwmwaCloak, ref off, sizeof(int));
        }
        window.ContentRendered += (_, _) => Uncloak();
        // 念のため: 描画の知らせが来なくても少しあとで見せる
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            Uncloak();
        };
        timer.Start();
    }

    private const int DwmwaCloak = 13;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static IEnumerable<MainWindow> AllWindows() =>
        Application.Current?.Windows.OfType<MainWindow>() ?? [];

    private static MainWindow? WindowOf(ShellViewModel shell) =>
        AllWindows().FirstOrDefault(w => ReferenceEquals(w.DataContext, shell));

    private const int VkEscape = 0x1B;
    private const uint GaRoot = 2;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
}
