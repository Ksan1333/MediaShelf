using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>作者の新作の一覧（2026-12-23）。品を押すと、閉じずに店のページを開く。</summary>
public partial class ShopNewsDialog : OverlayWindow
{
    private readonly Action<ShopNewsCard> _open;

    public ShopNewsDialog(IReadOnlyList<ShopNewsCard> cards, Action<ShopNewsCard> open)
    {
        InitializeComponent();
        _open = open;
        NewsList.ItemsSource = cards;
    }

    private void OnClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(NewsList, source) is ListBoxItem { DataContext: ShopNewsCard card })
            _open(card);
    }

    private void OnListKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || NewsList.SelectedItem is not ShopNewsCard card)
            return;
        e.Handled = true;
        _open(card);
    }
}
