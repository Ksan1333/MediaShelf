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

    /// <summary>押したところの、タブの左端からの横の位置（ドラッグ中もこの位置をマウスの下に保つ）。</summary>
    private static double _grab;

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
        if (sender is not ListBox list || e.OriginalSource is not DependencyObject source || IsInButton(source, list))
            return;
        _pressed = ItemsControl.ContainerFromElement(list, source) as ListBoxItem;
        _start = e.GetPosition(list);
        if (_pressed is null)
            return;
        _grab = e.GetPosition(_pressed).X;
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
        if (sender is not ListBox list || _pressed is not { DataContext: ScreenTab tab } item || e.LeftButton != MouseButtonState.Pressed
            || list.DataContext is not ShellViewModel shell)
            return;
        var point = e.GetPosition(list);
        // 2026-11-24: タブが 1 つだけの窓は、つかんで動かし始めたら窓ごとマウスについて動く（Chrome と同じ。TabWindows.MovesWholeWindow）
        var tornOut = IsTornOut(list, e) || (TabWindows.MovesWholeWindow(shell) && (point - _start).Length >= SystemParameters.MinimumHorizontalDragDistance);
        if (!_dragging)
        {
            if (Math.Abs(point.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance && !tornOut)
                return;
            _dragging = true;
            TabStripPanel.DraggedItem = tab;
            item.CaptureMouse();
        }
        // 2026-11-18: 帯の外（上下に離れた・窓の外）へ出したら、別の窓に分ける（Chrome と同じ）
        if (tornOut && TabWindows.CanTearOff(shell, tab))
        {
            var grab = new Point(_grab, e.GetPosition(item).Y);
            End();
            e.Handled = true;
            TabWindows.TearOff(list, shell, tab, grab);
            return;
        }
        if (VisualTreeHelper.GetParent(item) is not Panel panel || item.ActualWidth <= 0)
            return;
        // マウスについて動く左端（帯の外へは出さない）と、その真ん中が入る場所
        var left = Math.Clamp(e.GetPosition(panel).X - _grab, 0, Math.Max(0, panel.ActualWidth - item.ActualWidth));
        var index = Math.Clamp((int)((left + item.ActualWidth / 2) / item.ActualWidth), 0, shell.ScreenTabs.Count - 1);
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
        var shift = TabStripPanel.Shift(item);
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.X = left - VisualTreeHelper.GetOffset(item).X;
        e.Handled = true;
    }

    /// <summary>
    /// 別の窓から帯に入ってきたタブを、つかんだままのドラッグとして続ける（2026-11-24 ユーザー希望「もっと Chrome みたいにしたい」。TabWindows.Follow）。
    /// grabX はつかんだ場所の、タブの左端からの横の位置。ボタンを離していたら何もしない。
    /// </summary>
    internal static void Continue(ListBox list, ScreenTab tab, double grabX)
    {
        End();
        if (Mouse.LeftButton != MouseButtonState.Pressed)
            return;
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(tab) is not ListBoxItem item)
            return;
        _pressed = item;
        _grab = Math.Clamp(grabX, 0, Math.Max(0, item.ActualWidth));
        _start = Mouse.GetPosition(list);
        _dragging = true;
        TabStripPanel.DraggedItem = tab;
        if (!item.CaptureMouse())
        {
            End();
            return;
        }
        // 入ったタブを、すぐにマウスの下へ（次のマウスの動きを待たない）
        if (VisualTreeHelper.GetParent(item) is Panel panel && item.ActualWidth > 0)
        {
            var left = Math.Clamp(Mouse.GetPosition(panel).X - _grab, 0, Math.Max(0, panel.ActualWidth - item.ActualWidth));
            var shift = TabStripPanel.Shift(item);
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.X = left - VisualTreeHelper.GetOffset(item).X;
        }
    }

    private static void OnUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragging)
            e.Handled = true; // 離したときにタブを選び直したり閉じたりしない
        End();
    }

    private static void OnLost(object sender, MouseEventArgs e)
    {
        if (_dragging && Mouse.Captured is null)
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
        if (dragged && item is not null)
            TabStripPanel.SettleDragged(item);
    }

    /// <summary>
    /// タブの並び（帯の下に寄せてあり、下の端は帯の下の端と同じ）から上下にこれだけ離れたら、タブを窓から引き出したとみなす。
    /// 2026-11-25 ユーザー希望「もっと早く、判定を緩くできないか？」で 32 から縮めた（Chrome は 15）。
    /// 一度 14 にし、別の窓に入る範囲も帯の上下 8 まで広げたら「なんか引き出しが全然できなくなった」: 外す所と戻る所の間が 6 しかなく、
    /// 外れた直後にマウスが少し上に揺れるだけで元の窓に戻っていた。Chrome と同じく、入るのは帯の内側だけ（ShellView.IsOverTabStrip）にし、間を 16 空けた。
    /// そのあと 2026-11-25 ユーザー指示「試しに距離を16から5にしてみて」で 5 にした（試し）。
    /// </summary>
    private const double TearDistance = 5;

    /// <summary>マウスがタブの帯から上下に離れた、または窓の外に出た。</summary>
    private static bool IsTornOut(ListBox list, MouseEventArgs e)
    {
        var point = e.GetPosition(list);
        if (point.Y < -TearDistance || point.Y > list.ActualHeight + TearDistance)
            return true;
        if (Window.GetWindow(list) is not { } window)
            return false;
        var inWindow = e.GetPosition(window);
        return inWindow.X < 0 || inWindow.X > window.ActualWidth;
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
