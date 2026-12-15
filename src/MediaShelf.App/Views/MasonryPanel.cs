using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 段組みの一覧（2026-12-15 ユーザー希望「こんな感じで画像や動画のサイズに合わせて並べるような機能も欲しい」）。
/// 幅のそろった列に、絵の縦横比のままの高さで詰めて並べる。次の項目はいちばん短い列へ置くので、項目の上端は並びの順に下がっていく
/// （見えている範囲を二分探索で求められる）。見出しは横いっぱいに置き、そこで列の下端をそろえ直す。
/// 画面の近くのものだけを作る（<see cref="MasonryItems"/> を ItemsSource にした ItemsControl で使う）。
/// </summary>
public sealed class MasonryPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(nameof(Columns), typeof(int), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsMeasure, OnLayoutInput));

    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.Register(nameof(ColumnWidth), typeof(double), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure, OnLayoutInput));

    public static readonly DependencyProperty ShapesProperty = DependencyProperty.Register(nameof(Shapes), typeof(ImageShapes), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure, OnShapes));

    /// <summary>フォルダー・グループのカードのテンプレートが右と下に持っている余白。</summary>
    private const double CardMargin = 16;

    /// <summary>フォルダー・グループのカードの下のあき（名前の文字があるので、絵どうしより広い）。</summary>
    private const double CardBottomGap = 10;

    private readonly DispatcherTimer _shapeTimer;
    private readonly Dictionary<object, double> _measured = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Type, double> _typical = [];
    private MasonryItems _items = MasonryItems.Empty;
    private double[] _top = [];
    private double[] _height = [];
    private int[] _column = [];
    private double _tallest;
    private double _total;
    private bool _dirty = true;
    private Size _viewport;
    private double _offset;

    public MasonryPanel()
    {
        ClipToBounds = true;
        _shapeTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(120) };
        _shapeTimer.Tick += (_, _) =>
        {
            _shapeTimer.Stop();
            InvalidateLayout();
        };
        // 画面から外れた一覧が、縦横比の知らせを受け続けないように
        Loaded += (_, _) =>
        {
            Listen(Shapes, false);
            Listen(Shapes, true);
            InvalidateLayout();
        };
        Unloaded += (_, _) =>
        {
            Listen(Shapes, false);
            _shapeTimer.Stop();
        };
    }

    public int Columns { get => (int)GetValue(ColumnsProperty); set => SetValue(ColumnsProperty, value); }

    public double ColumnWidth { get => (double)GetValue(ColumnWidthProperty); set => SetValue(ColumnWidthProperty, value); }

    public ImageShapes? Shapes { get => (ImageShapes?)GetValue(ShapesProperty); set => SetValue(ShapesProperty, value); }

    private static void OnLayoutInput(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var panel = (MasonryPanel)d;
        panel._measured.Clear();
        panel._typical.Clear();
        panel._dirty = true;
    }

    private static void OnShapes(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var panel = (MasonryPanel)d;
        panel.Listen(e.OldValue as ImageShapes, false);
        panel.Listen(e.NewValue as ImageShapes, true);
        panel._dirty = true;
    }

    private void Listen(ImageShapes? shapes, bool on)
    {
        if (shapes is null)
            return;
        if (on)
            shapes.Changed += OnShapeChanged;
        else
            shapes.Changed -= OnShapeChanged;
    }

    /// <summary>絵の縦横比が分かった: 少し待って、まとめて並べ直す（1 枚ごとに動かさない）。</summary>
    private void OnShapeChanged()
    {
        if (!_shapeTimer.IsEnabled)
            _shapeTimer.Start();
    }

    /// <summary>並べ直す（今見えている先頭の項目の位置は保つ）。</summary>
    public void InvalidateLayout()
    {
        _dirty = true;
        InvalidateMeasure();
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move && args.ItemUICount > 0)
            RemoveInternalChildRange(args.Position.Index, args.ItemUICount);
        InvalidateLayout();
    }

    // ---- 置き場所の計算 ----

    private void EnsureLayout()
    {
        var items = ItemsControl.GetItemsOwner(this)?.ItemsSource as MasonryItems ?? MasonryItems.Empty;
        var same = ReferenceEquals(items, _items);
        if (!_dirty && same)
            return;

        // 今見えているものと、画面の上端からのずれ。並べ直したあとも同じところに見せる（いちばん上にいるときは、いちばん上のまま）
        if (items.Scope != _items.Scope)
            _offset = 0;
        var seen = new List<(object Item, double Delta)>();
        if (_offset > 0)
            for (var i = FirstNear(_offset); i < _items.Count && _top[i] < _offset + _viewport.Height; i++)
                if (_top[i] + _height[i] > _offset)
                    seen.Add((_items[i], _offset - _top[i]));

        _items = items;
        if (!same)
        {
            _measured.Clear();
            (_top, _height, _column) = (new double[items.Count], new double[items.Count], new int[items.Count]);
        }
        Place();
        _dirty = false;

        // 一覧が入れ替わった（削除・読み直し）ときは、見えていたもののうち、まだあるものを目印にする
        foreach (var (item, delta) in seen)
        {
            if (IndexOf(item) is >= 0 and var index)
            {
                _offset = _top[index] + delta;
                break;
            }
        }
        _offset = Clamp(_offset);
    }

    private void Place()
    {
        var columns = Math.Max(1, Columns);
        var bottoms = new double[columns];
        _tallest = 0;
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var height = _height[i] = HeightOf(item);
            _tallest = Math.Max(_tallest, height);
            if (item is GalleryRow)
            {
                var top = bottoms.Max();
                (_top[i], _column[i]) = (top, 0);
                Array.Fill(bottoms, top + height);
                continue;
            }
            var column = 0;
            for (var c = 1; c < columns; c++)
                if (bottoms[c] < bottoms[column])
                    column = c;
            (_top[i], _column[i]) = (bottoms[column], column);
            bottoms[column] += height + (item is WorkRow ? ShellViewModel.MasonryGap : CardBottomGap);
        }
        _total = bottoms.Max();
    }

    private double HeightOf(object item) =>
        item is WorkRow row ? Math.Round(ColumnWidth * (Shapes?.HeightRatio(row) ?? ImageShapes.Typical(row)))
        : _measured.TryGetValue(item, out var height) ? height
        : _typical.TryGetValue(item.GetType(), out var typical) ? typical
        : item is GalleryRow ? 48 : Math.Round(ColumnWidth * 0.75) + 60;

    /// <summary>y にかかるかもしれない最初の項目（いちばん背の高いものの分だけ手前から見る）。</summary>
    private int FirstNear(double y)
    {
        var (low, high) = (0, _top.Length);
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (_top[mid] + _tallest <= y)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    private int IndexOf(object item)
    {
        for (var i = 0; i < _items.Count; i++)
            if (ReferenceEquals(_items[i], item) || item is WorkRow a && _items[i] is WorkRow b && a.Work.Id == b.Work.Id
                || item is GroupHeaderRow a1 && _items[i] is GroupHeaderRow b1 && a1.Label == b1.Label)
                return i;
        return -1;
    }

    /// <summary>項目の置き場所（一覧の上端から）。</summary>
    public Rect PlaceOf(int index) => new(_column[index] * (ColumnWidth + ShellViewModel.MasonryGap), _top[index],
        _items[index] is GalleryRow ? _viewport.Width : ColumnWidth, _height[index]);

    // ---- 画面の近くだけを作る ----

    protected override Size MeasureOverride(Size availableSize)
    {
        _viewport = new Size(double.IsInfinity(availableSize.Width) ? Columns * (ColumnWidth + ShellViewModel.MasonryGap) : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height);
        _ = InternalChildren; // ItemContainerGenerator は、子の一覧を一度読むまで使えない
        for (var pass = 0; pass < 4; pass++)
        {
            EnsureLayout();
            if (!Realize())
                break;
            _dirty = true; // 見出し・フォルダーのカードの高さが分かった: 置き直す
        }
        EnsureLayout();
        ScrollOwner?.InvalidateScrollInfo();
        return _viewport;
    }

    /// <summary>
    /// 見えている範囲と、その前後（上に半画面・下に 1 画面。絵の形を見える前に知るため）を作って測る。見込みと違う高さがあれば true。
    /// </summary>
    private bool Realize()
    {
        var first = FirstNear(_offset - _viewport.Height / 2);
        var end = first;
        while (end < _items.Count && _top[end] < _offset + _viewport.Height * 2)
            end++;

        var generator = ItemContainerGenerator;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var at = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(at);
            if (index >= first && index < end)
                continue;
            ((IRecyclingItemContainerGenerator)generator).Recycle(at, 1);
            RemoveInternalChildRange(i, 1);
        }
        if (first >= end)
            return false;

        var changed = false;
        var start = generator.GeneratorPositionFromIndex(first);
        var childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
        using (generator.StartAt(start, GeneratorDirection.Forward, true))
        {
            for (var i = first; i < end; i++, childIndex++)
            {
                if (generator.GenerateNext(out _) is not UIElement child)
                    break;
                if (childIndex >= InternalChildren.Count || !ReferenceEquals(InternalChildren[childIndex], child))
                {
                    if (childIndex >= InternalChildren.Count)
                        AddInternalChild(child);
                    else
                        InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }
                var item = _items[i];
                if (item is WorkRow)
                {
                    child.Measure(new Size(ColumnWidth, _height[i]));
                    continue;
                }
                child.Measure(new Size(item is GalleryRow ? _viewport.Width : ColumnWidth + CardMargin, double.PositiveInfinity));
                var height = item is GalleryRow ? child.DesiredSize.Height : Math.Max(0, child.DesiredSize.Height - CardMargin);
                _typical[item.GetType()] = height;
                _measured[item] = height;
                changed |= Math.Abs(height - _height[i]) > 0.5;
            }
        }
        return changed;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var index = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0));
            if (index < 0 || index >= _items.Count)
                continue;
            var place = PlaceOf(index);
            var extra = _items[index] is WorkRow or GalleryRow ? 0 : CardMargin;
            InternalChildren[i].Arrange(new Rect(place.X, place.Y - _offset, place.Width + extra, place.Height + extra));
        }
        return finalSize;
    }

    // ---- スクロール ----

    private double Clamp(double offset) => Math.Max(0, Math.Min(offset, _total - _viewport.Height));

    public bool CanVerticallyScroll { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public double ExtentWidth => _viewport.Width;
    public double ExtentHeight => _total;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;
    public ScrollViewer? ScrollOwner { get; set; }

    public void SetVerticalOffset(double offset)
    {
        offset = double.IsNaN(offset) ? 0 : Clamp(offset);
        if (Math.Abs(offset - _offset) < 0.01)
            return;
        _offset = offset;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetHorizontalOffset(double offset) { }

    // カードの一覧（VirtualizingStackPanel のピクセル単位）と同じ量
    private static double WheelStep => Math.Max(1, SystemParameters.WheelScrollLines) * 16;

    public void LineUp() => SetVerticalOffset(_offset - 16);
    public void LineDown() => SetVerticalOffset(_offset + 16);
    public void PageUp() => SetVerticalOffset(_offset - _viewport.Height);
    public void PageDown() => SetVerticalOffset(_offset + _viewport.Height);
    public void MouseWheelUp() => SetVerticalOffset(_offset - WheelStep);
    public void MouseWheelDown() => SetVerticalOffset(_offset + WheelStep);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (!ReferenceEquals(child, visual) && !child.IsAncestorOf(visual))
                continue;
            ShowIndex(ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(i, 0)));
            break;
        }
        return rectangle;
    }

    protected override void BringIndexIntoView(int index)
    {
        EnsureLayout();
        ShowIndex(index);
    }

    /// <summary>見えていればそのまま、外にあれば見えるところまで最小の量だけ動かす。</summary>
    private void ShowIndex(int index)
    {
        if (index < 0 || index >= _items.Count)
            return;
        var (top, bottom) = (_top[index], _top[index] + _height[index]);
        if (top < _offset || bottom - top > _viewport.Height)
            SetVerticalOffset(top);
        else if (bottom > _offset + _viewport.Height)
            SetVerticalOffset(bottom - _viewport.Height);
    }
}
