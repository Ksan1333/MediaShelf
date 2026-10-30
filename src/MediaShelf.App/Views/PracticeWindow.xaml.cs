using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ガイドの「画面で試す」（v0.43.0）。エクスプローラーと同じ操作: ダブルクリック・Enter で開く、Backspace で上へ、Alt+← で戻る、
/// F2 で名前の変更、Delete でごみ箱へ、一覧の項目を木か一覧のフォルダーへドラッグして移す。
/// </summary>
public partial class PracticeWindow : Window
{
    private Point? _dragStart;

    public PracticeWindow(GuidePracticeViewModel practice)
    {
        InitializeComponent();
        DataContext = practice;
        practice.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(GuidePracticeViewModel.IsRenaming) && practice.IsRenaming)
                Dispatcher.BeginInvoke(() =>
                {
                    RenameBox.Focus();
                    RenameBox.SelectAll();
                });
        };
        PreviewKeyDown += OnWindowKey;
        // 木の右クリックで覚えた対象は、次にこの画面を押したら外す（メニューの項目は別のウィンドウなので外れない）
        PreviewMouseDown += (_, _) => practice.ContextTarget = null;
    }

    private GuidePracticeViewModel Practice => (GuidePracticeViewModel)DataContext;

    private void OnWindowKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Left && Keyboard.Modifiers == ModifierKeys.Alt)
        {
            Practice.BackCommand.Execute(null);
            e.Handled = true;
        }
        else if (key == Key.Back)
        {
            Practice.UpCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnListKey(object sender, KeyEventArgs e)
    {
        var command = e.Key switch
        {
            Key.Enter => Practice.OpenCommand,
            Key.F2 => Practice.StartRenameCommand,
            Key.Delete => Practice.DeleteCommand,
            _ => null,
        };
        if (command is null)
            return;
        command.Execute(null);
        e.Handled = true;
    }

    private void OnRenameKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            Practice.CommitRenameCommand.Execute(null);
        else if (e.Key == Key.Escape)
            Practice.CancelRenameCommand.Execute(null);
        else
            return;
        e.Handled = true;
        ItemList.Focus();
    }

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RowAt(e.OriginalSource) is { } row)
            Practice.OpenCommand.Execute(row);
    }

    private void OnTreeItemClick(object sender, MouseButtonEventArgs e)
    {
        // 入れ子の TreeViewItem それぞれに届くので、押した行（いちばん内側）だけで開く
        if (sender is TreeViewItem { DataContext: PracticeRow row } item && ReferenceEquals(ItemsControl.ContainerFromElement(item, (DependencyObject)e.OriginalSource), null)
            && !IsExpander(e.OriginalSource))
        {
            Practice.OpenFromTree(row);
            e.Handled = true;
        }
    }

    /// <summary>木で右クリックしたフォルダーを、メニューの操作の対象にする。</summary>
    private void OnTreeItemContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not TreeViewItem { DataContext: PracticeRow row } item
            || !ReferenceEquals(ItemsControl.ContainerFromElement(item, (DependencyObject)e.OriginalSource), null))
            return;
        if (item.ContextMenu is { } menu)
            menu.DataContext = DataContext; // 木の行の DataContext は行なので、画面の操作につなぐ
        Practice.ContextTarget = row;
    }

    private void OnHandlingButton(object sender, RoutedEventArgs e)
    {
        if (FindResource("ItemMenu") is not ContextMenu menu)
            return;
        // 「扱い」の項目だけを出す
        var handling = menu.Items.OfType<MenuItem>().Last();
        var popup = new ContextMenu { Style = menu.Style, DataContext = DataContext, PlacementTarget = HandlingButton };
        foreach (var source in handling.Items.OfType<MenuItem>())
            popup.Items.Add(new MenuItem { Header = source.Header, Style = source.Style, Command = Practice.SetHandlingCommand, CommandParameter = source.CommandParameter });
        popup.IsOpen = true;
    }

    // ---- ドラッグで移す ----

    private void OnListMouseDown(object sender, MouseButtonEventArgs e) =>
        _dragStart = RowAt(e.OriginalSource) is null ? null : e.GetPosition(ItemList);

    private void OnListMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragStart is not { } start || e.LeftButton != MouseButtonState.Pressed || Practice.SelectedItem is not { } row)
            return;
        var delta = e.GetPosition(ItemList) - start;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _dragStart = null;
        DragDrop.DoDragDrop(ItemList, new DataObject(typeof(PracticeRow), row), DragDropEffects.Move);
    }

    private void OnListDragOver(object sender, DragEventArgs e) => SetEffect(e, RowAt(e.OriginalSource) is { IsFolder: true });

    private void OnListDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(PracticeRow)) is PracticeRow row && RowAt(e.OriginalSource) is { IsFolder: true } target)
            Practice.MoveTo(row, target);
    }

    private void OnTreeDragOver(object sender, DragEventArgs e) => SetEffect(e, TreeRowAt(e.OriginalSource) is not null);

    private void OnTreeDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(PracticeRow)) is PracticeRow row && TreeRowAt(e.OriginalSource) is { } target)
            Practice.MoveTo(row, target);
    }

    private static void SetEffect(DragEventArgs e, bool ok)
    {
        e.Effects = ok && e.Data.GetDataPresent(typeof(PracticeRow)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private static PracticeRow? RowAt(object source) =>
        (Ancestor<ListViewItem>(source as DependencyObject))?.DataContext as PracticeRow;

    private static PracticeRow? TreeRowAt(object source) =>
        (Ancestor<TreeViewItem>(source as DependencyObject))?.DataContext as PracticeRow;

    private static bool IsExpander(object source) => Ancestor<System.Windows.Controls.Primitives.ToggleButton>(source as DependencyObject) is not null;

    private static T? Ancestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null and not T)
            element = element is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(element) : LogicalTreeHelper.GetParent(element);
        return element as T;
    }
}
