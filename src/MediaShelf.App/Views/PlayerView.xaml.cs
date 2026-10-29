using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class PlayerView : UserControl
{
    public PlayerView()
    {
        InitializeComponent();
    }

    /// <summary>映像を描くウィンドウ（ShellView が mpv に渡す）。</summary>
    public VideoHost VideoSurface => Video;

    /// <summary>全画面ボタン（全画面にするのは ShellView）。</summary>
    public event Action? FullScreenRequested;

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => FullScreenRequested?.Invoke();

    private void OnAudioTracksClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, player.AudioTracks.Select(t => Item(t.Label, t.IsSelected, player.SelectTrackCommand, t)));
    }

    private void OnSubtitlesClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel player)
            return;
        var none = Item("字幕なし", player.SubtitleTracks.All(t => !t.IsSelected), player.HideSubtitlesCommand, null);
        ShowMenu(sender, player.SubtitleTracks.Select(t => Item(t.Label, t.IsSelected, player.SelectTrackCommand, t)).Prepend(none));
    }

    private void OnChaptersClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, player.Chapters.Select(c => Item($"{PlayerViewModel.Clock(c.Time)}  {c.Title ?? $"チャプター {c.Index + 1}"}",
                c.Index == player.Chapter, player.SeekToCommand, c.Time)));
    }

    /// <summary>フォルダーの作品の中の動画・音声（ブラウザで開く形式の作品の data の中など）を選んで再生する。</summary>
    private void OnItemsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is PlayerViewModel player)
            ShowMenu(sender, player.Items.Select((item, i) => Item($"{i + 1}. {item.Title}", i == player.Index, player.PlayItemCommand, item)));
    }

    private static MenuItem Item(string header, bool isChecked, ICommand command, object? parameter) =>
        new() { Header = header, IsCheckable = false, IsChecked = isChecked, Command = command, CommandParameter = parameter };

    /// <summary>ボタンの上にメニューを開く（操作バーは画面の下にあるため）。</summary>
    private void ShowMenu(object sender, IEnumerable<MenuItem> items)
    {
        if (sender is not Button button)
            return;
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("DarkContextMenu"),
            PlacementTarget = button,
            Placement = PlacementMode.Top,
        };
        foreach (var item in items)
            menu.Items.Add(item);
        menu.IsOpen = true;
    }
}
