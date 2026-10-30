using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>スリープタイマーと「次の作品へ自動で進む」のメニュー（v0.28.0。動画のプレイヤーとミニプレイヤーで共通）。</summary>
internal static class SleepMenu
{
    public static IEnumerable<object> Build(ShellViewModel shell)
    {
        yield return new MenuItem { Header = "スリープタイマー", IsEnabled = false, FontWeight = FontWeights.SemiBold };
        var current = shell.CurrentSleepOption;
        foreach (var option in ShellViewModel.SleepOptions)
        {
            yield return new MenuItem
            {
                Header = option.Label,
                IsChecked = ReferenceEquals(option, current),
                Command = shell.SetSleepTimerCommand,
                CommandParameter = option,
            };
        }
        yield return new Separator();
        var auto = new MenuItem { Header = "作品の最後まで再生したら次の作品へ進む", IsCheckable = true, IsChecked = shell.AutoNextWork };
        auto.Click += (_, _) => shell.AutoNextWork = auto.IsChecked;
        yield return auto;
    }

    /// <summary>画面の木をさかのぼって、アプリの画面（ShellView）の ViewModel を探す。</summary>
    public static ShellViewModel? FindShell(DependencyObject from)
    {
        for (DependencyObject? at = from; at is not null; at = VisualTreeHelper.GetParent(at) ?? LogicalTreeHelper.GetParent(at))
        {
            if (at is ShellView { DataContext: ShellViewModel shell })
                return shell;
        }
        return null;
    }
}
