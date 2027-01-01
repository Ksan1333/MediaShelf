using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// ビューア・動画の下の操作の段。子は 4 つ：送りと再生・位置のスライダー・見え方や音・作品の操作。
/// 広いときは 1 段（スライダーが残りの幅を使う）。狭いときは、スライダーを上の段に分け、それでも入らなければ作品の操作を下の段にする。
/// 送りと音の操作が 1 段に並ばなければ、音の操作のほうを下の段へ（さらに狭ければ、作品の操作はその下）。
/// 送りと再生はいつも左の端、作品の操作はいつも右の端（幅が変わっても、押す場所が入れかわらない）。
/// </summary>
public sealed class TransportPanel : Panel
{
    private const double RowGap = 4;
    private const double ZoneGap = 14;

    /// <summary>1 段に並べるときの、スライダーの最小の幅。これより短いと狙って押せない。</summary>
    internal const double ShortestTrack = 220;

    /// <summary>スライダーの幅と高さ（1 段に並べるときは Top が 0）、その下の段の高さ、見え方や音・作品の操作を置く段。</summary>
    private readonly record struct Plan(double Track, double Top, double[] Rows, int Tools, int Work)
    {
        public double Height => new[] { Top }.Concat(Rows).Where(h => h > 0).Sum(h => h + RowGap) - RowGap;
    }

    private UIElement? Child(int index) => InternalChildren.Count > index ? InternalChildren[index] : null;

    private static Size Size(UIElement? child) => child?.DesiredSize ?? default;

    private static double Sum(params Size[] zones) => zones.Sum(z => z.Width) + (ZoneGap * Math.Max(0, zones.Count(z => z.Width > 0) - 1));

    private Plan Arrangement(double width)
    {
        var (moves, tools, work) = (Size(Child(0)), Size(Child(2)), Size(Child(3)));
        var track = Child(1) is { Visibility: not Visibility.Collapsed } shown ? shown : null;
        var highest = Math.Max(moves.Height, Math.Max(tools.Height, work.Height));
        var rest = width - Sum(moves, tools, work);
        if (track is null ? rest >= 0 : rest - ZoneGap >= ShortestTrack)
            return new(rest - ZoneGap, 0, [Math.Max(highest, Size(track).Height)], 0, 0);
        var top = Size(track).Height;
        if (rest >= 0)
            return new(width, top, [highest], 0, 0);
        if (Sum(moves, tools) <= width)
            return new(width, top, [Math.Max(moves.Height, tools.Height), work.Height], 0, 1);
        return Sum(moves, work) <= width ? new(width, top, [Math.Max(moves.Height, work.Height), tools.Height], 1, 0)
            : new(width, top, [moves.Height, tools.Height, work.Height], 1, 2);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var endless = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (UIElement child in InternalChildren)
            child.Measure(endless);
        var width = double.IsInfinity(availableSize.Width) ? Sum(Size(Child(0)), Size(Child(2)), Size(Child(3))) + ZoneGap + ShortestTrack : availableSize.Width;
        if (Child(2) is { } tools && tools.DesiredSize.Width > width)
            tools.Measure(new Size(width, double.PositiveInfinity)); // WrapPanel なら、中で折り返す
        var plan = Arrangement(width);
        Child(1)?.Measure(new Size(Math.Max(0, plan.Track), double.PositiveInfinity));
        return new Size(width, plan.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var plan = Arrangement(finalSize.Width);
        var (moves, tools, work) = (Size(Child(0)), Size(Child(2)), Size(Child(3)));
        void Put(UIElement? child, double x, double y, double width, double height)
        {
            if (child is not null)
                child.Arrange(new Rect(Math.Max(0, x), y + Math.Max(0, (height - child.DesiredSize.Height) / 2), Math.Max(0, width), child.DesiredSize.Height));
        }
        double RowTop(int row) => (plan.Top > 0 ? plan.Top + RowGap : 0) + plan.Rows.Take(row).Sum(h => h + RowGap);
        Put(Child(0), 0, RowTop(0), moves.Width, plan.Rows[0]);
        Put(Child(3), finalSize.Width - work.Width, RowTop(plan.Work), work.Width, plan.Rows[plan.Work]);
        var beside = plan.Tools == plan.Work && work.Width > 0 ? work.Width + ZoneGap : 0;
        Put(Child(2), finalSize.Width - beside - tools.Width, RowTop(plan.Tools), tools.Width, plan.Rows[plan.Tools]);
        if (plan.Top > 0)
            Put(Child(1), 0, 0, finalSize.Width, plan.Top);
        else
            Put(Child(1), moves.Width + ZoneGap, 0, plan.Track, plan.Rows[0]);
        return finalSize;
    }
}
