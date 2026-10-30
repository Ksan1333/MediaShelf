using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ガイド 7 章の練習（v0.49.0）。キーは本番と同じ: 動画は Space（再生・停止）・← →（10 秒）、
/// マンガは右開きで ← / Space / ↓ が次・→ / ↑ が前・B がしおり、Esc で閉じる。
/// </summary>
public partial class OpenPracticeWindow : Window
{
    private readonly OpenPracticeViewModel _practice;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };

    public OpenPracticeWindow(OpenPracticeViewModel practice)
    {
        InitializeComponent();
        DataContext = _practice = practice;
        _clock.Tick += (_, _) => practice.Tick(1);
        _clock.Start();
        Closed += (_, _) => _clock.Stop();
        PreviewKeyDown += OnKey;
    }

    private void OnWorkDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: OpenPracticeWork work })
            _practice.OpenCommand.Execute(work);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        var p = _practice;
        ICommand? command = e.Key switch
        {
            Key.Escape when !p.IsNothingOpen => p.CloseCommand,
            Key.Enter when p.IsNothingOpen && WorkList.SelectedItem is not null => p.OpenCommand,
            Key.Space or Key.K when p.IsVideoOpen => p.TogglePlayCommand,
            Key.Right when p.IsVideoOpen => p.SeekForwardCommand,
            Key.Left when p.IsVideoOpen => p.SeekBackwardCommand,
            Key.Left or Key.Space or Key.Down or Key.PageDown when p.IsMangaOpen => p.NextPageCommand,
            Key.Right or Key.Up or Key.PageUp when p.IsMangaOpen => p.PreviousPageCommand,
            Key.B when p.IsMangaOpen => p.ToggleBookmarkCommand,
            _ => null,
        };
        if (command is null)
            return;
        command.Execute(command == p.OpenCommand ? WorkList.SelectedItem : null);
        e.Handled = true;
    }
}
