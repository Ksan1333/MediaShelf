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
        // 新着の整理（左の入れる先のツリーへ）と、フォルダー画面（一覧のフォルダー・左のツリーへ。2026-11-20）でドラッグできる
        // 2026-11-23: メディア別などのフォルダーの階層でも、作品をフォルダーのカードへドラッグして移せる
        if (DataContext is not ShellViewModel shell || !(shell.ShowFolderTree || shell.CanDragDiskFiles || shell.CanDragLibraryWorks) || sender is not IInputElement area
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
        var rows = shell.CanDragDiskFiles ? shell.DiskDragTargets(row) : shell.DragTargetsOf(row);
        _workDragRow = null;
        _workDragDeferredClick = false;
        if (rows.Count == 0)
            return;
        var data = new DataObject();
        data.SetData(WorkRowsFormat, rows);
        DragDrop.DoDragDrop(area, data, DragDropEffects.Move);
        ClearDropTarget();
        SetGalleryDropTarget(null);
        SetDiskTreeDropTarget(null);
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
        if (e.NewValue is SideTreeNode node && DataContext is ShellViewModel shell && sender is TreeView tree && IsUserSelection(tree))
            shell.OpenSideNode(node);
    }

    /// <summary>
    /// このツリーの中を押しているか、このツリーにいてキーで動かしているか。2026-12-15: 前は場所を見ていなかったので、一覧のスクロールバーなど
    /// ほかの所を押している間に裏の作業でツリーが作り直されると、WPF が選び直した先頭の行を開いて、絞り込みが「すべて」に戻ることがあった。
    /// </summary>
    private static bool IsUserSelection(TreeView tree) =>
        (tree.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed)
        || (tree.IsKeyboardFocusWithin
            && new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End, Key.PageUp, Key.PageDown }.Any(Keyboard.IsKeyDown));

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

    /// <summary>ツリー・一覧の上端・下端の近くでは、ドラッグしたままスクロールする。</summary>
    private void AutoScroll(DragEventArgs e) => AutoScroll(e, FolderTree);

    private static void AutoScroll(DragEventArgs e, FrameworkElement area)
    {
        if (FindChild<ScrollViewer>(area) is not { } scroller)
            return;
        var y = e.GetPosition(area).Y;
        const double edge = 28;
        if (y < edge)
            scroller.LineUp();
        else if (y > area.ActualHeight - edge)
            scroller.LineDown();
    }

    // ---- フォルダー画面: ファイルを一覧のフォルダー（カード・リストの行）・左のツリーへ落とす（2026-11-20 ユーザー指摘「フォルダなのにファイルを一覧のフォルダに移動できない」）----

    private GalleryItem? _galleryDropTarget;
    private SideTreeNode? _diskTreeDropTarget;
    private DateTime _diskTreeDropSince;

    /// <summary>ドラッグしているフォルダー画面のファイル（ほかのものなら null）。</summary>
    private static IReadOnlyList<WorkRow>? DraggedRows(DragEventArgs e) =>
        e.Data.GetDataPresent(WorkRowsFormat) ? e.Data.GetData(WorkRowsFormat) as IReadOnlyList<WorkRow> : null;

    /// <summary>source から上へたどって、一覧のフォルダー（カード・リストの行）を探す。stop まで来たらやめる。</summary>
    private static FolderItem? FolderItemAt(DependencyObject? source, DependencyObject? stop)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, stop); node = ParentOf(node))
        {
            if (node is FrameworkElement { DataContext: FolderItem folder } element && (element is ListViewItem || element.Name == "Card"))
                return folder;
        }
        return null;
    }

    /// <summary>source から上へたどって、フォルダーの階層のフォルダーのカード（行）を探す（2026-11-23）。</summary>
    private static string? TreeFolderKeyAt(DependencyObject? source, DependencyObject? stop)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, stop); node = ParentOf(node))
        {
            if (node is FrameworkElement { DataContext: GroupCard { FolderKey: { } key } } element && (element is ListViewItem || element.Name == "Card"))
                return key;
        }
        return null;
    }

    /// <summary>source から上へたどって、落とす先のカード（PC のフォルダー・フォルダーの階層のフォルダー）を探す。</summary>
    private static GalleryItem? DropCardAt(DependencyObject? source, DependencyObject? stop)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, stop); node = ParentOf(node))
        {
            if (node is FrameworkElement { DataContext: FolderItem or GroupCard { FolderKey: not null } } element && (element is ListViewItem || element.Name == "Card"))
                return (GalleryItem)element.DataContext;
        }
        return null;
    }

    /// <summary>落とす先のフォルダーのパス（PC のフォルダーのカード・行だけ）。</summary>
    private static string? DiskFolderPath(FolderItem? folder) => folder is { Location: { IsDisk: true, Path: { Length: > 0 } path } } ? path : null;

    private void OnGalleryDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var source = e.OriginalSource as DependencyObject;
        var card = DropCardAt(source, sender as DependencyObject);
        var ok = DataContext is ShellViewModel shell && DraggedRows(e) is { } rows
            && (shell.CanDropDiskFiles(rows, DiskFolderPath(card as FolderItem)) || shell.CanDropOnTreeFolder(rows, (card as GroupCard)?.FolderKey));
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        SetGalleryDropTarget(ok ? card : null);
        if (sender is FrameworkElement area)
            AutoScroll(e, area);
    }

    private void OnGalleryDragLeave(object sender, DragEventArgs e)
    {
        // 中の部品の間を動いたときにも届くので、一覧の外へ出たときだけ消す（消してすぐ付け直すとちらつく）
        if (sender is FrameworkElement area && !IsInside(area, e))
            SetGalleryDropTarget(null);
    }

    private async void OnGalleryDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var path = DiskFolderPath(FolderItemAt(e.OriginalSource as DependencyObject, sender as DependencyObject));
        var treeKey = TreeFolderKeyAt(e.OriginalSource as DependencyObject, sender as DependencyObject);
        SetGalleryDropTarget(null);
        if (DataContext is not ShellViewModel shell || DraggedRows(e) is not { } rows || (path is null && treeKey is null))
            return;
        try
        {
            if (path is not null)
                await shell.DropDiskFilesAsync(rows, path);
            else
                await shell.DropOnTreeFolderAsync(rows, treeKey!);
        }
        catch (Exception ex)
        {
            shell.StatusText = "移せませんでした: " + ex.Message;
        }
    }

    private void SetGalleryDropTarget(GalleryItem? item)
    {
        if (ReferenceEquals(item, _galleryDropTarget))
            return;
        if (_galleryDropTarget is { } old)
            old.IsDropTarget = false;
        _galleryDropTarget = item;
        if (item is not null)
            item.IsDropTarget = true;
    }

    private void OnDiskTreeDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var node = DropItemAt(e.OriginalSource as DependencyObject)?.DataContext as SideTreeNode;
        var ok = DataContext is ShellViewModel shell && DraggedRows(e) is { } rows && shell.CanDropDiskFiles(rows, node?.FolderPath);
        e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        if (!ReferenceEquals(node, _diskTreeDropTarget))
            _diskTreeDropSince = DateTime.UtcNow;
        SetDiskTreeDropTarget(node, ok);
        // しばらく止めたら中を開く（深いフォルダーへドラッグしたまま進める。選ぶとそのフォルダーを開いてしまうので、選ばずに目立たせる）
        if (node is { IsExpanded: false, FolderPath: not null } && DateTime.UtcNow - _diskTreeDropSince > HoverExpandDelay)
            node.IsExpanded = true;
        AutoScroll(e, DiskTreeView);
    }

    private void OnDiskTreeDragLeave(object sender, DragEventArgs e)
    {
        if (!IsInside(DiskTreeView, e))
            SetDiskTreeDropTarget(null);
    }

    private async void OnDiskTreeDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var path = (DropItemAt(e.OriginalSource as DependencyObject)?.DataContext as SideTreeNode)?.FolderPath;
        SetDiskTreeDropTarget(null);
        if (DataContext is not ShellViewModel shell || DraggedRows(e) is not { } rows || path is null)
            return;
        try
        {
            await shell.DropDiskFilesAsync(rows, path);
        }
        catch (Exception ex)
        {
            shell.StatusText = "移せませんでした: " + ex.Message;
        }
    }

    /// <summary>左のツリーで落とす先の行を目立たせる（落とせない行は覚えるだけで目立たせない）。</summary>
    private void SetDiskTreeDropTarget(SideTreeNode? node, bool highlight = true)
    {
        if (!ReferenceEquals(node, _diskTreeDropTarget) && _diskTreeDropTarget is { } old)
            old.IsDropTarget = false;
        _diskTreeDropTarget = node;
        if (node is not null)
            node.IsDropTarget = highlight;
    }

    /// <summary>ドラッグしている位置が area の中か。</summary>
    private static bool IsInside(FrameworkElement area, DragEventArgs e)
    {
        var point = e.GetPosition(area);
        return point.X >= 0 && point.Y >= 0 && point.X < area.ActualWidth && point.Y < area.ActualHeight;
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
