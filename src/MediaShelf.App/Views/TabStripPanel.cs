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
/// 2026-12-16: サイドバーに縦に並べる向き（<see cref="Orientation"/>）と、帯の外へ引き出したタブの場所をつめる（<see cref="LiftedItem"/>）・
/// 引き出したタブを重ねた帯にすき間をあける（<see cref="GapIndex"/>）を足した。
/// </summary>
public sealed class TabStripPanel : Panel
{
    public double MaxTabWidth { get; set; } = 220;
    public double MinTabWidth { get; set; } = 56;

    /// <summary>並べる向き。縦のときは、幅いっぱい・高さ <see cref="RowHeight"/> で並べる（入らない分は外の ScrollViewer で送る）。</summary>
    public Orientation Orientation
    {
        get => (Orientation)GetValue(OrientationProperty);
        set => SetValue(OrientationProperty, value);
    }

    public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(nameof(Orientation), typeof(Orientation), typeof(TabStripPanel),
        new FrameworkPropertyMetadata(Orientation.Horizontal, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsArrange,
            static (o, _) => ((TabStripPanel)o).ForgetPlaces()));

    /// <summary>向きが変わった: 前の向きの場所からはすべらせない。</summary>
    private void ForgetPlaces()
    {
        _lastLeft.Clear();
        _arrangedOnce = false;
    }

    public double RowHeight { get; set; } = 34;

    private bool IsVertical => Orientation == Orientation.Vertical;

    /// <summary>引き出したタブを入れるすき間の位置（引き出したタブを除いた並びで数える。なければ -1）。</summary>
    public int GapIndex
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            _slide = true;
            InvalidateMeasure();
        }
    } = -1;

    /// <summary>帯の外へ引き出しているタブの中身（場所をつめ、見えなくする。マウスは捕まえたままなので、並びには残す）。一度に 1 つ。</summary>
    internal static object? LiftedItem { get; private set; }

    /// <summary>この帯のタブを引き出した・戻した。</summary>
    internal void SetLifted(object? item)
    {
        LiftedItem = item;
        _slide = true;
        InvalidateMeasure();
    }

    /// <summary>並び・数が同じでも、次の並べ直しですべらせる（引き出した・すき間が動いた）。</summary>
    private bool _slide;

    /// <summary>すべって動く時間。</summary>
    internal static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(220));

    private static readonly IEasingFunction Ease = Freeze(new CubicEase { EasingMode = EasingMode.EaseOut });

    /// <summary>ドラッグで動かしているタブの中身（マウスについて動く。パネルはすべらせない。一度に 1 つ）。</summary>
    internal static object? DraggedItem { get; set; }

    /// <summary>タブ 1 つの幅（幅 available に count 個を並べるとき）。</summary>
    public static double TabWidth(double available, int count, double min, double max) =>
        count == 0 ? 0 : double.IsInfinity(available) ? max : Math.Clamp(available / count, min, max);

    /// <summary>タブ 1 つの長さ（横の並びなら幅、縦の並びなら高さ）。</summary>
    private double _length;

    internal double TabLength => _length;

    /// <summary>
    /// タブ（中身の ScreenTab。並べ替えで入れ物が作り直されても同じタブと分かるように、入れ物ではなく中身で覚える）ごとの、前に置いた左端。
    /// </summary>
    private readonly Dictionary<object, double> _lastLeft = new(ReferenceEqualityComparer.Instance);

    private bool _arrangedOnce;

    /// <summary>前に置いたタブの並び（並び・数が同じなら、幅が変わっただけ）。</summary>
    private List<object> _lastOrder = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        // 引き出している間も、もとの帯のタブの幅は変えない（戻すときに全部が伸び縮みしないように）。すき間をあける別の窓の帯は 1 つ分多く数える
        var lifted = InternalChildren.Cast<UIElement>().Any(IsLifted);
        var count = InternalChildren.Count + (GapIndex >= 0 && !lifted ? 1 : 0);
        if (IsVertical)
        {
            _length = RowHeight;
            foreach (UIElement child in InternalChildren)
                child.Measure(new Size(availableSize.Width, RowHeight));
            return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, RowHeight * (count - (lifted && GapIndex < 0 ? 1 : 0)));
        }
        _length = TabWidth(availableSize.Width, count, MinTabWidth, MaxTabWidth);
        var height = 0.0;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(new Size(_length, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }
        var width = _length * (count - (lifted && GapIndex < 0 ? 1 : 0));
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var at = 0.0;
        var slot = 0;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var order = InternalChildren.Cast<UIElement>().Select(KeyOf).ToList();
        var reordered = _slide || !order.SequenceEqual(_lastOrder, ReferenceEqualityComparer.Instance);
        _slide = false;
        _lastOrder = order;
        foreach (UIElement child in InternalChildren)
        {
            var key = KeyOf(child);
            seen.Add(key);
            var lifted = IsLifted(child);
            if (!lifted && slot++ == GapIndex)
                at += _length;
            child.Arrange(IsVertical ? new Rect(0, at, finalSize.Width, _length) : new Rect(at, 0, _length, finalSize.Height));
            if (lifted)
            {
                _lastLeft[key] = at;
                continue;
            }
            if (_arrangedOnce && reordered && !ReferenceEquals(key, DraggedItem))
            {
                if (_lastLeft.TryGetValue(key, out var lastLeft))
                    SlideFrom(child, lastLeft, at);
                else
                    Appear(child);
            }
            _lastLeft[key] = at;
            at += _length;
        }
        foreach (var gone in _lastLeft.Keys.Where(k => !seen.Contains(k)).ToList())
            _lastLeft.Remove(gone);
        _arrangedOnce = InternalChildren.Count > 0;
        return finalSize;
    }

    private static bool IsLifted(UIElement child) => LiftedItem is { } item && ReferenceEquals(KeyOf(child), item);

    private static object KeyOf(UIElement child) => child is FrameworkElement { DataContext: { } item } ? item : child;

    /// <summary>今見えている場所（前の左端＋動いている途中のずれ）から、新しい左端へすべらせる。</summary>
    private void SlideFrom(UIElement child, double lastLeft, double left)
    {
        var shift = Shift(child);
        var visibleLeft = lastLeft + (IsVertical ? shift.Y : shift.X);
        if (Math.Abs(visibleLeft - left) < 0.5)
            return;
        shift.BeginAnimation(Axis,
            new DoubleAnimation(visibleLeft - left, 0, SlideDuration) { EasingFunction = Ease });
    }

    /// <summary>新しいタブ: 少し左から、薄い状態ですべり込む。</summary>
    private void Appear(UIElement child)
    {
        Shift(child).BeginAnimation(Axis,
            new DoubleAnimation(-Math.Min(_length, IsVertical ? 14 : 48), 0, SlideDuration) { EasingFunction = Ease });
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

    /// <summary>すべらせる向き。</summary>
    private DependencyProperty Axis => IsVertical ? TranslateTransform.YProperty : TranslateTransform.XProperty;

    /// <summary>帯の中の点の、並びの向きの位置。</summary>
    internal double Along(Point point) => IsVertical ? point.Y : point.X;

    /// <summary>並びの向きの、見えている帯の長さ。</summary>
    internal double Extent => IsVertical ? ActualHeight : ActualWidth;

    /// <summary>タブを、並びの向きの位置 left に見せる（ドラッグ中。すべらせない）。</summary>
    internal void Place(UIElement child, double left)
    {
        var shift = Shift(child);
        shift.BeginAnimation(Axis, null);
        shift.SetValue(Axis, left - Along((Point)VisualTreeHelper.GetOffset(child)));
    }

    /// <summary>並びの向きの位置 along に入れるときの位置（引き出しているタブを除いた並びで数える）。</summary>
    internal int InsertIndexAt(double along) =>
        InsertIndex(along, _length, InternalChildren.Cast<UIElement>().Count(c => !IsLifted(c)));

    /// <summary>点の下の場所。すき間をあけたあとの並びでも同じ答えになる（あけたすき間が点の下に来て、行ったり来たりしない）。</summary>
    public static int InsertIndex(double along, double length, int count) =>
        length <= 0 ? count : Math.Clamp((int)Math.Floor(along / length), 0, count);

    /// <summary>ドラッグを離したタブを、マウスの場所から置き場所へすべらせて戻す。</summary>
    internal void SettleDragged(UIElement child)
    {
        var shift = Shift(child);
        var from = IsVertical ? shift.Y : shift.X;
        if (Math.Abs(from) < 0.5)
            return;
        shift.BeginAnimation(Axis, new DoubleAnimation(from, 0, SlideDuration) { EasingFunction = Ease });
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }
}
