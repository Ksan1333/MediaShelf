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

    /// <summary>このドラッグで、タブを帯の外へ出して窓を分けられるか（分けた窓のタブが 1 つだけなら、窓ごと動かす）。</summary>
    internal static bool CanTearOff(ShellViewModel shell, ScreenTab tab) =>
        _group is not null && (shell.CanDetachTab(tab) || (shell.IsDetachedWindow && shell.ScreenTabs.Count == 1));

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
            if (!shell.IsDetachedWindow)
                return;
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
    /// 別の窓のタブの帯に重ねたら、その窓へタブを入れてドラッグを続ける。帯の外で離したら、そこに窓を置く。
    /// </summary>
    private static void Follow(Window window, ScreenTab tab, Vector offset, Point grab)
    {
        var button = SystemParameters.SwapButtons ? VkRButton : VkLButton;
        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            var released = (GetAsyncKeyState(button) & 0x8000) == 0;
            if (!GetCursorPos(out var cursor) || released || !window.IsVisible)
            {
                CompositionTarget.Rendering -= onFrame;
                return;
            }
            var scale = VisualTreeHelper.GetDpi(window);
            window.Left = cursor.X / scale.DpiScaleX - offset.X;
            window.Top = cursor.Y / scale.DpiScaleY - offset.Y;
            if (StripUnder(window, new Point(cursor.X, cursor.Y)) is { } target && Merge(window, target, new Point(cursor.X, cursor.Y)))
            {
                CompositionTarget.Rendering -= onFrame;
                // 入った先の帯で、つかんだまま並べ替えを続ける（また帯の外へ出せば別の窓に分かれる）
                TabDragReorder.Continue(target.Shell.ScreenTabBox, tab, grab.X);
            }
        };
        CompositionTarget.Rendering += onFrame;
    }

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
