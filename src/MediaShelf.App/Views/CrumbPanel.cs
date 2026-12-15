using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// パンくずを横に並べる。入りきらないときは、今いるところ（いちばん右）が見えるように、前のほうを左へ隠す
/// （2026-12-15: 操作のアイコンと同じ行にして、帯が短くなったため）。
/// </summary>
public sealed class CrumbPanel : Panel
{
    public CrumbPanel() => ClipToBounds = true;

    protected override Size MeasureOverride(Size availableSize)
    {
        var (width, height) = (0.0, 0.0);
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = Math.Min(0, finalSize.Width - InternalChildren.Cast<UIElement>().Sum(c => c.DesiredSize.Width));
        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(new Rect(x, 0, child.DesiredSize.Width, finalSize.Height));
            x += child.DesiredSize.Width;
        }
        return finalSize;
    }
}
