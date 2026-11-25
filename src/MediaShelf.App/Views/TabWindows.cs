using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// タブを別の窓に分ける（2026-11-18 ユーザー希望「Google みたいに完全にタブで分離できるようにしてほしい。分離したタブにはサイドバーは表示しない」）。
/// Chrome と同じく、タブを帯の外へドラッグすると、そのタブだけの新しい窓ができてマウスについて動く。
/// 動かしている間に別の窓のタブの帯に重ねると、その窓に戻り（窓は閉じる）、そのままドラッグを続けられる（2026-11-24）。分けた窓のタブが 1 つだけなら、タブをドラッグすると窓ごと動く。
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
    /// このドラッグで、タブを帯の外へ出して窓を分けられるか。タブが 1 つだけの窓は、窓ごと動かす
    /// （2026-11-24 ユーザー希望「タブをつかんだらそのウィンドウが半透明になって、タブがマウスに追従して画面上を縦横無尽に動いてほしい」で、メインの窓も。Chrome と同じ）。
    /// </summary>
    internal static bool CanTearOff(ShellViewModel shell, ScreenTab tab) =>
        _group is not null && (shell.CanDetachTab(tab) || (shell.ScreenTabs.Count == 1 && !shell.IsViewerOnly));

    /// <summary>窓のタブが 1 つだけで、タブをつかんで動かすと窓ごと動く。</summary>
    internal static bool MovesWholeWindow(ShellViewModel shell) => _group is not null && shell.ScreenTabs.Count == 1 && !shell.IsViewerOnly;

    /// <summary>
    /// タブを帯の外へ出した。grab はつかんだ場所の、タブの左上からの位置。
    /// タブが 2 つ以上なら新しい窓に分け、1 つだけの分けた窓なら窓ごと、マウスについて動かす。
    /// 2026-11-24 ユーザー希望「タブを切り分けてウインドウにするときの動きを滑らかにしてもっと Chrome みたいにしたい」:
    /// 新しい窓は描き終わるまで隠しておき（DWM の cloak。前は中身のない窓が一瞬出た）、つかんだタブが実際にある場所をマウスの下に置く。
    /// 動かしている間に別の窓のタブの帯に重ねると、離す前にその帯へ入り、そのままドラッグで並べ替え・また引き出しができる（Chrome と同じ）。
    /// </summary>
    internal static void TearOff(ListBox list, ShellViewModel shell, ScreenTab tab, Point grab)
    {
        if (_group is not { } group || Window.GetWindow(list) is not MainWindow source || !GetCursorPos(out var cursor))
            return;
        var scale = VisualTreeHelper.GetDpi(source);
        var at = new Point(cursor.X / scale.DpiScaleX, cursor.Y / scale.DpiScaleY);
        if (shell.ScreenTabs.Count == 1)
        {
            if (source.WindowState == WindowState.Maximized)
                source.WindowState = WindowState.Normal; // 最大化した窓は、元の大きさに戻してからつかむ（Chrome と同じ）
            source.UpdateLayout();
            Follow(source, tab, GrabInWindow(source, tab, grab), grab);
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
        // 見積もり（帯の余白 8,8 の位置にタブ）で置いておき、描いたあとで本当のタブの位置に合わせる
        window.Left = at.X - 8 - grab.X;
        window.Top = at.Y - 8 - grab.Y;
        window.Closed += (_, _) => detached.ReleaseWindow();
        BindBeforeShow(window);
        Cloak(window);
        window.Show();
        window.UpdateLayout();
        var offset = GrabInWindow(window, tab, grab);
        MoveTo(window, offset);
        window.Activate();
        Follow(window, tab, offset, grab);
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

    /// <summary>窓を、マウスの下につかんだ場所が来るように動かす。</summary>
    private static void MoveTo(Window window, Vector offset)
    {
        if (!GetCursorPos(out var cursor))
            return;
        var scale = VisualTreeHelper.GetDpi(window);
        window.Left = cursor.X / scale.DpiScaleX - offset.X;
        window.Top = cursor.Y / scale.DpiScaleY - offset.Y;
    }

    /// <summary>
    /// 左ボタンを離すまで、窓をマウスについて動かす（offset は窓の左上からつかんだ場所まで。DIP）。
    /// 別の窓のタブの帯に重ねたら、その窓へタブを入れてドラッグを続ける（メインの窓は入れない。分けた窓だけ）。帯の外で離したら、そこに窓を置く。
    /// 2026-11-24 ユーザー希望「タブをつかんだらそのウィンドウが半透明になって」: 動かしている間は窓を半透明にし、後ろが透けて見える（離したら戻す）。
    /// 2026-11-24 ユーザー指摘「タブを分離するときの動きがぎこちない。Chrome と全く同じにして。あとちょっと重い」: 前は描くたびにマウスの位置を読んで
    /// Left・Top を 1 つずつ書き換えていた（1 回の動きで窓を 2 回動かし、マウスより 1 こま遅れる）。Chrome と同じく、Windows の窓を動かす処理
    /// （タイトルバーをつかんで動かすのと同じ。WM_SYSCOMMAND の SC_DRAGMOVE）に任せる。マウスにぴったりついて動き、画面の端に寄せると
    /// スナップ（上で最大化・左右で半分）も効く。帯に重なったかは動くたびの WM_MOVING で見て、重なったら動かす処理を終えて（WM_CANCELMODE）その窓へ入れる。
    /// </summary>
    private static void Follow(Window window, ScreenTab tab, Vector offset, Point grab)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || HwndSource.FromHwnd(handle) is not { } source)
            return;
        var mergeable = window.DataContext is ShellViewModel { IsDetachedWindow: true };
        MainWindow? target = null;
        var targetAt = default(Point);
        // 2026-11-25 ユーザー指摘「2回目以降下に引っ張った時うまく動かなくなりました」: 1 回目に引き出した窓を元の窓の帯のすぐ下に置くと、
        // 2 回目に引き出した瞬間、マウスがその窓のタブの帯の上にあり、新しい窓にならずにすぐその窓へ入っていた。
        // 動かし始めたときにマウスの下にあった帯には、マウスが一度その帯から出るまで入らない
        var startedOver = GetCursorPos(out var start) ? StripUnder(window, new Point(start.X, start.Y)) : null;
        IntPtr Hook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (message != WmMoving || !mergeable || target is not null || !GetCursorPos(out var cursor))
                return IntPtr.Zero;
            var under = StripUnder(window, new Point(cursor.X, cursor.Y));
            if (startedOver is not null && !ReferenceEquals(under, startedOver))
                startedOver = null; // 帯から出た（または別の帯に移った）
            if (under is not null && !ReferenceEquals(under, startedOver))
            {
                target = under;
                targetAt = new Point(cursor.X, cursor.Y);
                PostMessage(hwnd, WmCancelMode, IntPtr.Zero, IntPtr.Zero); // 動かす処理を終える（Chrome の EndMoveLoop と同じ）
            }
            return IntPtr.Zero;
        }
        MoveTo(window, offset); // つかんだ場所をマウスの下に（動かす処理は、始めたときのマウスと窓の位置の差を保つ）
        SetTranslucent(window, true);
        source.AddHook(Hook);
        try
        {
            if ((GetAsyncKeyState(SystemParameters.SwapButtons ? VkRButton : VkLButton) & 0x8000) != 0)
            {
                ReleaseCapture(); // WPF のマウスの捕まえを放してから（捕まえたままだと動かす処理がすぐ終わる）
                SendMessage(handle, WmSysCommand, (IntPtr)ScDragMove, IntPtr.Zero); // 左ボタンを離すまで戻らない
            }
        }
        finally
        {
            source.RemoveHook(Hook);
            if (window.IsVisible)
                SetTranslucent(window, false);
        }
        if (target is not null && Merge(window, target, targetAt))
            TabDragReorder.Continue(target.Shell.ScreenTabBox, tab, grab.X); // 入った先の帯で、つかんだまま並べ替えを続ける（また帯の外へ出せば別の窓に分かれる）
    }

    private const int WmMoving = 0x0216;
    private const int WmCancelMode = 0x001F;
    private const int WmSysCommand = 0x0112;

    /// <summary>SC_MOVE に HTCAPTION（2）を足したもの: タイトルバーをつかんだのと同じく、今のマウスの位置から動かす（WPF の DragMove と同じ）。</summary>
    private const int ScDragMove = 0xF012;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    private static extern bool PostMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    /// <summary>画面上の点（物理ピクセル）の下にタブの帯がある、ほかの窓。</summary>
    private static MainWindow? StripUnder(Window moving, Point screen) =>
        AllWindows().FirstOrDefault(w => !ReferenceEquals(w, moving) && w.IsVisible && w.WindowState != WindowState.Minimized
            && w.DataContext is ShellViewModel { IsViewerOnly: false } && w.Shell.IsOverTabStrip(screen));

    /// <summary>動かしていた窓（タブ 1 つ）のタブを、別の窓の帯の、その点の位置へ入れる。動かしていた窓は閉じる。</summary>
    private static bool Merge(Window moving, MainWindow target, Point screen)
    {
        if (moving.DataContext is not ShellViewModel shell || shell.ScreenTabs.Count != 1 || target.DataContext is not ShellViewModel into
            || shell.TakeTab(shell.ActiveTab, allowLast: true) is not { } transfer)
            return false;
        into.AttachTab(transfer, target.Shell.TabInsertIndexAt(screen));
        moving.Close();
        target.Activate();
        return true;
    }

    /// <summary>動かしている窓の透け具合（0〜255）。</summary>
    private const byte DragAlpha = 170;

    /// <summary>窓を半透明にする・戻す（WS_EX_LAYERED と SetLayeredWindowAttributes。WPF の AllowsTransparency は作ったあとでは変えられない）。</summary>
    private static void SetTranslucent(Window window, bool on)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero)
            return;
        var style = GetWindowLong(handle, GwlExStyle);
        if (on)
        {
            SetWindowLong(handle, GwlExStyle, style | WsExLayered);
            SetLayeredWindowAttributes(handle, 0, DragAlpha, LwaAlpha);
        }
        else if ((style & WsExLayered) != 0)
        {
            SetLayeredWindowAttributes(handle, 0, 255, LwaAlpha);
            SetWindowLong(handle, GwlExStyle, style & ~WsExLayered);
        }
    }

    private const int GwlExStyle = -20;
    private const int WsExLayered = 0x00080000;
    private const int LwaAlpha = 0x2;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, int flags);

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

    private const int VkLButton = 0x01;
    private const int VkRButton = 0x02;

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
}
