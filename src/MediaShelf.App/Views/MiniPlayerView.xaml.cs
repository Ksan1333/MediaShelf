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
        SizeChanged += (_, e) => StepButtons.Visibility = e.NewSize.Width >= 1300 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>絵か作品名を押した: 音声の画面を開く・しまう（動画なら、そのタブへ戻る）。</summary>
    private void OnWorkClick(object sender, MouseButtonEventArgs e)
    {
        if (ShellPage.FindAncestor<ShellView>(this)?.DataContext is not ShellViewModel shell)
            return;
        shell.ToggleContentsCommand.Execute(null);
        e.Handled = true;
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

    private void OnSpeedReset(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            player.ResetSpeedCommand.Execute(null);
        e.Handled = true;
    }
}
