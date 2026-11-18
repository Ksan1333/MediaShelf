using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// タブを別の窓に分ける（2026-11-18 ユーザー希望「Google みたいに完全にタブで分離できるようにしてほしい。分離したタブにはサイドバーは表示しない」）。
/// Chrome と同じく、タブを帯の外へドラッグすると、そのタブだけの新しい窓ができてマウスについて動く。
/// 離したところが別の窓のタブの帯の上なら、その窓に戻る（窓は閉じる）。分けた窓のタブが 1 つだけなら、タブをドラッグすると窓ごと動く。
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
    /// </summary>
    internal static void TearOff(ListBox list, ShellViewModel shell, ScreenTab tab, Point grab)
    {
        if (_group is not { } group || Window.GetWindow(list) is not { } source || !GetCursorPos(out var cursor))
            return;
        var scale = VisualTreeHelper.GetDpi(source);
        var at = new Point(cursor.X / scale.DpiScaleX, cursor.Y / scale.DpiScaleY);
        // つかんだ場所を、窓の中のどこに置くか（タブの帯の左上の余白＋タブの中の位置）
        var tabLeft = list.ItemContainerGenerator.ContainerFromItem(tab) is FrameworkElement container ? container.TranslatePoint(new Point(0, 0), list).X : 0;
        var listOrigin = list.TranslatePoint(new Point(0, 0), source);
        if (shell.ScreenTabs.Count == 1)
        {
            if (!shell.IsDetachedWindow)
                return;
            if (source.WindowState == WindowState.Maximized)
            {
                // 最大化した窓は、元の大きさに戻してからつかむ（Chrome と同じ）
                source.WindowState = WindowState.Normal;
                listOrigin = list.TranslatePoint(new Point(0, 0), source);
            }
            var offset = new Vector(listOrigin.X + tabLeft + grab.X, listOrigin.Y + grab.Y);
            Follow(source, offset);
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
        // 新しい窓では、移したタブがいちばん左（帯の余白 8,8 の位置）にある
        var grabInWindow = new Vector(8 + grab.X, 8 + grab.Y);
        window.Left = at.X - grabInWindow.X;
        window.Top = at.Y - grabInWindow.Y;
        window.Closed += (_, _) => detached.ReleaseWindow();
        window.Show();
        window.Activate();
        Follow(window, grabInWindow);
    }

    /// <summary>左ボタンを離すまで、窓をマウスについて動かす（offset は窓の左上からつかんだ場所まで。DIP）。離したら、別の窓の帯の上か調べる。</summary>
    private static void Follow(Window window, Vector offset)
    {
        var button = SystemParameters.SwapButtons ? VkRButton : VkLButton;
        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            var released = (GetAsyncKeyState(button) & 0x8000) == 0;
            if (GetCursorPos(out var cursor) && !released)
            {
                var scale = VisualTreeHelper.GetDpi(window);
                window.Left = cursor.X / scale.DpiScaleX - offset.X;
                window.Top = cursor.Y / scale.DpiScaleY - offset.Y;
                return;
            }
            CompositionTarget.Rendering -= onFrame;
            DropOnStrip(window, new Point(cursor.X, cursor.Y));
        };
        CompositionTarget.Rendering += onFrame;
    }

    /// <summary>動かしていた窓（タブ 1 つ）を、別の窓のタブの帯の上で離した: その窓へタブを入れ、動かしていた窓は閉じる。</summary>
    private static void DropOnStrip(Window moving, Point screen)
    {
        if (moving.DataContext is not ShellViewModel shell || shell.ScreenTabs.Count != 1)
            return;
        var target = AllWindows().FirstOrDefault(w => !ReferenceEquals(w, moving) && w.IsVisible && w.WindowState != WindowState.Minimized
            && w.DataContext is ShellViewModel { IsViewerOnly: false } && w.Shell.IsOverTabStrip(screen));
        if (target is null || target.DataContext is not ShellViewModel into || shell.TakeTab(shell.ActiveTab, allowLast: true) is not { } transfer)
            return;
        into.AttachTab(transfer, target.Shell.TabInsertIndexAt(screen));
        moving.Close();
        target.Activate();
    }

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
