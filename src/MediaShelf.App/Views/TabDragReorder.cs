using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 画面のタブをドラッグで並べ替える（2026-11-12 ユーザー希望）。
/// 押したタブを横に動かすと、マウスの下のタブの位置へその場で移す（ブラウザーのタブと同じ）。
/// 2026-11-12「タブをアニメーションのように塗るっと動くようにしたい」: 動かしているタブはマウスについて動き、
/// タブの真ん中がとなりのタブの真ん中を越えたら入れ替える（となりは TabStripPanel がすべらせる）。離すと置き場所へすべって収まる。
/// マウスを捕まえる（SelectOnPress は ListBox 自身の捕まえだけを放すので、ここで捕まえるのはタブの項目）。× のボタンから始めたドラッグは無視する。
/// 2026-12-16 ユーザー希望「タブ分離がもさつくので直して。理想は、タブの角丸長方形だけがフヨフヨする感じ」: 帯の外へ出したら、タブの札だけを浮かせ（<see cref="TabFloat"/>）、
/// マウスは最後までこのタブで捕まえておく。離した所で、窓に分ける・別の窓の帯へ入れる・並べ替えるを決める（TabWindows.Drop）。Esc で取りやめる。
/// </summary>
public static class TabDragReorder
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(TabDragReorder), new PropertyMetadata(false, OnChanged));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    private static ListBoxItem? _pressed;
    private static Point _start;
    private static bool _dragging;

    /// <summary>押したところの、タブの左上からの位置（ドラッグ中もこの位置をマウスの下に保つ）。</summary>
    private static Point _grab;

    /// <summary>帯の外へ引き出したタブの札（引き出していなければ null）と、引き出した帯。</summary>
    private static TabFloat? _float;
    private static ListBox? _floatFrom;

    /// <summary>今すき間をあけている帯。</summary>
    private static TabStripPanel? _gap;

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
            return;
        list.PreviewMouseLeftButtonDown -= OnDown;
        list.PreviewMouseMove -= OnMove;
        list.PreviewMouseLeftButtonUp -= OnUp;
        list.LostMouseCapture -= OnLost;
        if (e.NewValue is not true)
            return;
        list.PreviewMouseLeftButtonDown += OnDown;
        list.PreviewMouseMove += OnMove;
        list.PreviewMouseLeftButtonUp += OnUp;
        list.LostMouseCapture += OnLost;
    }

    private static void OnDown(object sender, MouseButtonEventArgs e)
    {
        _dragging = false;
        _pressed = null;
        if (_float is not null)
            CancelFloat();
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject source || IsInButton(source, list))
            return;
        _pressed = ItemsControl.ContainerFromElement(list, source) as ListBoxItem;
        _start = e.GetPosition(list);
        if (_pressed is null)
            return;
        _grab = e.GetPosition(_pressed);
        if (_pressed.DataContext is ScreenTab tab)
            list.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () => HoldPress(list, tab));
    }

    /// <summary>
    /// 押したタブでマウスを捕まえる（押したあと、選ぶ処理が済んでから）。2026-11-25 ユーザー指摘「別のタブを開いているとき」タブが分離しない:
    /// 前はドラッグが始まるまで捕まえていなかった（SelectOnPress が ListBox の捕まえを放す）。開いていないタブを押すと、その画面への切り替えで
    /// 少し止まり、その間に真下へ引いたマウスがタブの並びの外へ出て、動きが届かず外す判定まで行かなかった。
    /// 切り替えで項目の入れ物が作り直されていることがあるので、タブから入れ物を探し直す。
    /// </summary>
    private static void HoldPress(ListBox list, ScreenTab tab)
    {
        if (_pressed is null || _dragging || Mouse.LeftButton != MouseButtonState.Pressed || Mouse.Captured is not null)
            return;
        if (list.ItemContainerGenerator.ContainerFromItem(tab) is not ListBoxItem item)
            return;
        _pressed = item;
        item.CaptureMouse();
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        if (_float is not null)
        {
            e.Handled = true; // 札は描くたびにマウスへついて動く（TabFloat）
            return;
        }
        if (sender is not ListBox list || _pressed is not { DataContext: ScreenTab tab } item || e.LeftButton != MouseButtonState.Pressed
            || list.DataContext is not ShellViewModel shell || VisualTreeHelper.GetParent(item) is not TabStripPanel panel)
            return;
        var point = e.GetPosition(list);
        var tornOut = IsTornOut(list, e);
        if (!_dragging)
        {
            if (Math.Abs(panel.Along(point) - panel.Along(_start)) < SystemParameters.MinimumHorizontalDragDistance && !tornOut)
                return;
            _dragging = true;
            TabStripPanel.DraggedItem = tab;
            item.CaptureMouse();
        }
        // 2026-11-18: 帯の外（帯から離れた・窓の外）へ出したら、別の窓に分ける。2026-12-16: 離すまでは札だけが浮く
        if (tornOut && TabWindows.CanTearOff(shell, tab))
        {
            Lift(list, panel, item, tab);
            e.Handled = true;
            return;
        }
        if (panel.TabLength <= 0)
            return;
        // マウスについて動く端（帯の外へは出さない）と、その真ん中が入る場所
        var at = Math.Clamp(panel.Along(e.GetPosition(panel)) - panel.Along(_grab), 0, Math.Max(0, panel.Extent - panel.TabLength));
        var index = Math.Clamp((int)((at + panel.TabLength / 2) / panel.TabLength), 0, shell.ScreenTabs.Count - 1);
        if (index != shell.ScreenTabs.IndexOf(tab))
        {
            shell.MoveTab(tab, index);
            list.SelectedItem = shell.ActiveTab; // 並べ替えで選択が外れないように
            // 項目の入れ物は作り直されることがあるので、新しい入れ物で捕まえ直す
            list.UpdateLayout();
            if (list.ItemContainerGenerator.ContainerFromItem(tab) is ListBoxItem moved)
            {
                _pressed = item = moved;
                if (!ReferenceEquals(Mouse.Captured, moved))
                    moved.CaptureMouse();
            }
        }
        panel.Place(item, at);
        e.Handled = true;
    }

    /// <summary>タブを帯から引き出す: 帯では場所をつめ、札を浮かせる。マウスは元のタブの入れ物で捕まえたまま（離すまで動きが届く）。</summary>
    private static void Lift(ListBox list, TabStripPanel panel, ListBoxItem item, ScreenTab tab)
    {
        _float = new TabFloat(item, _grab) { Owner = Window.GetWindow(list) };
        _floatFrom = list;
        panel.Place(item, panel.Along((Point)VisualTreeHelper.GetOffset(item)));
        item.Opacity = 0;
        panel.SetLifted(tab);
        _float.Start(OnFloatTick);
        if (!ReferenceEquals(Mouse.Captured, item))
            item.CaptureMouse();
    }

    /// <summary>札が動いている間、描くたび: 重ねた帯にすき間をあける。Esc で取りやめる。</summary>
    private static void OnFloatTick()
    {
        if (_float is null)
            return;
        if (TabWindows.IsEscapeDown())
        {
            CancelFloat();
            return;
        }
        var over = TabWindows.StripUnderCursor(out var along);
        if (!ReferenceEquals(over, _gap))
        {
            if (_gap is not null)
                _gap.GapIndex = -1;
            _gap = over;
        }
        if (over is not null)
            over.GapIndex = over.InsertIndexAt(along);
    }

    /// <summary>引き出すのをやめて、元の場所へ戻す。</summary>
    private static void CancelFloat()
    {
        EndFloat();
        End();
    }

    /// <summary>札を消し、すき間と、引き出したタブの場所を元に戻す。</summary>
    private static void EndFloat()
    {
        if (_float is not { } floating)
            return;
        _float = null;
        if (_gap is not null)
            _gap.GapIndex = -1;
        _gap = null;
        if (_pressed is { } item)
        {
            item.Opacity = 1;
            if (VisualTreeHelper.GetParent(item) is TabStripPanel panel)
                panel.SetLifted(null);
        }
        if (TabStripPanel.LiftedItem is not null && _floatFrom is not null && TabWindows.PanelOf(_floatFrom) is { } from)
            from.SetLifted(null);
        _floatFrom = null;
        floating.FadeOut();
    }

    private static void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
            e.Handled = true; // 離したときにタブを選び直したり閉じたりしない
        if (_float is not null && _floatFrom is { DataContext: ShellViewModel shell } list && _pressed is { DataContext: ScreenTab tab })
        {
            var grab = _grab;
            var over = _gap;
            var index = over?.GapIndex ?? -1;
            EndFloat();
            End();
            TabWindows.Drop(list, shell, tab, grab, over, index);
            return;
        }
        End();
    }

    private static void OnLost(object sender, MouseEventArgs e)
    {
        if (!_dragging || Mouse.Captured is not null)
            return;
        EndFloat(); // ほかの窓に切り替わったなど: 取りやめる
        End();
    }

    private static void End()
    {
        var item = _pressed;
        var dragged = _dragging;
        _pressed = null;
        _dragging = false;
        TabStripPanel.DraggedItem = null;
        if (item is not null && ReferenceEquals(Mouse.Captured, item))
            item.ReleaseMouseCapture();
        if (dragged && item is not null && VisualTreeHelper.GetParent(item) is TabStripPanel panel)
            panel.SettleDragged(item);
    }

    /// <summary>
    /// タブの並びからこれだけ離れたら、タブを引き出したとみなす。2026-11-25 ユーザー希望「もっと早く、判定を緩くできないか？」で 32 から縮め、
    /// 同日「試しに距離を16から5にしてみて」で 5 にした。2026-12-16: 引き出しても札が浮くだけで、帯に戻せばその場に入るので、5 のまま。
    /// </summary>
    private const double TearDistance = 5;

    /// <summary>マウスがタブの帯から離れた（横の帯なら上下、縦の帯なら左右）、または窓の外に出た。</summary>
    private static bool IsTornOut(ListBox list, MouseEventArgs e)
    {
        var point = e.GetPosition(list);
        var vertical = TabWindows.PanelOf(list) is { Orientation: Orientation.Vertical };
        var (across, size) = vertical ? (point.X, list.ActualWidth) : (point.Y, list.ActualHeight);
        if (across < -TearDistance || across > size + TearDistance)
            return true;
        if (Window.GetWindow(list) is not { } window)
            return false;
        var inWindow = e.GetPosition(window);
        return vertical ? inWindow.Y < 0 || inWindow.Y > window.ActualHeight : inWindow.X < 0 || inWindow.X > window.ActualWidth;
    }

    private static bool IsInButton(DependencyObject source, DependencyObject stop)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, stop); node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
        {
            if (node is ButtonBase)
                return true;
        }
        return false;
    }
}
