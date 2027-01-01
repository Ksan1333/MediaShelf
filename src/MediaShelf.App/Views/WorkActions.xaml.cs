using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MediaShelf.App.Views;

/// <summary>ビューア・動画のプレイヤーの操作の段の右の端（お気に入り・情報・削除・…）。「…」は左クリックでボタンの上にメニューを開く。</summary>
public partial class WorkActions : UserControl
{
    public WorkActions() => InitializeComponent();

    /// <summary>「…」で、ここのメニューの代わりに開くもの（音声の画面）。</summary>
    internal Action? MoreRequested { get; set; }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (MoreRequested is { } open)
        {
            open();
            return;
        }
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Top;
        menu.IsOpen = true;
    }

    /// <summary>「入れる先」の中のフォルダーを、開いたときに裏で読む。</summary>
    private void OnDestinationSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem item)
            ViewModels.ShellViewModel.OpenDestinationSubmenu(item);
    }
}
