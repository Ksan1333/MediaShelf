using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 設定の画面（v0.65.0）。タブの切り替えと、メディアの行をドラッグして並べ替える（v0.65.0。2026-11-04 ユーザー希望「上矢印下矢印ではなくドラッグアンドドロップで並び替え出来るようにしたい」）。
// 取っ手（≡）をつかんで動かし、落とす位置に紫の線を出す。
public partial class ShellView
{
    private Point? _mediaDragStart;
    private MediaRow? _mediaDragRow;

    private void OnMediaGripDown(object sender, MouseButtonEventArgs e)
    {
        _mediaDragRow = (sender as FrameworkElement)?.DataContext as MediaRow;
        _mediaDragStart = _mediaDragRow is null ? null : e.GetPosition(MediaList);
        e.Handled = _mediaDragRow is not null;
    }

    private void OnMediaGripMove(object sender, MouseEventArgs e)
    {
        if (_mediaDragStart is not { } start || _mediaDragRow is not { } row || e.LeftButton != MouseButtonState.Pressed)
            return;
        var delta = e.GetPosition(MediaList) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _mediaDragStart = null;
        try
        {
            DragDrop.DoDragDrop(MediaList, new DataObject(typeof(MediaRow), row), DragDropEffects.Move);
        }
        finally
        {
            _mediaDragRow = null;
            MediaDropLine.Visibility = Visibility.Collapsed;
        }
    }

    private void OnMediaGripUp(object sender, MouseButtonEventArgs e)
    {
        _mediaDragStart = null;
        _mediaDragRow = null;
    }

    private void OnMediaDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.Data.GetDataPresent(typeof(MediaRow)))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        var (_, lineY) = MediaGapAt(e.GetPosition(MediaList).Y);
        MediaDropLine.Margin = new Thickness(0, Math.Max(0, lineY - 1), 0, 0);
        MediaDropLine.Visibility = Visibility.Visible;
    }

    private void OnMediaDragLeave(object sender, DragEventArgs e) => MediaDropLine.Visibility = Visibility.Collapsed;

    private void OnMediaDrop(object sender, DragEventArgs e)
    {
        MediaDropLine.Visibility = Visibility.Collapsed;
        if (e.Data.GetData(typeof(MediaRow)) is not MediaRow row || DataContext is not ShellViewModel shell)
            return;
        var from = shell.MediaRows.ToList().FindIndex(r => r.Media.Id == row.Media.Id);
        if (from < 0)
            return;
        var (gap, _) = MediaGapAt(e.GetPosition(MediaList).Y);
        shell.MoveMediaTo(row.Media.Id, ShellViewModel.DropIndex(from, gap));
        e.Handled = true;
    }

    /// <summary>マウスの高さから、落とす隙間（0 = 先頭の前、行数 = 最後の後ろ）と線を引く高さを求める。</summary>
    private (int Gap, double LineY) MediaGapAt(double y)
    {
        var count = MediaList.Items.Count;
        var lastBottom = 0.0;
        for (var i = 0; i < count; i++)
        {
            if (MediaList.ItemContainerGenerator.ContainerFromIndex(i) is not FrameworkElement item || !item.IsVisible)
                continue;
            var top = item.TransformToAncestor(MediaList).Transform(new Point(0, 0)).Y;
            if (y < top + item.ActualHeight / 2)
                return (i, top);
            lastBottom = top + item.ActualHeight;
        }
        return (count, lastBottom);
    }

    /// <summary>行をダブルクリックしても設定（歯車）を開く。チェック・ボタンの上は除く。</summary>
    private void OnMediaRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2 || e.OriginalSource is not DependencyObject source || IsInside<System.Windows.Controls.Primitives.ButtonBase>(source))
            return;
        if ((sender as FrameworkElement)?.DataContext is MediaRow row && DataContext is ShellViewModel shell)
        {
            shell.EditMediaCommand.Execute(row);
            e.Handled = true;
        }
    }

    private static bool IsInside<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T)
                return true;
            element = element is Visual ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        }
        return false;
    }

    /// <summary>設定のタブを替えたら、上から見せる（v0.65.0）。</summary>
    private void OnSettingsTabChanged(object sender, SelectionChangedEventArgs e) => SettingsScroll?.ScrollToTop();
}
