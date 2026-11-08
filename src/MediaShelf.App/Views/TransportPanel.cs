using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 再生の操作の並び（左・中央・右の 3 つの子）。入るときは 1 段で、中央の子を帯の真ん中に置く（再生ボタンの位置が動かない）。
/// 幅が足りないときは、中央の子を 1 段目に、左右の子を 2 段目に置く（情報の欄を出したときなど）。
/// </summary>
public sealed class TransportPanel : Panel
{
    private const double RowGap = 4;
    private const double ZoneGap = 12;

    private (UIElement? Left, UIElement? Center, UIElement? Right) Zones() =>
        (InternalChildren.Count > 0 ? InternalChildren[0] : null,
         InternalChildren.Count > 1 ? InternalChildren[1] : null,
         InternalChildren.Count > 2 ? InternalChildren[2] : null);

    private static Size Size(UIElement? child) => child?.DesiredSize ?? default;

    private static bool Fits(Size left, Size center, Size right, double width) =>
        double.IsInfinity(width) || left.Width + center.Width + right.Width + (ZoneGap * 2) <= width;

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (UIElement child in InternalChildren)
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var (l, c, r) = Zones();
        var (left, center, right) = (Size(l), Size(c), Size(r));
        if (Fits(left, center, right, availableSize.Width))
        {
            var width = double.IsInfinity(availableSize.Width) ? left.Width + center.Width + right.Width + (ZoneGap * 2) : availableSize.Width;
            return new Size(width, Math.Max(left.Height, Math.Max(center.Height, right.Height)));
        }
        return new Size(availableSize.Width, center.Height + RowGap + Math.Max(left.Height, right.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (l, c, r) = Zones();
        var (left, center, right) = (Size(l), Size(c), Size(r));
        if (Fits(left, center, right, finalSize.Width))
        {
            var height = finalSize.Height;
            // 真ん中に置くと左右の子に重なるときは、重ならない位置までずらす
            var x = Math.Max(left.Width + ZoneGap, (finalSize.Width - center.Width) / 2);
            x = Math.Min(x, finalSize.Width - right.Width - ZoneGap - center.Width);
            l?.Arrange(new Rect(0, (height - left.Height) / 2, left.Width, left.Height));
            c?.Arrange(new Rect(x, (height - center.Height) / 2, center.Width, center.Height));
            r?.Arrange(new Rect(finalSize.Width - right.Width, (height - right.Height) / 2, right.Width, right.Height));
            return finalSize;
        }
        c?.Arrange(new Rect(Math.Max(0, (finalSize.Width - center.Width) / 2), 0, center.Width, center.Height));
        var second = center.Height + RowGap;
        var rowHeight = Math.Max(left.Height, right.Height);
        l?.Arrange(new Rect(0, second + ((rowHeight - left.Height) / 2), left.Width, left.Height));
        r?.Arrange(new Rect(Math.Max(0, finalSize.Width - right.Width), second + ((rowHeight - right.Height) / 2), right.Width, right.Height));
        return finalSize;
    }
}
