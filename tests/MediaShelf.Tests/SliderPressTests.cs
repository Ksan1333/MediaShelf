using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.Themes;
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

    /// <summary>読み込めている所は、つまみの真ん中と同じ数え方で置き、はしまで読めていれば、はしまで塗る。</summary>
    [Fact]
    public void LoadedParts_LineUpWithTheKnob_AndReachTheEnds()
    {
        const double width = 122; // つまみの真ん中が動くのは 11〜111
        Assert.Equal([(31, 61)], SeekLine.Spans([new(20, 50)], 100, width));
        Assert.Equal([(0, 61)], SeekLine.Spans([new(0.04, 50)], 100, width));
        Assert.Equal([(0, 122)], SeekLine.Spans([new(0, 99.5)], 100, width));
        Assert.Equal([(21, 41), (61, 122)], SeekLine.Spans([new(10, 20), new(20.2, 30), new(50, 100)], 100, width));
        Assert.Empty(SeekLine.Spans([new(0, 50)], 0, width)); // 長さがまだ分からない
        Assert.Empty(SeekLine.Spans(null, 100, width));
    }

    /// <summary>再生した所・読み込めている所・まだの所が、色で見分けられる。</summary>
    [Fact]
    public void SeekBar_DrawsPlayedLoadedAndRest() => UiThread.Run(async () =>
    {
        await Task.Yield();
        _ = new ContextMenu(); // WPF の部品を先に作る（pack:// の読み込みを使えるようにする）
        var theme = new ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        var window = new Grid();
        window.Resources.MergedDictionaries.Add(theme);
        var bar = new Slider { Maximum = 100, Value = 20, Width = 422, Height = 30, Style = (Style)theme["SeekSlider"] };
        SeekLine.SetLoaded(bar, [new(20, 60), new(80, 90)]);
        window.Children.Add(bar);
        UiThread.Layout(window, 422, 30);
        var picture = new RenderTargetBitmap(422, 30, 96, 96, PixelFormats.Pbgra32);
        picture.Render(window);
        Color At(double percent)
        {
            var pixel = new byte[4];
            picture.CopyPixels(new Int32Rect((int)(11 + (4 * percent)), 15, 1, 1), pixel, 4, 0);
            return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
        }
        var (played, loaded, rest) = (Palette.Color("Accent"), Palette.Color("SeekLoaded"), Palette.Color("Surface3"));
        Assert.Equal([played, loaded, rest, loaded, rest], new[] { 10d, 40, 70, 85, 97 }.Select(At));
    });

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
