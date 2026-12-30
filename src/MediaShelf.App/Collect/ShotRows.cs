using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Collect;

/// <summary>サークルの絵を、段の高さをそろえて幅いっぱいに並べる（作者のページと同じ区切り方。<see cref="ArrivalRows"/>）。中身は <see cref="ComikeShot"/>。</summary>
public sealed class ShotRows : Panel
{
    public static readonly DependencyProperty RowHeightProperty = DependencyProperty.Register(nameof(RowHeight), typeof(double), typeof(ShotRows),
        new FrameworkPropertyMetadata(220.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>段の高さの目安。</summary>
    public double RowHeight { get => (double)GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? 600 : Math.Floor(availableSize.Width);
        return new Size(width, Walk(width, (child, place) => child.Measure(place.Size)));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Walk(Math.Floor(finalSize.Width), (child, place) => child.Arrange(place));
        return finalSize;
    }

    /// <summary>1 枚ずつ場所を決めて act に渡し、全体の高さを返す。</summary>
    private double Walk(double width, Action<UIElement, Rect> act)
    {
        var ratios = InternalChildren.Cast<UIElement>().Select(c => ArrivalRows.Shape(((c as FrameworkElement)?.DataContext as ComikeShot)?.Ratio ?? 0.7)).ToList();
        if (ratios.Count == 0 || width < 40)
            return 0;
        var top = 0.0;
        foreach (var row in ArrivalRows.Break(ratios, width, RowHeight))
        {
            var height = Math.Round(row.Height);
            foreach (var (place, i) in ArrivalRows.Place(ratios, row, width).Select((p, i) => (p, i)))
                act(InternalChildren[row.First + i], new Rect(place.Left, top, place.Width, height));
            top += height + ArrivalRows.Gap;
        }
        return top - ArrivalRows.Gap;
    }
}
