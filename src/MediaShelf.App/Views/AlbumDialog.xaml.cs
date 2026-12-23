using System.Windows;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>まとめて 1 作品にするフォルダーを選ぶ窓（2026-12-23）。決めたら DialogResult が true。</summary>
public partial class AlbumDialog : OverlayWindow
{
    private readonly IReadOnlyList<AlbumChoice> _albums;

    public AlbumDialog(IReadOnlyList<AlbumChoice> albums)
    {
        InitializeComponent();
        AlbumList.ItemsSource = _albums = albums;
        AllCheck.Visibility = albums.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var album in albums)
            album.PropertyChanged += (_, _) => ShowCount();
        ShowCount();
    }

    /// <summary>選ばなかったものは、もう出さない。</summary>
    public bool ForgetOthers => ForgetCheck.IsChecked == true;

    private void ShowCount()
    {
        var picked = _albums.Count(a => a.IsPicked);
        AllCheck.IsChecked = picked == _albums.Count ? true : picked == 0 ? false : null;
        OkButton.Content = picked > 0 ? $"{picked:N0} つをまとめる" : ForgetOthers ? "もう出さない" : "まとめる";
        OkButton.IsEnabled = picked > 0 || ForgetOthers;
    }

    private void OnAll(object sender, RoutedEventArgs e)
    {
        var all = _albums.Any(a => !a.IsPicked);
        foreach (var album in _albums)
            album.IsPicked = all;
        ShowCount();
    }

    private void OnForget(object sender, RoutedEventArgs e) => ShowCount();

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
