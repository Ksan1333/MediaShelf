using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 左と右に分けて置く帯（子は 2 つ。左は残りの幅いっぱい、右は中身の幅）。入りきらないときは、右の子を下の段に回す
/// （2026-12-15: 窓を狭くすると、サイトの画面の左のボタンがつぶれ、URL の欄が消えていた）。
/// </summary>
public sealed class EndsPanel : Panel
{
    private const double RowGap = 6;
    private const double ZoneGap = 8;

    private bool _stacked;

    /// <summary>左の子に残したい幅。URL の欄のように、中身の長さで幅が変わるものに使う（0 なら中身の幅）。</summary>
    public double FirstMinWidth { get; set; }

    private static double Gap(UIElement last) => last.DesiredSize.Width > 0 ? ZoneGap : 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        if (InternalChildren.Count != 2)
            throw new InvalidOperationException("EndsPanel の子は 2 つです");
        var (first, last) = (InternalChildren[0], InternalChildren[1]);
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        last.Measure(free);
        first.Measure(free);
        var side = last.DesiredSize.Width + Gap(last);
        var wanted = FirstMinWidth > 0 ? FirstMinWidth : first.DesiredSize.Width;
        var width = availableSize.Width;
        _stacked = wanted + side > width;
        if (double.IsInfinity(width))
            return new Size(wanted + side, Math.Max(first.DesiredSize.Height, last.DesiredSize.Height));
        first.Measure(new Size(_stacked ? width : width - side, double.PositiveInfinity));
        return new Size(width, _stacked
            ? first.DesiredSize.Height + RowGap + last.DesiredSize.Height
            : Math.Max(first.DesiredSize.Height, last.DesiredSize.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (first, last) = (InternalChildren[0], InternalChildren[1]);
        var right = Math.Max(0, finalSize.Width - last.DesiredSize.Width);
        if (_stacked)
        {
            first.Arrange(new Rect(0, 0, finalSize.Width, first.DesiredSize.Height));
            last.Arrange(new Rect(right, first.DesiredSize.Height + RowGap, last.DesiredSize.Width, last.DesiredSize.Height));
        }
        else
        {
            first.Arrange(new Rect(0, 0, Math.Max(0, right - Gap(last)), finalSize.Height));
            last.Arrange(new Rect(right, 0, last.DesiredSize.Width, finalSize.Height));
        }
        return finalSize;
    }
}
