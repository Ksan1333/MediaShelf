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
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        if (sender is not ListBox list || _pressed is not { DataContext: ScreenTab tab } item || e.LeftButton != MouseButtonState.Pressed
            || list.DataContext is not ShellViewModel shell)
            return;
        var point = e.GetPosition(list);
        if (!_dragging)
        {
            if (Math.Abs(point.X - _start.X) < SystemParameters.MinimumHorizontalDragDistance)
                return;
            _dragging = true;
            item.CaptureMouse();
        }
        var index = IndexAt(list, point.X);
        if (index < 0 || index == shell.ScreenTabs.IndexOf(tab))
            return;
        shell.MoveTab(tab, index);
        list.SelectedItem = shell.ActiveTab; // 並べ替えで選択が外れないように
        // 項目の入れ物は作り直されるので、新しい入れ物で捕まえ直す
        list.UpdateLayout();
        if (list.ItemContainerGenerator.ContainerFromItem(tab) is ListBoxItem moved)
        {
            _pressed = moved;
            moved.CaptureMouse();
        }
        e.Handled = true;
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
        _pressed = null;
        _dragging = false;
        if (item is not null && ReferenceEquals(Mouse.Captured, item))
            item.ReleaseMouseCapture();
    }

    /// <summary>x（ListBox の中の横の位置）にあるタブの番号。端より外なら最初・最後。</summary>
    internal static int IndexAt(ListBox list, double x)
    {
        var count = list.Items.Count;
        if (count == 0)
            return -1;
        for (var i = 0; i < count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement container)
                continue;
            var left = container.TranslatePoint(new Point(0, 0), list).X;
            if (x < left + container.ActualWidth)
                return i;
        }
        return count - 1;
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
