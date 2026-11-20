using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MediaShelf.App.Views;

/// <summary>ビューア・動画のプレイヤーの下の操作の帯。▾ のボタンは左クリックでボタンの上にメニューを開く。</summary>
public partial class WorkActionBar : UserControl
{
    public WorkActionBar() => InitializeComponent();

    private void OnDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>
    /// 受信箱で開いたときの入れる先の「動画 ▾」（v1.4.0）: そのメディアのフォルダーのメニューをボタンの上に出す。
    /// メニューの DataContext はボタンのまとまり（MoveDestination）のまま。
    /// 2026-11-20: 開くたびに、メディアのフォルダーがいちばん下か（中にフォルダーがないか）を裏で確かめる（いちばん下なら押すとすぐ移す）。
    /// </summary>
    private void OnDestinationGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        if (button.DataContext is ViewModels.MoveDestination group)
            _ = group.EnsureLoadedAsync();
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>探す欄: Enter でいちばん上の先へ移し、Esc で言葉を消す。どちらもキー操作をビューアへ戻す（Space や矢印で続けて見られるように）。</summary>
    private void OnDestinationSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is not (System.Windows.Input.Key.Enter or System.Windows.Input.Key.Escape) || DataContext is not ViewModels.ShellViewModel shell)
            return;
        // 打ってすぐ Enter を押しても、遅らせている文字の反映を待たずに探す
        System.Windows.Data.BindingOperations.GetBindingExpression(DestinationSearch, TextBox.TextProperty)?.UpdateSource();
        if (e.Key == System.Windows.Input.Key.Enter)
            shell.MoveToFirstResultCommand.Execute(null);
        else
            shell.ClearDestinationQueryCommand.Execute(null);
        e.Handled = true;
        for (DependencyObject? node = this; node is not null; node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (node is ViewerView or PlayerView)
            {
                ((UIElement)node).Focus();
                return;
            }
        }
    }

    /// <summary>「入れる先」の中のフォルダーを、開いたときに裏で読む（v0.79.0）。</summary>
    private void OnDestinationSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem item)
            ViewModels.ShellViewModel.OpenDestinationSubmenu(item);
    }
}
