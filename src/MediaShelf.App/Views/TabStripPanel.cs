using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 画面のタブを横に並べるパネル（v0.72.0）。ブラウザーと同じく、幅が足りなくなったら全部のタブを同じ幅に縮める。
/// 1 つの幅は MaxTabWidth まで。MinTabWidth より細くはしない（それでも入らない分は右で切れる）。
/// </summary>
public sealed class TabStripPanel : Panel
{
    public double MaxTabWidth { get; set; } = 220;
    public double MinTabWidth { get; set; } = 56;

    /// <summary>タブ 1 つの幅（幅 available に count 個を並べるとき）。</summary>
    public static double TabWidth(double available, int count, double min, double max) =>
        count == 0 ? 0 : double.IsInfinity(available) ? max : Math.Clamp(available / count, min, max);

    private double _tabWidth;

    protected override Size MeasureOverride(Size availableSize)
    {
        _tabWidth = TabWidth(availableSize.Width, InternalChildren.Count, MinTabWidth, MaxTabWidth);
        var height = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(_tabWidth, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var width = _tabWidth * InternalChildren.Count;
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(new Rect(x, 0, _tabWidth, finalSize.Height));
            x += _tabWidth;
        }
        return finalSize;
    }
}
