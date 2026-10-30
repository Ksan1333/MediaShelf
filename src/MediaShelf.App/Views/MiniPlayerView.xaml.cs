using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class MiniPlayerView : UserControl
{
    public MiniPlayerView()
    {
        InitializeComponent();
    }

    /// <summary>曲の一覧をボタンの上に開き、選んだ曲を再生する。</summary>
    private void OnTracksClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not PlayerViewModel player)
            return;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = button,
            Placement = PlacementMode.Top,
        };
        foreach (var item in TrackMenu.Build(player))
            menu.Items.Add(item);
        menu.IsOpen = true;
    }

    /// <summary>スリープタイマー・次の作品へ自動で進む（v0.28.0）。</summary>
    private void OnSleepClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || SleepMenu.FindShell(this) is not { } shell)
            return;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = button,
            Placement = PlacementMode.Top,
        };
        foreach (var item in SleepMenu.Build(shell))
            menu.Items.Add(item);
        menu.IsOpen = true;
    }

    private void OnSpeedReset(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            player.ResetSpeedCommand.Execute(null);
        e.Handled = true;
    }
}
