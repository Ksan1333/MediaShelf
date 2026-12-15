using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>
/// シークバーのドラッグ（2026-11-15 ユーザー指摘「シークバーはまだはずれる。つまみがついてこなくなる」）。
/// Slider の IsMoveToPointEnabled が帯を押す知らせを処理済みにして、SliderPress が呼ばれず、つまみ以外を押すとドラッグにならなかった。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class SliderPressTests
{
    [Fact]
    public void PressingTheBarOutsideTheKnob_StartsADrag_EvenIfTheSliderMovesToThePointItself()
    {
        var result = StaRunner.Run(() =>
        {
            var player = new PlayerViewModel(new PlaybackTests.FakePlayer(), "作品", [new PlaylistItem(@"C:\fake\a.mp4", "a")], isVideo: true);
            var view = new PlayerView { DataContext = player };
            var window = new Window { Content = view, Width = 900, Height = 600, Left = -4000, Top = -4000, ShowActivated = false, WindowStyle = WindowStyle.None, ShowInTaskbar = false };
            window.Show();
            view.UpdateLayout();
            var seek = Find<Slider>(view).First(s => System.Windows.Automation.AutomationProperties.GetName(s) == "再生位置");
            var results = new List<(bool MoveToPoint, bool Dragging, bool Ended)>();
            foreach (var moveToPoint in new[] { seek.IsMoveToPointEnabled, true })
            {
                seek.IsMoveToPointEnabled = moveToPoint;
                seek.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonDownEvent });
                var dragging = SliderPress.IsDragging(seek);
                seek.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = UIElement.PreviewMouseLeftButtonUpEvent });
                results.Add((moveToPoint, dragging, !SliderPress.IsDragging(seek)));
            }
            window.Close();
            player.Dispose();
            return results;
        });
        Assert.False(result[0].MoveToPoint); // 押した位置へは SliderPress が移す
        Assert.All(result, r => Assert.True(r.Dragging && r.Ended, $"IsMoveToPointEnabled={r.MoveToPoint}"));
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var deeper in Find<T>(child))
                yield return deeper;
        }
    }
}
