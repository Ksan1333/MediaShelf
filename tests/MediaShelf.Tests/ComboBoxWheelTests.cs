using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

[Collection(ViewCollection.Name)]
public sealed class ComboBoxWheelTests
{
    /// <summary>選ぶ欄の上でホイールを回しても値は変わらず、外側の送りに届く。</summary>
    [Fact]
    public void Wheel_OverAClosedBox_ScrollsThePage_AndKeepsTheValue()
    {
        var (index, reached) = StaRunner.Run(() =>
        {
            ComboBoxWheel.Register();
            var box = new ComboBox { ItemsSource = new[] { "あ", "い", "う" }, SelectedIndex = 1 };
            var page = new StackPanel { Children = { box } };
            var reached = 0;
            page.MouseWheel += (_, _) => reached++;
            box.Focus();
            box.RaiseEvent(new MouseWheelEventArgs(InputManager.Current.PrimaryMouseDevice, 0, -120) { RoutedEvent = UIElement.MouseWheelEvent });
            return (box.SelectedIndex, reached);
        });
        Assert.Equal((1, 1), (index, reached));
    }
}
