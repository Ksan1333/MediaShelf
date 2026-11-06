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
    /// </summary>
    private void OnDestinationGroupClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>「入れる先」の中のフォルダーを、開いたときに裏で読む（v0.79.0）。</summary>
    private void OnDestinationSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem item)
            ViewModels.ShellViewModel.OpenDestinationSubmenu(item);
    }
}
