using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Services;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 届いた日ごとの絵の壁（2026-12-16 ユーザー承認の絵）。日の見出しの下に、高さのそろった段で絵を並べる（<see cref="ArrivalRows"/>）。
/// 全体の置き場所を先に計算し、見えている分と前後の少しだけを作る（何千件あっても、開くのとスクロールが重くならない）。
/// 並べ直しても、見ていた絵は同じ場所に残す。
/// </summary>
internal sealed class ArrivalWall : Panel, IScrollInfo
{
    private const double HeaderHeight = 32, RowGap = 11, DayGap = 13, MoreHeight = 34, BottomSpace = 24;

    /// <summary>前の日は、これより多いと数段だけ出す（まとめて保存した日が何百件もあると、その前の日まで遠くなる）。</summary>
    private const int FoldOver = 60, FoldedRows = 4, FoldedItems = 120;

    private enum Part { Header, Row, More }

    private sealed record Block(ArrivalDay Day, IReadOnlyList<ArrivalItem> Items, double[] Shapes, int Hidden, double Top);

    private sealed record Line(Part Part, Block Block, ArrivalRow Row, double Top, double Height);

    private IReadOnlyList<ArrivalDay> _days = [];
    private readonly HashSet<DateOnly> _unfolded = [];
    private readonly List<Block> _blocks = [];
    private readonly List<Line> _lines = [];
    private readonly Dictionary<ArrivalItem, ArrivalTile> _tiles = [];
    private readonly Stack<ArrivalTile> _spare = new();
    private readonly Dictionary<DateOnly, ArrivalHeader> _headers = [];
    private readonly Dictionary<DateOnly, Button> _more = [];
    private readonly Dictionary<UIElement, Rect> _places = [];
    private bool _fold = true, _dirty = true, _toTop, _ring;
    private double _offset, _total, _layoutWidth = -1, _rowHeight = 190;
    private Size _viewport;
    private (double Radius, bool RevealOnHover) _blur;
    private ArrivalItem? _current;

    public ArrivalWall()
    {
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.Transparent; // 絵のない所でもホイールを受ける
    }

    /// <summary>絵を押した（Enter も）。</summary>
    public event Action<ArrivalItem>? ItemPressed;

    /// <summary>絵の ✕ を押した（Delete も）。</summary>
    public event Action<ArrivalItem>? ItemDropped;

    public event Action<ArrivalItem, FrameworkElement>? MenuRequested;

    /// <summary>「あと N件を見る」を押した（<see cref="Unfold"/> を呼ぶと、全部出る）。</summary>
    public event Action<ArrivalDay>? MoreRequested;

    /// <summary>絵を作った（見える・もうすぐ見える）。</summary>
    public event Action<ArrivalItem>? Realized;

    /// <summary>絵を片付けた（遠くへ離れた）。</summary>
    public event Action<ArrivalItem>? Released;

    /// <summary>いちばん上に見えている日が変わった。</summary>
    public event Action? DayChanged;

    /// <summary>段の高さの目安（絵の大きさの 大・中・小）。</summary>
    public double RowHeight
    {
        get => _rowHeight;
        set
        {
            if (_rowHeight == value)
                return;
            _rowHeight = value;
            Relayout();
        }
    }

    public (double Radius, bool RevealOnHover) Blur
    {
        get => _blur;
        set
        {
            if (_blur == value)
                return;
            _blur = value;
            foreach (var tile in _tiles.Values)
                tile.Blur = value;
        }
    }

    /// <summary>いちばん上に見えている日（何もなければ null）。</summary>
    public DateOnly? VisibleDay =>
        (_blocks.FindLast(b => b.Top <= _offset + HeaderHeight) ?? _blocks.FirstOrDefault())?.Day.Date;

    /// <summary>今作ってある絵（テスト・見本の画面）。</summary>
    public IReadOnlyCollection<ArrivalTile> Tiles => _tiles.Values;

    /// <summary>出す日を入れ替える。toTop でなければ、見ていた絵を同じ場所に残す。</summary>
    /// <param name="fold">件数の多い前の日を、数段だけにするか（探しているときは全部出す）。</param>
    public void Show(IReadOnlyList<ArrivalDay> days, bool fold, bool toTop = false)
    {
        (_days, _fold) = (days, fold);
        _toTop |= toTop;
        Relayout();
    }

    /// <summary>その日のうち、今並べるもの（件数の多い前の日は、数段に入る分だけを、絵のあるものから）。</summary>
    public IReadOnlyList<ArrivalItem> Shown(ArrivalDay day, bool fold)
    {
        if (!fold || day.IsToday || day.Items.Count <= FoldOver || _unfolded.Contains(day.Date))
            return day.Items;
        var pictured = day.Items.Where(i => i.HasSitePicture).Take(FoldedItems).ToList();
        return pictured.Count >= 12 ? pictured : [.. day.Items.Take(FoldedItems)];
    }

    /// <summary>その日のものを全部出す。</summary>
    public void Unfold(DateOnly date)
    {
        if (_unfolded.Add(date))
            Relayout();
    }

    /// <summary>並べ直す（絵の形が分かったとき・大きさを変えたとき。見ていた絵は同じ場所に残す）。</summary>
    public void Relayout()
    {
        _dirty = true;
        InvalidateMeasure();
    }

    /// <summary>その日の見出しを上の端に出す。</summary>
    public void ScrollToDay(DateOnly date)
    {
        EnsureLayout();
        if (_blocks.Find(b => b.Day.Date == date) is { } block)
            SetVerticalOffset(block.Top);
    }

    /// <summary>その絵の日と、同じ日のもの（並びの順。件数が多くて出していない分も入る）。</summary>
    public (ArrivalDay? Day, IReadOnlyList<ArrivalItem> Items) DayOf(ArrivalItem item) =>
        _days.FirstOrDefault(d => d.Items.Contains(item)) is { } day ? (day, day.Items) : (null, [item]);

    public ArrivalTile? TileOf(ArrivalItem item) => _tiles.GetValueOrDefault(item);

    // ───────────── 置き場所の計算 ─────────────

    private void EnsureLayout()
    {
        var width = Math.Floor(_viewport.Width);
        if (!_dirty && width == _layoutWidth)
            return;
        UiActivity.Mark("ArrivalWall.Layout");
        // 見えている最初の絵を目印にする。いちばん上を見ているときは、上のまま
        var anchor = _toTop || _offset < 1 ? null : _lines.Find(l => l.Part == Part.Row && l.Top + l.Height > _offset);
        var (anchorItem, delta) = anchor is null ? (null, 0.0) : (anchor.Block.Items[anchor.Row.First], anchor.Top - _offset);
        Place(width);
        (_dirty, _layoutWidth) = (false, width);
        if (_toTop)
            _offset = 0;
        _toTop = false;
        if (anchorItem is not null && _lines.Find(l => l.Part == Part.Row && Holds(l, anchorItem)) is { } line)
            _offset = line.Top - delta;
        _offset = Clamp(_offset);
    }

    private static bool Holds(Line line, ArrivalItem item)
    {
        for (var i = line.Row.First; i < line.Row.First + line.Row.Count; i++)
            if (ReferenceEquals(line.Block.Items[i], item))
                return true;
        return false;
    }

    private void Place(double width)
    {
        _blocks.Clear();
        _lines.Clear();
        double top = 0;
        foreach (var day in _days)
        {
            var items = Shown(day, _fold);
            var shapes = items.Select(i => ArrivalRows.Shape(i.Ratio)).ToArray();
            var rows = ArrivalRows.Break(shapes, width, _rowHeight);
            if (!ReferenceEquals(items, day.Items) && rows.Count > FoldedRows)
                rows.RemoveRange(FoldedRows, rows.Count - FoldedRows);
            var block = new Block(day, items, shapes, day.Items.Count - rows.Sum(r => r.Count), top);
            _blocks.Add(block);
            _lines.Add(new Line(Part.Header, block, default, top, HeaderHeight));
            top += HeaderHeight + RowGap;
            foreach (var row in rows)
            {
                var height = Math.Round(row.Height);
                _lines.Add(new Line(Part.Row, block, row, top, height + ArrivalTile.CaptionHeight));
                top += height + ArrivalTile.CaptionHeight + RowGap;
            }
            if (block.Hidden > 0)
            {
                _lines.Add(new Line(Part.More, block, default, top, MoreHeight));
                top += MoreHeight + RowGap;
            }
            top += DayGap;
        }
        _total = _days.Count == 0 ? 0 : top - DayGap - RowGap + BottomSpace;
    }

    /// <summary>y にかかる最初の行。</summary>
    private int FirstNear(double y)
    {
        var (low, high) = (0, _lines.Count);
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (_lines[mid].Top + _lines[mid].Height <= y)
                low = mid + 1;
            else
                high = mid;
        }
        return low;
    }

    // ───────────── 見えている分だけを作る ─────────────

    protected override Size MeasureOverride(Size availableSize)
    {
        _viewport = new Size(double.IsInfinity(availableSize.Width) ? 900 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 600 : availableSize.Height);
        EnsureLayout();
        Realize();
        ScrollOwner?.InvalidateScrollInfo();
        RaiseDay();
        return _viewport;
    }

    /// <summary>見えている行と、上に半画面・下に 1 画面ぶんの絵・見出しを作り、ほかは片付ける。</summary>
    private void Realize()
    {
        _places.Clear();
        var width = _layoutWidth;
        var shown = new HashSet<ArrivalItem>();
        var dates = new HashSet<(Part, DateOnly)>();
        var tiles = new List<(ArrivalItem Item, Rect Place)>();
        for (var i = FirstNear(_offset - _viewport.Height / 2); i < _lines.Count && _lines[i].Top < _offset + _viewport.Height * 2; i++)
        {
            var line = _lines[i];
            if (line.Part != Part.Row)
            {
                dates.Add((line.Part, line.Block.Day.Date));
                UIElement element = line.Part == Part.Header ? HeaderFor(line.Block.Day) : MoreFor(line.Block);
                element.Measure(new Size(width, line.Height));
                _places[element] = new Rect(0, line.Top, line.Part == Part.Header ? width : Math.Min(width, element.DesiredSize.Width), line.Height);
                continue;
            }
            var places = ArrivalRows.Place(line.Block.Shapes, line.Row, width);
            for (var n = 0; n < line.Row.Count; n++)
            {
                var item = line.Block.Items[line.Row.First + n];
                shown.Add(item);
                tiles.Add((item, new Rect(places[n].Left, line.Top, places[n].Width, line.Height)));
            }
        }
        foreach (var (item, tile) in _tiles.Where(t => !shown.Contains(t.Key)).ToList())
        {
            _tiles.Remove(item);
            tile.Show(null);
            InternalChildren.Remove(tile);
            _spare.Push(tile);
            Released?.Invoke(item);
        }
        RemoveMissing(_headers, d => dates.Contains((Part.Header, d)));
        RemoveMissing(_more, d => dates.Contains((Part.More, d)));
        foreach (var (item, place) in tiles)
        {
            if (!_tiles.TryGetValue(item, out var tile))
            {
                tile = _spare.Count > 0 ? _spare.Pop() : NewTile();
                tile.Blur = _blur;
                tile.Show(item);
                tile.IsCurrent = _ring && ReferenceEquals(item, _current);
                _tiles[item] = tile;
                InternalChildren.Add(tile);
                Realized?.Invoke(item);
            }
            tile.Measure(place.Size);
            _places[tile] = place;
        }
    }

    private void RemoveMissing<T>(Dictionary<DateOnly, T> made, Func<DateOnly, bool> stays) where T : UIElement
    {
        foreach (var date in made.Keys.Where(d => !stays(d)).ToList())
        {
            InternalChildren.Remove(made[date]);
            made.Remove(date);
        }
    }

    private ArrivalTile NewTile()
    {
        var tile = new ArrivalTile();
        tile.Pressed += t =>
        {
            if (t.Item is not { } item)
                return;
            SetCurrent(item, ring: false);
            ItemPressed?.Invoke(item);
        };
        tile.Dropped += t => { if (t.Item is { } item) ItemDropped?.Invoke(item); };
        tile.MouseRightButtonUp += (_, e) =>
        {
            if (tile.Item is not { } item)
                return;
            e.Handled = true;
            SetCurrent(item, ring: false);
            MenuRequested?.Invoke(item, tile);
        };
        return tile;
    }

    private ArrivalHeader HeaderFor(ArrivalDay day)
    {
        if (!_headers.TryGetValue(day.Date, out var header))
            InternalChildren.Add(header = _headers[day.Date] = new ArrivalHeader());
        header.Show(day);
        return header;
    }

    private Button MoreFor(Block block)
    {
        if (!_more.TryGetValue(block.Day.Date, out var button))
        {
            button = _more[block.Day.Date] = new Button { Padding = new Thickness(14, 5, 14, 6), Margin = new Thickness(0) };
            button.SetResourceReference(StyleProperty, "FilterButton");
            button.Click += (sender, _) => MoreRequested?.Invoke((ArrivalDay)((Button)sender).DataContext);
            InternalChildren.Add(button);
        }
        button.DataContext = block.Day;
        button.Content = $"あと {block.Hidden:N0}件を見る";
        return button;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        foreach (UIElement child in InternalChildren)
        {
            if (_places.TryGetValue(child, out var place))
                child.Arrange(new Rect(place.X, place.Y - _offset, place.Width, place.Height));
        }
        return finalSize;
    }

    private DateOnly? _raisedDay;

    private void RaiseDay()
    {
        if (VisibleDay == _raisedDay)
            return;
        _raisedDay = VisibleDay;
        DayChanged?.Invoke();
    }

    // ───────────── キーの操作 ─────────────

    /// <summary>選んでいるもの（最後に押した・矢印で選んだ）。</summary>
    public ArrivalItem? Current => _current;

    /// <param name="ring">枠を出すか（キーボードで選んだときだけ）。</param>
    private void SetCurrent(ArrivalItem? item, bool ring)
    {
        if (_current is { } old && _tiles.TryGetValue(old, out var before))
            before.IsCurrent = false;
        (_current, _ring) = (item, ring);
        if (item is not null && _tiles.TryGetValue(item, out var tile))
            tile.IsCurrent = ring;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        SetCurrent(_current, ring: false);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (!e.Handled && ReferenceEquals(e.OriginalSource, this) // 「あと N件を見る」のボタンの上では、ボタンのキー
            && Keyboard.Modifiers == (key == Key.F10 ? ModifierKeys.Shift : ModifierKeys.None))
            e.Handled = HandleKey(key);
    }

    /// <summary>矢印・Home / End・PageUp / PageDown で選び、Enter で開く、Delete で取りやめる、メニューのキーでメニュー。</summary>
    internal bool HandleKey(Key key)
    {
        EnsureLayout();
        if (_current is { } chosen && key is Key.Enter or Key.Space or Key.Delete or Key.Apps or Key.F10)
        {
            if (key is Key.Enter or Key.Space)
                ItemPressed?.Invoke(chosen);
            else if (key == Key.Delete && ArrivalTile.CanDrop(chosen))
                ItemDropped?.Invoke(chosen);
            else if (key is Key.Apps or Key.F10 && _tiles.TryGetValue(chosen, out var tile))
                MenuRequested?.Invoke(chosen, tile);
            return true;
        }
        if (Neighbor(key) is not { Item: { } item, Line: { } line })
            return false;
        SetCurrent(item, ring: true);
        ShowLine(line);
        return true;
    }

    /// <summary>キーを押したときに選ぶ絵と、その段。</summary>
    private (ArrivalItem? Item, Line? Line) Neighbor(Key key)
    {
        var rows = _lines.Where(l => l.Part == Part.Row).ToList();
        if (rows.Count == 0 || key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown))
            return default;
        var at = _current is { } current ? rows.FindIndex(l => Holds(l, current)) : -1;
        if (at < 0 && key is not (Key.Home or Key.End))
            return Edge(rows.Find(l => l.Top >= _offset) ?? rows[0], last: false); // まだ選んでいない: 見えている最初の絵
        if (key is Key.Home or Key.End)
            return Edge(key == Key.Home ? rows[0] : rows[^1], last: key == Key.End);

        var line = rows[at];
        var index = Enumerable.Range(0, line.Row.Count).First(i => ReferenceEquals(line.Block.Items[line.Row.First + i], _current));
        return key switch
        {
            Key.Left => index > 0 ? (line.Block.Items[line.Row.First + index - 1], line) : at > 0 ? Edge(rows[at - 1], last: true) : (_current, line),
            Key.Right => index + 1 < line.Row.Count ? (line.Block.Items[line.Row.First + index + 1], line) : at + 1 < rows.Count ? Edge(rows[at + 1], last: false) : (_current, line),
            Key.Up => at > 0 ? Nearest(rows[at - 1]) : (_current, line),
            Key.Down => at + 1 < rows.Count ? Nearest(rows[at + 1]) : (_current, line),
            Key.PageUp => Nearest(rows[Page(-1)]),
            _ => Nearest(rows[Page(1)]),
        };

        static (ArrivalItem?, Line?) Edge(Line row, bool last) => (row.Block.Items[row.Row.First + (last ? row.Row.Count - 1 : 0)], row);

        // 横の真ん中がいちばん近い絵
        (ArrivalItem?, Line?) Nearest(Line target)
        {
            if (ReferenceEquals(target, line))
                return (_current, line);
            var (left, width) = ArrivalRows.Place(line.Block.Shapes, line.Row, _layoutWidth)[index];
            var places = ArrivalRows.Place(target.Block.Shapes, target.Row, _layoutWidth);
            var nearest = Enumerable.Range(0, places.Length).MinBy(i => Math.Abs(places[i].Left + places[i].Width / 2 - left - width / 2));
            return (target.Block.Items[target.Row.First + nearest], target);
        }

        // 1 画面ぶん離れた段
        int Page(int by)
        {
            var row = at;
            while (row + by >= 0 && row + by < rows.Count && Math.Abs(rows[row].Top - line.Top) < _viewport.Height * 0.8)
                row += by;
            return row;
        }
    }

    /// <summary>その段が見えるところまで、いちばん少なく動かす。日の最初の段なら、見出しも見せる。</summary>
    private void ShowLine(Line line)
    {
        var top = line.Row.First == 0 ? line.Block.Top : line.Top - 4;
        if (top < _offset)
            SetVerticalOffset(top);
        else if (line.Top + line.Height + 4 > _offset + _viewport.Height)
            SetVerticalOffset(line.Top + line.Height + 4 - _viewport.Height);
    }

    // ───────────── スクロール ─────────────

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
        offset = double.IsNaN(offset) ? 0 : Clamp(Math.Round(offset));
        if (Math.Abs(offset - _offset) < 0.01)
            return;
        _offset = offset;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void SetHorizontalOffset(double offset) { }

    // ほかの一覧と同じ量（MasonryPanel）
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
        if (visual is UIElement element && _places.TryGetValue(element, out var place))
        {
            if (place.Top < _offset)
                SetVerticalOffset(place.Top);
            else if (place.Bottom > _offset + _viewport.Height)
                SetVerticalOffset(place.Bottom - _viewport.Height);
        }
        return rectangle;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ArrivalWall owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

        protected override string GetClassNameCore() => nameof(ArrivalWall);

        protected override string GetNameCore() => "届いたもの";
    }
}
