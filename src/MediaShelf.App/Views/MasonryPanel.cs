using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 段組みの一覧（2026-12-15 ユーザー希望「こんな感じで画像や動画のサイズに合わせて並べるような機能も欲しい」）。
/// 幅のそろった列に、絵の縦横比のままの高さで詰めて並べる。次の項目はいちばん短い列へ置くので、項目の上端は並びの順に下がっていく
/// （見えている範囲を二分探索で求められる）。見出しは横いっぱいに置き、そこで列の下端をそろえ直す。
/// 画面の近くのものだけを作る（<see cref="MasonryItems"/> を ItemsSource にした ItemsControl で使う）。
/// 作者のページ（<see cref="RowHeight"/> を入れたとき）は、列に詰める代わりに、段ごとに高さをそろえて幅いっぱいに並べ、絵の下に名前の段を空ける
/// （2026-12-16。区切り方はダウンロードの画面の壁と同じ <see cref="ArrivalRows"/>）。
/// </summary>
public sealed class MasonryPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ColumnsProperty = DependencyProperty.Register(nameof(Columns), typeof(int), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsMeasure, OnLayoutInput));

    public static readonly DependencyProperty ColumnWidthProperty = DependencyProperty.Register(nameof(ColumnWidth), typeof(double), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(200.0, FrameworkPropertyMetadataOptions.AffectsMeasure, OnLayoutInput));

    public static readonly DependencyProperty RowHeightProperty = DependencyProperty.Register(nameof(RowHeight), typeof(double), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure, OnLayoutInput));

    public static readonly DependencyProperty IsSquareProperty = DependencyProperty.Register(nameof(IsSquare), typeof(bool), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure, OnLayoutInput));

    public static readonly DependencyProperty ShapesProperty = DependencyProperty.Register(nameof(Shapes), typeof(ImageShapes), typeof(MasonryPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure, OnShapes));

    /// <summary>フォルダー・グループのカードのテンプレートが右と下に持っている余白。</summary>
    private const double CardMargin = 16;

    /// <summary>フォルダー・グループのカードの下のあき（名前の文字があるので、絵どうしより広い）。</summary>
    private const double CardBottomGap = 10;

    /// <summary>段の高さをそろえて並べるときの、絵の下の名前の段と、段のあき（ダウンロードの画面の壁と同じ）。</summary>
    private const double NameHeight = ArrivalTile.CaptionHeight, RowGap = 11;

    private readonly DispatcherTimer _shapeTimer;
    private readonly Dictionary<object, double> _measured = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Type, double> _typical = [];
    private MasonryItems _items = MasonryItems.Empty;
    private double[] _top = [];
    private double[] _height = [];
    private double[] _left = [];
    private double[] _width = [];

    /// <summary>列の番号（段の高さをそろえて並べるときは、段の番号）。</summary>
    private int[] _column = [];
    private double _placedWidth;
    private double _tallest;
    private double _total;
    private bool _dirty = true;
    private Size _viewport;
    private double _offset;

    /// <summary>
    /// 別の場所を開いたばかりで、まだ見えている分だけを作っている。前後の分まで一度に作ると、見えない絵のぶん、開くのが遅くなる
    /// （2026-12-16 実データの写しで、作者のページが出るまでの時間の半分だった）ので、画面に出たあと（MakeRest）で作る。
    /// </summary>
    private bool _isFresh;
    private bool _isRestQueued;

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

    /// <summary>段の高さの目安（0 なら、段の高さをそろえずに列へ詰める）。</summary>
    public double RowHeight { get => (double)GetValue(RowHeightProperty); set => SetValue(RowHeightProperty, value); }

    private bool IsInRows => RowHeight > 0;

    /// <summary>絵の形にかかわらず、作品を正方形に並べる（写真の流れ）。</summary>
    public bool IsSquare { get => (bool)GetValue(IsSquareProperty); set => SetValue(IsSquareProperty, value); }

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
            (_offset, _isFresh) = (0, true);
        var seen = new List<(object Item, double Delta)>();
        if (_offset > 0)
            for (var i = FirstNear(_offset); i < _items.Count && _top[i] < _offset + _viewport.Height; i++)
                if (_top[i] + _height[i] > _offset)
                    seen.Add((_items[i], _offset - _top[i]));

        _items = items;
        if (!same)
        {
            _measured.Clear();
            (_top, _height, _left, _width, _column) = (new double[items.Count], new double[items.Count], new double[items.Count], new double[items.Count], new int[items.Count]);
        }
        Place();
        _dirty = false;
        _line = (-1, 0);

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
        _tallest = 0;
        _placedWidth = _viewport.Width;
        if (IsInRows)
            PlaceInRows();
        else
            PlaceInColumns();
    }

    /// <summary>絵の高さをそろえた段を、上から順に置く（項目は作品だけ。見出しは横いっぱい）。</summary>
    private void PlaceInRows()
    {
        var (top, line) = (0.0, 0);
        for (var i = 0; i < _items.Count; line++)
        {
            if (_items[i] is GalleryRow)
            {
                Put(i, 0, _viewport.Width, HeightOf(_items[i]));
                top += _height[i++];
                continue;
            }
            var first = i;
            while (i < _items.Count && _items[i] is not GalleryRow)
                i++;
            var ratios = new double[i - first];
            for (var n = 0; n < ratios.Length; n++)
                ratios[n] = ArrivalRows.Shape(_items[first + n] is WorkRow work ? 1 / (Shapes?.HeightRatio(work) ?? ImageShapes.Typical(work)) : 1);
            foreach (var row in ArrivalRows.Break(ratios, _viewport.Width, RowHeight))
            {
                var height = Math.Round(row.Height) + NameHeight;
                var places = ArrivalRows.Place(ratios, row, _viewport.Width);
                for (var n = 0; n < row.Count; n++)
                    Put(first + row.First + n, places[n].Left, places[n].Width, height);
                top += height + RowGap;
                line++;
            }
        }
        _total = top;

        void Put(int index, double left, double width, double height)
        {
            (_top[index], _left[index], _width[index], _height[index], _column[index]) = (top, left, width, height, line);
            _tallest = Math.Max(_tallest, height);
        }
    }

    private void PlaceInColumns()
    {
        var columns = Math.Max(1, Columns);
        var bottoms = new double[columns];
        for (var i = 0; i < _items.Count; i++)
        {
            var item = _items[i];
            var height = _height[i] = HeightOf(item);
            _tallest = Math.Max(_tallest, height);
            if (item is GalleryRow)
            {
                var top = bottoms.Max();
                (_top[i], _column[i], _left[i], _width[i]) = (top, 0, 0, _viewport.Width);
                Array.Fill(bottoms, top + height);
                continue;
            }
            var column = 0;
            for (var c = 1; c < columns; c++)
                if (bottoms[c] < bottoms[column])
                    column = c;
            (_top[i], _column[i], _left[i], _width[i]) = (bottoms[column], column, column * (ColumnWidth + ShellViewModel.MasonryGap), ColumnWidth);
            bottoms[column] += height + (item is WorkRow ? ShellViewModel.MasonryGap : CardBottomGap);
        }
        _total = bottoms.Max();
    }

    private double HeightOf(object item) =>
        item is WorkRow row ? IsSquare ? ColumnWidth : Math.Round(ColumnWidth * (Shapes?.HeightRatio(row) ?? ImageShapes.Typical(row)))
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
                || item is GroupHeaderRow a1 && _items[i] is GroupHeaderRow b1 && a1.Label == b1.Label
                || item is AuthorHeaderRow && _items[i] is AuthorHeaderRow || item is CollectionHeaderRow && _items[i] is CollectionHeaderRow
                || item is PhotoMemoriesRow && _items[i] is PhotoMemoriesRow)
                return i;
        return -1;
    }

    /// <summary>項目の置き場所（一覧の上端から）。</summary>
    public Rect PlaceOf(int index) => new(_left[index], _top[index], _items[index] is GalleryRow ? _viewport.Width : _width[index], _height[index]);

    /// <summary>いちばん上に見えている項目（見出しは除く。上の端から始まるもの、なければ上の端にかかっているもの）。</summary>
    public object? TopItem
    {
        get
        {
            EnsureLayout();
            var near = -1;
            for (var i = FirstNear(_offset); i < _items.Count && _top[i] < _offset + _viewport.Height / 2; i++)
            {
                if (_items[i] is GalleryRow)
                    continue;
                if (_top[i] >= _offset - 1)
                    return _items[i];
                if (near < 0 && _top[i] + _height[i] > _offset)
                    near = i;
            }
            return near < 0 ? null : _items[near];
        }
    }

    /// <summary>その項目を、いちばん上に出す（まとまりの始めなら、見出しから）。</summary>
    public void ScrollToItem(object item)
    {
        EnsureLayout();
        if (IndexOf(item) is >= 0 and var index)
            SetVerticalOffset(_top[index > 0 && _items[index - 1] is GroupHeaderRow ? index - 1 : index]);
    }

    // ---- キー操作（2026-12-15） ----

    /// <summary>
    /// 矢印・Home / End・PageUp / PageDown を押したときに選ぶ項目の番号（動けなければ index のまま、項目がなければ -1）。
    /// ↑↓ は同じ列の上下、←→ は隣の列の同じ高さの絵（端の列では、次・前の段へ続く）。見出しは飛ばす。
    /// 段の高さをそろえて並べているときは、←→ が前・次の絵、↑↓ が隣の段のいちばん近い絵。
    /// </summary>
    public int Neighbor(int index, Key key)
    {
        EnsureLayout();
        if (key == Key.Home)
            return Next(-1, 1, _ => true);
        if (key == Key.End)
            return Next(_items.Count, -1, _ => true);
        if (index < 0 || index >= _items.Count || _items[index] is GalleryRow)
            return Next(FirstNear(_offset) - 1, 1, i => _top[i] + _height[i] / 2 > _offset) is >= 0 and var shown ? shown : Next(-1, 1, _ => true);
        var found = key switch
        {
            Key.Down => IsInRows ? NextRow(index, 1) : Vertical(index, 1),
            Key.Up => IsInRows ? NextRow(index, -1) : Vertical(index, -1),
            Key.Right => IsInRows ? Next(index, 1, _ => true) : Beside(index, 1),
            Key.Left => IsInRows ? Next(index, -1, _ => true) : Beside(index, -1),
            Key.PageDown => Closest(index, Middle(index) + _viewport.Height),
            Key.PageUp => Closest(index, Middle(index) - _viewport.Height),
            _ => -1,
        };
        return found < 0 ? index : found;
    }

    private double Middle(int index) => _top[index] + _height[index] / 2;

    private double Center(int index) => _left[index] + _width[index] / 2;

    /// <summary>from の次（前）の、見出しでなくて条件に合う項目。なければ -1。</summary>
    private int Next(int from, int by, Func<int, bool> match)
    {
        for (var i = from + by; i >= 0 && i < _items.Count; i += by)
            if (_items[i] is not GalleryRow && match(i))
                return i;
        return -1;
    }

    /// <summary>同じ列のすぐ上・下。見出しを越えるときは、次（前）のグループのいちばん近い列。</summary>
    private int Vertical(int index, int by)
    {
        var (best, crossed) = (-1, false);
        for (var i = index + by; i >= 0 && i < _items.Count; i += by)
        {
            if (_items[i] is GalleryRow)
            {
                if (best >= 0)
                    break;
                crossed = true;
                continue;
            }
            if (!crossed && _column[i] == _column[index])
                return i;
            // 見出しの向こう: 近い列から。同じ列なら、こちらに近いほう（先に見つかったほう）
            if (crossed && (best < 0 || Math.Abs(_column[i] - _column[index]) < Math.Abs(_column[best] - _column[index])))
                best = i;
        }
        return best;
    }

    /// <summary>隣の段の、横の位置がいちばん近い絵。続けて押しても、横の位置は始めの絵のまま。</summary>
    private int NextRow(int index, int by)
    {
        var x = _line.Index == index ? _line.Y : Center(index);
        var best = -1;
        for (var i = Next(index, by, i => _column[i] != _column[index]); i >= 0 && i < _items.Count && (best < 0 || _column[i] == _column[best]); i += by)
        {
            if (best < 0 || Math.Abs(Center(i) - x) < Math.Abs(Center(best) - x))
                best = i;
        }
        if (best >= 0)
            _line = (best, x);
        return best;
    }

    /// <summary>←→ を続けている間の横の線（最後に選んだ項目と、線の高さ。段の高さをそろえて並べているときは、↑↓ を続けている間の横の位置）。</summary>
    private (int Index, double Y) _line = (-1, 0);

    /// <summary>
    /// ←→ の隣: 横に 1 本の線を引いて、隣の列の、その線にかかる（なければいちばん近い）絵。続けて押しても線は動かさないので、高さがばらばらでもずれていかない。
    /// 端の列では、左端の列の 1 つ下（上）の絵に線を引き直して続ける。グループの終わりでは次（前）のグループへ。
    /// </summary>
    private int Beside(int index, int by)
    {
        var y = _line.Index == index ? _line.Y : Middle(index);
        var (first, last) = (index, index);
        while (first > 0 && _items[first - 1] is not GalleryRow)
            first--;
        while (last + 1 < _items.Count && _items[last + 1] is not GalleryRow)
            last++;
        var right = 0;
        for (var i = first; i <= last; i++)
            right = Math.Max(right, _column[i]);
        var column = _column[index] + by;
        int found;
        if (column >= 0 && column <= right)
        {
            found = AtLine(first, last, column, y);
        }
        else
        {
            var next = AtLine(first, last, 0, y) + by;
            while (next >= first && next <= last && _column[next] != 0)
                next += by;
            if (next < first || next > last)
                found = next = Next(by > 0 ? last : first, by, _ => true);
            else
                found = by > 0 ? next : AtLine(first, last, right, Middle(next));
            if (found < 0)
                return -1;
            y = Middle(next);
        }
        _line = (found, y);
        return found;
    }

    /// <summary>その列の中で、高さ y にかかる（なければいちばん近い）項目。</summary>
    private int AtLine(int first, int last, int column, double y)
    {
        var (best, distance) = (first, double.MaxValue);
        for (var i = first; i <= last; i++)
        {
            if (_column[i] != column)
                continue;
            var away = Math.Max(0, Math.Max(_top[i] - y, y - _top[i] - _height[i]));
            if (away < distance)
                (best, distance) = (i, away);
        }
        return best;
    }

    /// <summary>y にいちばん近い項目（今の項目より y の側だけ。列はできるだけ同じ）。</summary>
    private int Closest(int index, double y)
    {
        var (best, distance, middle) = (-1, double.MaxValue, Middle(index));
        for (var i = 0; i < _items.Count; i++)
        {
            if (_items[i] is GalleryRow || i == index || (y > middle ? Middle(i) <= middle : Middle(i) >= middle))
                continue;
            var away = Math.Abs(Middle(i) - y) + Math.Abs(Center(i) - Center(index));
            if (away < distance)
                (best, distance) = (i, away);
        }
        return best;
    }

    // ---- 画面の近くだけを作る ----

    protected override Size MeasureOverride(Size availableSize)
    {
        _viewport = new Size(double.IsInfinity(availableSize.Width) ? Columns * (ColumnWidth + ShellViewModel.MasonryGap) : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height);
        if (IsInRows && Math.Abs(_viewport.Width - _placedWidth) > 0.5)
            _dirty = true; // 幅いっぱいに並べるので、幅が変わったら区切り直す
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
        if (_isFresh && !_isRestQueued)
        {
            _isRestQueued = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, MakeRest); // 描く（Render）・操作（Input）のあと
        }
        return _viewport;
    }

    /// <summary>開いた画面を出し終えた: 前後の分も作る。</summary>
    private void MakeRest()
    {
        (_isFresh, _isRestQueued) = (false, false);
        InvalidateMeasure();
    }

    /// <summary>
    /// 見えている範囲と、その前後（上に半画面・下に 1 画面。絵の形を見える前に知るため。開いたばかりのときは、まだ作らない）を作って測る。
    /// 見込みと違う高さがあれば true。
    /// </summary>
    private bool Realize()
    {
        var first = FirstNear(_isFresh ? _offset : _offset - _viewport.Height / 2);
        var end = first;
        while (end < _items.Count && _top[end] < _offset + _viewport.Height * (_isFresh ? 1 : 2))
            end++;

        var generator = ItemContainerGenerator;
        for (var i = InternalChildren.Count - 1; i >= 0; i--)
        {
            var at = new GeneratorPosition(i, 0);
            var index = generator.IndexFromGeneratorPosition(at);
            if (index >= first && index < end || index >= 0 && _items[index] is AuthorHeaderRow or CollectionHeaderRow)
                continue; // 作者のページの見出しは、見えなくなっても残す（戻るたびに作り直さない）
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
                    child.Measure(new Size(_width[i], _height[i]));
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
