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
}
