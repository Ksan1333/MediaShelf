using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 新着の整理の左のツリー（2026-11-12 ユーザー希望「Android Studio のプロジェクトのように、入れる先のフォルダーを入れ子で出して、
// 複数選んでドラッグ＆ドロップで移したい」）。カード・リストの作品をドラッグして、ツリーのフォルダーに落とすとそこへ移す。
// 複数選んだ作品の 1 つを押したときは、離すまで選択を変えない（エクスプローラーと同じ。動かさずに離せばその作品だけを選ぶ）。
public partial class ShellView
{
    /// <summary>ドラッグで渡す作品の一覧（IReadOnlyList&lt;WorkRow&gt;）の形式。</summary>
    private const string WorkRowsFormat = "MediaShelf.WorkRows";

    /// <summary>ツリーの上で止めたら開くまでの時間。</summary>
    private static readonly TimeSpan HoverExpandDelay = TimeSpan.FromMilliseconds(700);

    private WorkRow? _workDragRow;
    private Point _workDragStart;
    private bool _workDragDeferredClick;
    private TreeViewItem? _dropTarget;
    private DateTime _dropTargetSince;

    private void OnWorkDragPress(object sender, MouseButtonEventArgs e)
    {
        _workDragRow = null;
        _workDragDeferredClick = false;
        if (DataContext is not ShellViewModel { ShowFolderTree: true } shell || sender is not IInputElement area
            || WorkRowAt(e.OriginalSource as DependencyObject, sender as DependencyObject) is not { } row)
            return;
        _workDragRow = row;
        _workDragStart = e.GetPosition(area);
        // 選んだ作品の 1 つを押した: 離すまで選択を変えない（そのままドラッグすれば全部を移せる）
        if (Keyboard.Modifiers == ModifierKeys.None && e.ClickCount == 1 && row.IsSelected && shell.IsMultiSelected)
        {
            _workDragDeferredClick = true;
            e.Handled = true;
        }
    }

    private void OnWorkDragMove(object sender, MouseEventArgs e)
    {
        if (_workDragRow is not { } row || e.LeftButton != MouseButtonState.Pressed || sender is not DependencyObject area
            || DataContext is not ShellViewModel shell)
            return;
        var point = e.GetPosition((IInputElement)area);
        if (Math.Abs(point.X - _workDragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(point.Y - _workDragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        var rows = shell.DragTargetsOf(row);
        _workDragRow = null;
        _workDragDeferredClick = false;
        if (rows.Count == 0)
            return;
        var data = new DataObject();
        data.SetData(WorkRowsFormat, rows);
        DragDrop.DoDragDrop(area, data, DragDropEffects.Move);
        ClearDropTarget();
    }

    private void OnWorkDragRelease(object sender, MouseButtonEventArgs e)
    {
        if (_workDragDeferredClick && _workDragRow is { } row && DataContext is ShellViewModel shell)
        {
            // 動かさずに離した: ふつうのクリックと同じく、その作品だけを選ぶ
            if (sender is ListView list)
            {
                list.SelectedItems.Clear();
                list.SelectedItem = row;
            }
            else
                shell.ClickCommand.Execute(row);
        }
        _workDragRow = null;
        _workDragDeferredClick = false;
    }

    /// <summary>source から上へたどって、作品（カード・リストの行）を探す。stop まで来たらやめる。</summary>
    private static WorkRow? WorkRowAt(DependencyObject? source, DependencyObject? stop)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, stop); node = ParentOf(node))
        {
            if (node is FrameworkElement { DataContext: WorkRow row } element && (element is ListViewItem || element.Name == "Card"))
                return row;
        }
        return null;
    }

    /// <summary>フォルダー画面・タグ別の左のツリーで行を選んだ: そこを開く（2026-11-13）。</summary>
    private void OnSideTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // 押した・キーで動かしたときだけ開く（画面を移ったときに、今のタグの行を選び直したのでは開かない）
        if (e.NewValue is SideTreeNode node && DataContext is ShellViewModel shell && IsUserSelection())
            shell.OpenSideNode(node);
    }

    private static bool IsUserSelection() =>
        Mouse.LeftButton == MouseButtonState.Pressed
        || new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End, Key.PageUp, Key.PageDown }.Any(Keyboard.IsKeyDown);

    private void OnFolderTreeDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var item = DropItemAt(e.OriginalSource as DependencyObject);
        var ok = e.Data.GetDataPresent(WorkRowsFormat) && item?.DataContext is MoveDestination { Kind: DestinationKind.Folder };
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        if (!ReferenceEquals(item, _dropTarget))
        {
            ClearDropTarget();
            _dropTarget = item;
            _dropTargetSince = DateTime.UtcNow;
            if (ok && item is not null)
                item.IsSelected = true; // 落とす先を目立たせる
        }
        // しばらく止めたら中を開く（深いフォルダーへドラッグしたまま進める）
        else if (ok && item is { IsExpanded: false } && DateTime.UtcNow - _dropTargetSince > HoverExpandDelay)
            item.IsExpanded = true;
        AutoScroll(e);
    }

    private void OnFolderTreeDragLeave(object sender, DragEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && !FolderTree.IsAncestorOf(source))
            ClearDropTarget();
    }

    private async void OnFolderTreeDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var item = DropItemAt(e.OriginalSource as DependencyObject);
        ClearDropTarget();
        if (DataContext is not ShellViewModel shell || e.Data.GetData(WorkRowsFormat) is not IReadOnlyList<WorkRow> rows
            || item?.DataContext is not MoveDestination { Kind: DestinationKind.Folder } destination)
            return;
        try
        {
            await shell.DropOnDestinationAsync(rows, destination);
        }
        catch (Exception ex)
        {
            shell.StatusText = "移せませんでした: " + ex.Message;
        }
    }

    private static TreeViewItem? DropItemAt(DependencyObject? source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is TreeViewItem item)
                return item;
            if (node is TreeView)
                return null;
        }
        return null;
    }

    private void ClearDropTarget()
    {
        if (_dropTarget is { } item)
            item.IsSelected = false;
        _dropTarget = null;
    }

    /// <summary>ツリーの上端・下端の近くでは、ドラッグしたままスクロールする。</summary>
    private void AutoScroll(DragEventArgs e)
    {
        if (FindChild<ScrollViewer>(FolderTree) is not { } scroller)
            return;
        var y = e.GetPosition(FolderTree).Y;
        const double edge = 28;
        if (y < edge)
            scroller.LineUp();
        else if (y > FolderTree.ActualHeight - edge)
            scroller.LineDown();
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found)
                return found;
            if (FindChild<T>(child) is { } deeper)
                return deeper;
        }
        return null;
    }
}
