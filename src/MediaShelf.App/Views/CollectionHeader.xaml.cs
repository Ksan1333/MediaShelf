using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MediaShelf.App.Views;

/// <summary>コレクションの中身の見出し。</summary>
public partial class CollectionHeader : UserControl
{
    public CollectionHeader() => InitializeComponent();

    private void OnMore(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
            (menu.PlacementTarget, menu.Placement, menu.IsOpen) = (button, PlacementMode.Bottom, true);
    }
}
