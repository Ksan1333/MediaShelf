using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>
/// 1 段に並べる帯（2026-12-16。サイトの画面の巡回の帯）。左のまとまりと、右端にそろえるまとまり（<see cref="IsEndProperty"/>）に分ける。
/// 幅が足りないときは、段階を 1 つずつ上げて子を省き（<see cref="UntilProperty"/> の段階になったら省く・<see cref="FromProperty"/> の段階から代わりに出す）、
/// それでも入らなければ、右のまとまりを下の段へ回す（そのときは、それぞれの段に入る分だけ省く）。
/// </summary>
public sealed class FitRow : Panel
{
    private const double RowGap = 8;

    /// <summary>この段階から出す（省いたものの代わりの短い形など。ふだんは 0 = はじめから）。</summary>
    public static readonly DependencyProperty FromProperty = DependencyProperty.RegisterAttached("From", typeof(int), typeof(FitRow),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>この段階になったら省く（ふだんは省かない）。</summary>
    public static readonly DependencyProperty UntilProperty = DependencyProperty.RegisterAttached("Until", typeof(int), typeof(FitRow),
        new FrameworkPropertyMetadata(int.MaxValue, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>右端にそろえるまとまりか。</summary>
    public static readonly DependencyProperty IsEndProperty = DependencyProperty.RegisterAttached("IsEnd", typeof(bool), typeof(FitRow),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static int GetFrom(UIElement element) => (int)element.GetValue(FromProperty);

    public static void SetFrom(UIElement element, int value) => element.SetValue(FromProperty, value);

    public static int GetUntil(UIElement element) => (int)element.GetValue(UntilProperty);

    public static void SetUntil(UIElement element, int value) => element.SetValue(UntilProperty, value);

    public static bool GetIsEnd(UIElement element) => (bool)element.GetValue(IsEndProperty);

    public static void SetIsEnd(UIElement element, bool value) => element.SetValue(IsEndProperty, value);

    /// <summary>左右のまとまりの間に、少なくとも空ける幅。</summary>
    public double ZoneGap { get; set; } = 14;

    /// <summary>今の段階（0 なら省いていない）。</summary>
    public int Level { get; private set; }

    /// <summary>右のまとまりを下の段へ回しているか。</summary>
    public bool IsStacked { get; private set; }

    /// <summary>今の段階で出している子か。</summary>
    public bool Shows(UIElement child) => At(child, Level);

    private static bool At(UIElement child, int level) => child.Visibility != Visibility.Collapsed && GetFrom(child) <= level && level < GetUntil(child);

    protected override Size MeasureOverride(Size availableSize)
    {
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var last = 0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(free);
            last = Math.Max(last, Math.Max(GetFrom(child), GetUntil(child) == int.MaxValue ? 0 : GetUntil(child)));
        }
        Level = Smallest(last, RowWidth, availableSize.Width);
        IsStacked = RowWidth(Level) > availableSize.Width;
        if (IsStacked)
            Level = Smallest(last, level => Math.Max(ZoneSize(false, level).Width, ZoneSize(true, level).Width), availableSize.Width);
        var (start, end) = (ZoneSize(false, Level), ZoneSize(true, Level));
        var width = double.IsInfinity(availableSize.Width) ? RowWidth(Level) : availableSize.Width;
        return new Size(width, IsStacked && end.Width > 0 ? start.Height + RowGap + end.Height : Math.Max(start.Height, end.Height));
    }

    /// <summary>幅に入る、いちばん省かない段階（どれも入らなければ最後の段階）。</summary>
    private static int Smallest(int last, Func<int, double> wanted, double width)
    {
        var level = 0;
        while (level < last && wanted(level) > width)
            level++;
        return level;
    }

    private double RowWidth(int level)
    {
        var (start, end) = (ZoneSize(false, level), ZoneSize(true, level));
        return start.Width + end.Width + (start.Width > 0 && end.Width > 0 ? ZoneGap : 0);
    }

    private Size ZoneSize(bool end, int level)
    {
        double width = 0, height = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (GetIsEnd(child) != end || !At(child, level))
                continue;
            width += child.DesiredSize.Width;
            height = Math.Max(height, child.DesiredSize.Height);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (start, end) = (ZoneSize(false, Level), ZoneSize(true, Level));
        var stacked = IsStacked && end.Width > 0;
        var x = 0.0;
        var right = Math.Max(0, finalSize.Width - end.Width);
        foreach (UIElement child in InternalChildren)
        {
            var shown = At(child, Level);
            if (GetFrom(child) > 0 || GetUntil(child) < int.MaxValue)
                child.IsEnabled = shown; // 省いたものには、Tab でも移らない
            if (!shown)
            {
                child.Arrange(default); // 大きさ 0（描かれず、押せない）
                continue;
            }
            var width = child.DesiredSize.Width;
            if (GetIsEnd(child))
            {
                child.Arrange(new Rect(right, stacked ? start.Height + RowGap : 0, width, stacked ? end.Height : finalSize.Height));
                right += width;
            }
            else
            {
                child.Arrange(new Rect(x, 0, width, stacked ? start.Height : finalSize.Height));
                x += width;
            }
        }
        return finalSize;
    }
}
