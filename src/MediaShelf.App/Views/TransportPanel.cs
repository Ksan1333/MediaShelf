using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// ビューア・動画の下の操作の段。子は 4 つ：送りと再生・位置のスライダー・見え方や音・作品の操作。
/// 広いときは 1 段（スライダーが残りの幅を使う）。狭いときは、スライダーを上の段に分け、それでも入らなければ作品の操作をいちばん下の段にする。
/// 送りと再生はいつも左の端、作品の操作はいつも右の端（幅が変わっても、押す場所が入れかわらない）。
/// </summary>
public sealed class TransportPanel : Panel
{
    private const double RowGap = 4;
    private const double ZoneGap = 14;

    /// <summary>1 段に並べるときの、スライダーの最小の幅。これより短いと狙って押せない。</summary>
    internal const double ShortestTrack = 220;

    private readonly record struct Plan(int Rows, double Track, double Top, double Middle, double Bottom)
    {
        public double Height => Top + (Middle > 0 && Top > 0 ? RowGap : 0) + Middle + (Bottom > 0 ? RowGap + Bottom : 0);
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
            return new(1, rest - ZoneGap, 0, Math.Max(highest, Size(track).Height), 0);
        var top = Size(track).Height;
        return rest >= 0 ? new(2, width, top, highest, 0) : new(3, width, top, Math.Max(moves.Height, tools.Height), work.Height);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var endless = new Size(double.PositiveInfinity, double.PositiveInfinity);
        foreach (UIElement child in InternalChildren)
            child.Measure(endless);
        var width = double.IsInfinity(availableSize.Width) ? Sum(Size(Child(0)), Size(Child(2)), Size(Child(3))) + ZoneGap + ShortestTrack : availableSize.Width;
        var plan = Arrangement(width);
        Child(1)?.Measure(new Size(Math.Max(0, plan.Track), double.PositiveInfinity));
        return new Size(width, plan.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var plan = Arrangement(finalSize.Width);
        var (moves, tools, work) = (Size(Child(0)), Size(Child(2)), Size(Child(3)));
        var row = plan.Top > 0 ? plan.Top + RowGap : 0;
        void Put(UIElement? child, double x, double y, double width, double height)
        {
            if (child is not null)
                child.Arrange(new Rect(Math.Max(0, x), y + Math.Max(0, (height - child.DesiredSize.Height) / 2), Math.Max(0, width), child.DesiredSize.Height));
        }
        Put(Child(0), 0, row, moves.Width, plan.Middle);
        if (plan.Rows < 3)
        {
            Put(Child(3), finalSize.Width - work.Width, row, work.Width, plan.Middle);
            Put(Child(2), finalSize.Width - work.Width - (work.Width > 0 ? ZoneGap : 0) - tools.Width, row, tools.Width, plan.Middle);
        }
        else
        {
            Put(Child(2), finalSize.Width - tools.Width, row, tools.Width, plan.Middle);
            Put(Child(3), finalSize.Width - work.Width, row + plan.Middle + RowGap, work.Width, plan.Bottom);
        }
        if (plan.Rows == 1)
            Put(Child(1), moves.Width + ZoneGap, 0, plan.Track, plan.Middle);
        else
            Put(Child(1), 0, 0, finalSize.Width, plan.Top);
        return finalSize;
    }
}
