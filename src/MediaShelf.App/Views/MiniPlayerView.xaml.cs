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
        for (var i = 0; i < player.Items.Count; i++)
        {
            menu.Items.Add(new MenuItem
            {
                Header = $"{i + 1}. {player.Items[i].Title}",
                IsChecked = i == player.Index,
                Command = player.PlayItemCommand,
                CommandParameter = player.Items[i],
            });
        }
        menu.IsOpen = true;
    }

    private void OnSpeedReset(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            player.ResetSpeedCommand.Execute(null);
        e.Handled = true;
    }
}
