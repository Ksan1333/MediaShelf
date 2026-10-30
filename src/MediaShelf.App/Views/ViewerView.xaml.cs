using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ビューアのマウス操作。ホイール＝ページ送り、Ctrl＋ホイール＝拡大縮小（§5.5 の初期操作）。
/// 拡大中はドラッグで動かす。クリックではページを送らない（v0.32.0）。
/// </summary>
public partial class ViewerView : UserControl
{
    private Point? _dragFrom;
    private Point _dragOffset;
    private bool _dragged;

    public ViewerView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        PageHost.MouseLeftButtonDown += OnDragStart;
        PageHost.MouseMove += OnDragMove;
    }

    private ViewerViewModel? Viewer => DataContext as ViewerViewModel;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ViewerViewModel old)
            old.PropertyChanged -= OnViewerChanged;
        if (e.NewValue is ViewerViewModel viewer)
        {
            viewer.PropertyChanged += OnViewerChanged;
            UpdateHostSize();
            Dispatcher.BeginInvoke(() => Focus());
        }
    }

    private void OnViewerChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ViewerViewModel.Zoom))
            UpdateHostSize();
    }

    private void OnViewportChanged(object sender, SizeChangedEventArgs e) => UpdateHostSize();

    /// <summary>ページの枠を「見えている広さ × 拡大率」にする（1 なら画面に合わせ、それより大きければスクロールできる）。</summary>
    private void UpdateHostSize()
    {
        var zoom = Viewer?.Zoom ?? 1;
        var width = PageScroller.ActualWidth;
        var height = PageScroller.ActualHeight;
        if (width <= 0 || height <= 0)
            return;
        // 画面に合わせているときはスクロールバーを出さない（出すと見える広さが変わり、枠がはみ出してスクロールバーが残る）
        var bars = zoom <= 1 ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        PageScroller.HorizontalScrollBarVisibility = bars;
        PageScroller.VerticalScrollBarVisibility = bars;
        PageHost.Width = width * zoom;
        PageHost.Height = height * zoom;
        if (zoom <= 1)
        {
            PageScroller.ScrollToHorizontalOffset(0);
            PageScroller.ScrollToVerticalOffset(0);
        }
    }

    private void OnPageWheel(object sender, MouseWheelEventArgs e)
    {
        if (Viewer is not { } viewer)
            return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            (e.Delta > 0 ? viewer.ZoomInCommand : viewer.ZoomOutCommand).Execute(null);
            e.Handled = true;
        }
        else if (viewer.Zoom <= 1)
        {
            if (e.Delta < 0)
                viewer.Next();
            else
                viewer.Previous();
            e.Handled = true;
        }
        // 拡大中はスクロール（縦に動かす）
    }

    private void OnDragStart(object sender, MouseButtonEventArgs e)
    {
        _dragFrom = e.GetPosition(PageScroller);
        _dragOffset = new Point(PageScroller.HorizontalOffset, PageScroller.VerticalOffset);
        _dragged = false;
        PageHost.CaptureMouse();
    }

    private void OnDragMove(object sender, MouseEventArgs e)
    {
        if (_dragFrom is not { } from || e.LeftButton != MouseButtonState.Pressed)
            return;
        var delta = e.GetPosition(PageScroller) - from;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) > 4)
            _dragged = true;
        if (_dragged && Viewer?.Zoom > 1)
        {
            PageScroller.ScrollToHorizontalOffset(_dragOffset.X - delta.X);
            PageScroller.ScrollToVerticalOffset(_dragOffset.Y - delta.Y);
        }
    }

    /// <summary>しおり・目次の一覧をボタンの下に出す。</summary>
    private void OnMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.DataContext = button.DataContext;
            menu.IsOpen = true;
        }
    }

    /// <summary>ドラッグを終える。クリックではページを送らない（v0.32.0。2026-10-30 ユーザー希望。送るのはキー・ホイール・ボタン）。</summary>
    private void OnPageMouseUp(object sender, MouseButtonEventArgs e)
    {
        PageHost.ReleaseMouseCapture();
        _dragFrom = null;
    }
}
