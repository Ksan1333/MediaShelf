using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>
/// 左と右に分けて置く帯（サイトの画面の上の 2 段。2026-12-15）: 入りきらなければ右を下の段へ回す。
/// 前は窓を狭くすると、左のボタンがつぶれ、URL の欄が消えていた。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class EndsPanelTests
{
    /// <summary>帯がその子に割り当てた場所。</summary>
    private static Rect Place(FrameworkElement child) => LayoutInformation.GetLayoutSlot(child);

    private static (Rect First, Rect Last, double Height) Arrange(double width, FrameworkElement first, FrameworkElement last, double firstMin = 0)
    {
        var panel = new EndsPanel { FirstMinWidth = firstMin };
        panel.Children.Add(first);
        panel.Children.Add(last);
        panel.Measure(new Size(width, double.PositiveInfinity));
        panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
        return (Place(first), Place(last), panel.DesiredSize.Height);
    }

    private static Border Box(double width, double height) => new() { Width = width, Height = height };

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        body();
    });

    [Fact]
    public void Wide_IsOneRow_NarrowPutsTheRightPartBelow() => OnUi(() =>
    {
        // ちょうど入る幅（300 + すき間 8 + 200）までは 1 段。右は右端
        var (first, last, height) = Arrange(508, Box(300, 30), Box(200, 24));
        Assert.Equal((0, 300), (first.X, first.Width));
        Assert.Equal((308, 200), (last.X, last.Width));
        Assert.Equal(30, height);

        // 入りきらなければ 2 段。どちらもつぶさない
        (first, last, height) = Arrange(507, Box(300, 30), Box(200, 24));
        Assert.Equal((0, 0, 507), (first.X, first.Y, first.Width));
        Assert.Equal((307, 36, 200), (last.X, last.Y, last.Width));
        Assert.Equal(60, height);
    });

    /// <summary>URL の欄のように中身の長さで幅が変わるものは、残したい幅で決める（長い URL を入れても 2 段にならない）。</summary>
    [Fact]
    public void FirstMinWidth_DecidesInsteadOfTheContent() => OnUi(() =>
    {
        static TextBlock Address() => new() { Text = new string('あ', 400), Height = 20 };
        var (first, last, height) = Arrange(800, Address(), Box(200, 24), firstMin: 380);
        Assert.Equal((0, 592), (first.X, first.Width));
        Assert.Equal(600, last.X);
        Assert.Equal(24, height);

        (first, last, height) = Arrange(580, Address(), Box(200, 24), firstMin: 380);
        Assert.Equal((580, 26, 50), (first.Width, last.Y, height));
    });

    /// <summary>右が隠れているときは、左がすき間なしで全部の幅を使う。</summary>
    [Fact]
    public void HiddenRightPart_LeavesNoGap() => OnUi(() =>
    {
        var hidden = Box(200, 24);
        hidden.Visibility = Visibility.Collapsed;
        var (first, _, height) = Arrange(300, new Border { Height = 30 }, hidden);
        Assert.Equal((300, 30), (first.Width, height));
    });
}
