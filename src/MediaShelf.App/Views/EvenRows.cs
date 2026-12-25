using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 同じ幅の子を、真ん中にそろえて並べる。1 段に入りきらなければ、どの段もなるべく同じ数にする
/// （ホームのアイコン 9 つなら 5 つと 4 つ。1 つか 2 つだけが下に残らない）。
/// </summary>
public sealed class EvenRows : Panel
{
    private Size _cell;
    private int _rows = 1;

    protected override Size MeasureOverride(Size availableSize)
    {
        var (width, height) = (0.0, 0.0);
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new(availableSize.Width, double.PositiveInfinity));
            (width, height) = (Math.Max(width, child.DesiredSize.Width), Math.Max(height, child.DesiredSize.Height));
        }
        var count = InternalChildren.Count;
        if (count == 0 || width == 0)
            return new();
        var fits = double.IsInfinity(availableSize.Width) ? count : Math.Clamp((int)(availableSize.Width / width), 1, count);
        (_cell, _rows) = (new(width, height), (count + fits - 1) / fits);
        return new(Math.Min(availableSize.Width, (count + _rows - 1) / _rows * width), _rows * height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (count, at) = (InternalChildren.Count, 0);
        for (var row = 0; row < _rows; row++)
        {
            var inRow = count / _rows + (row < count % _rows ? 1 : 0);
            var left = Math.Max(0, (finalSize.Width - inRow * _cell.Width) / 2);
            for (var i = 0; i < inRow; i++)
                InternalChildren[at++].Arrange(new(left + i * _cell.Width, row * _cell.Height, _cell.Width, _cell.Height));
        }
        return finalSize;
    }
}
