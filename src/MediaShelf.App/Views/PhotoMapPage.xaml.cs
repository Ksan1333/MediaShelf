using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>写真の地図。中身は ShellViewModel.PhotoMap.cs、地図の絵は PhotoMapView。</summary>
public partial class PhotoMapPage : UserControl
{
    private ShellViewModel? _shell;

    public PhotoMapPage()
    {
        InitializeComponent();
        DataContextChanged += (_, e) => Use(e.NewValue as ShellViewModel);
        Map.RangeChanged += ShowRange;
        Map.ClusterPicked += cluster =>
        {
            if (cluster is null)
                ShowRange();
            else
                _shell?.ShowPhotoRange(cluster.Items, picked: true);
        };
        Map.TilesMissing += missing => NoTiles.Visibility = missing ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Use(ShellViewModel? shell)
    {
        if (_shell is not null)
        {
            _shell.PhotoMapChanged -= OnPhotosChanged;
            _shell.PropertyChanged -= OnShellChanged;
        }
        _shell = shell;
        if (shell is null)
            return;
        shell.PhotoMapChanged += OnPhotosChanged;
        shell.PropertyChanged += OnShellChanged;
        UsePane();
        OnPhotosChanged(fit: true);
    }

    private void OnShellChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ShellViewModel.HasPhotoMap))
        {
            UsePane();
            OnPhotosChanged(fit: false);
        }
    }

    /// <summary>地図か、場所の一覧か。切っている間は、地図の絵の取り先を持たせない。</summary>
    private void UsePane()
    {
        var map = _shell!.HasPhotoMap;
        Map.Tiles = map ? ShellViewModel.MapTiles : null;
        PlacesPane.Visibility = map ? Visibility.Collapsed : Visibility.Visible;
        if (map && ShellViewModel.MapTiles is { } tiles)
            _ = Task.Run(() => tiles.Trim());
    }

    private void OnPhotosChanged(bool fit)
    {
        if (_shell is null)
            return;
        Map.Show(_shell.PhotoMapPoints, fit);
        ShowRange();
    }

    private void ShowRange()
    {
        if (_shell is { HasPhotoMap: true } && Map.ActualWidth > 0)
            _shell.ShowPhotoRange(Map.InRange(), picked: false);
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => Map.ZoomBy(+1);

    private void OnZoomOut(object sender, RoutedEventArgs e) => Map.ZoomBy(-1);

    private void OnAttribution(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://www.openstreetmap.org/copyright") { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            // 既定のブラウザがない: 何もしない
        }
    }
}
