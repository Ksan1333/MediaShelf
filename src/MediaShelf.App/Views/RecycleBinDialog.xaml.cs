using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>アプリの中で見るごみ箱（2026-12-17）。中身は <see cref="RecycleBinViewModel"/>。</summary>
public partial class RecycleBinDialog : OverlayWindow
{
    public RecycleBinDialog(RecycleBinViewModel bin)
    {
        InitializeComponent();
        DataContext = bin;
        Loaded += (_, _) => _ = bin.LoadAsync();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ((RecycleBinViewModel)DataContext).SelectedCount = RowList.SelectedItems.Count;
}
