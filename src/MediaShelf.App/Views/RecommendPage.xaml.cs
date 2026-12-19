using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace MediaShelf.App.Views;

/// <summary>「ライブラリ」の「おすすめ」。中身は ShellViewModel.Recommend.cs。</summary>
public partial class RecommendPage : UserControl
{
    public RecommendPage() => InitializeComponent();

    /// <summary>段の上でホイールを回したら、画面を縦に送る（Shift を押しながらなら、段を横に送る）。</summary>
    private void OnShelfWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && sender is ScrollViewer shelf)
            shelf.ScrollToHorizontalOffset(shelf.HorizontalOffset - e.Delta);
        else
            Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset - e.Delta);
    }

    /// <summary>段の「…」: 左クリックでメニューを開く。</summary>
    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
            (menu.PlacementTarget, menu.Placement, menu.IsOpen) = (button, PlacementMode.Bottom, true);
    }
}
