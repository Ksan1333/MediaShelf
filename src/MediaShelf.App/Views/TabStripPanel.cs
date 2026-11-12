using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MediaShelf.App.Views;

/// <summary>
/// 画面のタブを横に並べるパネル（v0.72.0）。ブラウザーと同じく、幅が足りなくなったら全部のタブを同じ幅に縮める。
/// 1 つの幅は MaxTabWidth まで。MinTabWidth より細くはしない（それでも入らない分は右で切れる）。
/// 2026-11-12 ユーザー希望「タブをアニメーションのように塗るっと動くようにしたい」: 開く・閉じる・並べ替え・幅が変わるとき、
/// タブは前にいた場所から新しい場所へすべって動く（ブラウザーのタブと同じ）。新しいタブは左から伸びながら現れる。
/// 窓の幅が変わっただけ（並びも数も同じ）のときはすべらせない（追いかけて遅れて見えるため）。
/// ドラッグ中のタブ（<see cref="DraggedItem"/>）はマウスについて動くので、すべらせない。
/// </summary>
public sealed class TabStripPanel : Panel
{
    public double MaxTabWidth { get; set; } = 220;
    public double MinTabWidth { get; set; } = 56;

    /// <summary>すべって動く時間。</summary>
    internal static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(220));

    private static readonly IEasingFunction Ease = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    /// <summary>ドラッグで動かしているタブの中身（マウスについて動く。パネルはすべらせない。一度に 1 つ）。</summary>
    internal static object? DraggedItem { get; set; }

    /// <summary>タブ 1 つの幅（幅 available に count 個を並べるとき）。</summary>
    public static double TabWidth(double available, int count, double min, double max) =>
        count == 0 ? 0 : double.IsInfinity(available) ? max : Math.Clamp(available / count, min, max);

    private double _tabWidth;

    /// <summary>
    /// タブ（中身の ScreenTab。並べ替えで入れ物が作り直されても同じタブと分かるように、入れ物ではなく中身で覚える）ごとの、前に置いた左端。
    /// </summary>
    private readonly Dictionary<object, double> _lastLeft = new(ReferenceEqualityComparer.Instance);

    private bool _arrangedOnce;

    /// <summary>前に置いたタブの並び（並び・数が同じなら、幅が変わっただけ）。</summary>
    private List<object> _lastOrder = [];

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
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var order = InternalChildren.Cast<UIElement>().Select(KeyOf).ToList();
        var reordered = !order.SequenceEqual(_lastOrder, ReferenceEqualityComparer.Instance);
        _lastOrder = order;
        foreach (UIElement child in InternalChildren)
        {
            child.Arrange(new Rect(x, 0, _tabWidth, finalSize.Height));
            var key = KeyOf(child);
            seen.Add(key);
            if (_arrangedOnce && reordered && !ReferenceEquals(key, DraggedItem))
            {
                if (_lastLeft.TryGetValue(key, out var lastLeft))
                    SlideFrom(child, lastLeft, x);
                else
                    Appear(child);
            }
            _lastLeft[key] = x;
            x += _tabWidth;
        }
        foreach (var gone in _lastLeft.Keys.Where(k => !seen.Contains(k)).ToList())
            _lastLeft.Remove(gone);
        _arrangedOnce = InternalChildren.Count > 0;
        return finalSize;
    }

    private static object KeyOf(UIElement child) => child is FrameworkElement { DataContext: { } item } ? item : child;

    /// <summary>今見えている場所（前の左端＋動いている途中のずれ）から、新しい左端へすべらせる。</summary>
    private static void SlideFrom(UIElement child, double lastLeft, double left)
    {
        var shift = Shift(child);
        var visibleLeft = lastLeft + shift.X;
        if (Math.Abs(visibleLeft - left) < 0.5)
            return;
        shift.BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(visibleLeft - left, 0, SlideDuration) { EasingFunction = Ease });
    }

    /// <summary>新しいタブ: 少し左から、薄い状態ですべり込む。</summary>
    private void Appear(UIElement child)
    {
        Shift(child).BeginAnimation(TranslateTransform.XProperty,
            new DoubleAnimation(-Math.Min(_tabWidth, 48), 0, SlideDuration) { EasingFunction = Ease });
        child.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, SlideDuration) { EasingFunction = Ease });
    }

    /// <summary>タブのずれ（RenderTransform の TranslateTransform。なければ付ける）。</summary>
    internal static TranslateTransform Shift(UIElement child)
    {
        if (child.RenderTransform is TranslateTransform shift && !shift.IsFrozen)
            return shift;
        shift = new TranslateTransform();
        child.RenderTransform = shift;
        return shift;
    }

    /// <summary>ドラッグを離したタブを、マウスの場所から置き場所へすべらせて戻す。</summary>
    internal static void SettleDragged(UIElement child)
    {
        var shift = Shift(child);
        var from = shift.X;
        if (Math.Abs(from) < 0.5)
            return;
        shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(from, 0, SlideDuration) { EasingFunction = Ease });
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
