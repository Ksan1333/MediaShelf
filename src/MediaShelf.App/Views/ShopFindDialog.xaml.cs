using System.Windows;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>作者の「店を探す」（2026-12-23）。登録を押したら DialogResult が true。中身は <see cref="ShopFindViewModel"/>。</summary>
public partial class ShopFindDialog : OverlayWindow
{
    public ShopFindDialog(ShopFindViewModel finder)
    {
        InitializeComponent();
        DataContext = finder;
        Loaded += (_, _) => finder.SearchCommand.Execute(null);
        Closed += (_, _) => finder.Stop();
    }

    private void OnRegister(object sender, RoutedEventArgs e) => DialogResult = true;
}
