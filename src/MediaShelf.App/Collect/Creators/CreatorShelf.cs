using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Services;

namespace MediaShelf.App.Collect.Creators;

/// <summary>棚のひとまとまり: 見出し（なければ空）と、同じ形のカードで並べる人。</summary>
/// <param name="Action">見出しの右のボタン。</param>
/// <param name="IsClosed">畳んである（見出しと人数だけを出す）。</param>
internal sealed record ShelfSection(string Title, CardShape Shape, IReadOnlyList<ArtistRow> Rows, ShelfAction Action = ShelfAction.None, bool IsClosed = false);

/// <summary>見出しの右のボタンで行うこと。</summary>
internal enum ShelfAction { None, ShowNext, Open, Close }

/// <summary>
/// 作者の棚（2026-12-16 ユーザー承認の絵）。作品の絵の入ったカードを、幅いっぱいに同じ大きさで並べる。手元に作品がない人は、低いカードにして下に並べる。
/// 全体の置き場所を先に計算し、見えている行と前後の少しだけを作る（何百人いても、開くのとスクロールが重くならない）。
/// </summary>
internal sealed class CreatorShelf : Panel, IScrollInfo
{
    private const double Gap = 16, SlimGap = 10, HeaderHeight = 26, HeaderSpace = 14, SectionSpace = 12, BottomSpace = 24;

    /// <summary>1 行（見出しか、カードの段）。</summary>
    private sealed record Line(ShelfSection Section, int First, int Count, double Top, double Height);

    private IReadOnlyList<ShelfSection> _sections = [];
    private readonly List<Line> _lines = [];
    private readonly Dictionary<ArtistRow, CreatorTile> _tiles = [];
    private readonly Stack<CreatorTile> _spare = new();
    private readonly Dictionary<ShelfSection, FrameworkElement> _headers = [];
    private readonly Dictionary<UIElement, Rect> _places = [];
    private bool _dirty = true, _toTop, _ring;
    private double _offset, _total, _layoutWidth = -1, _target = 200;
    private int _columns = 1;
    private double _cardWidth;
    private Size _viewport;
    private ArtistRow? _current;

    public CreatorShelf()
    {
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.Transparent; // カードのない所でもホイールを受ける
    }

    /// <summary>カードを押した（Enter も）。</summary>
    public event Action<ArtistRow>? Opened;

    /// <summary>真ん中のボタンか、Ctrl を押しながら押した。</summary>
    public event Action<ArtistRow>? OpenedInNewTab;

    /// <summary>「登録」を押した（未登録の人のカード）。</summary>
    public event Action<ArtistRow>? RegisterRequested;

    public event Action<ArtistRow, FrameworkElement>? MenuRequested;

    /// <summary>見出しの右のボタンを押した。</summary>
    public event Action<ShelfAction>? SectionPressed;

    /// <summary>カードの幅の目安（窓の幅に合わせて広げる。大・中・小）。</summary>
    public double CardWidth
    {
        get => _target;
        set
        {
            if (_target == value)
                return;
            _target = value;
            Relayout();
        }
    }

    /// <summary>ぼかした絵を、マウスを乗せたら見せるか（設定の「ぼかし」）。</summary>
    public bool RevealOnHover { get; set; }

    /// <summary>今の列の数（テスト用）。</summary>
    public int Columns => _columns;

    /// <summary>今作ってあるカード（テスト・見本の画面）。</summary>
    public IReadOnlyCollection<CreatorTile> Tiles => _tiles.Values;

    /// <summary>並べる人を入れ替える。toTop でなければ、見ていた人を同じ場所に残す。</summary>
    public void Show(IReadOnlyList<ShelfSection> sections, bool toTop)
    {
        _sections = [.. sections.Where(s => s.Rows.Count > 0)];
        _toTop |= toTop;
        // 読み直すと同じ人でも別の行になる。選んでいた人は、新しい行で選び直す
        _current = _current is { } old ? _sections.Where(s => !s.IsClosed).SelectMany(s => s.Rows).FirstOrDefault(r => r.Key == old.Key) : null;
        Relayout();
    }

    /// <summary>いちばん上に見えている段の、始めの人（半分より多く見えている段）。</summary>
    public ArtistRow? TopRow
    {
        get
        {
            EnsureLayout();
            return _lines.Find(l => l.Count > 0 && l.Top + l.Height / 2 > _offset) is { } line ? line.Section.Rows[line.First] : null;
        }
    }

    /// <summary>その人の段を、いちばん上に出す（まとまりの始めなら、見出しから）。</summary>
    public void ScrollToRow(ArtistRow row)
    {
        EnsureLayout();
        var at = _lines.FindIndex(l => Enumerable.Range(l.First, l.Count).Any(i => ReferenceEquals(l.Section.Rows[i], row)));
        if (at >= 0)
            SetVerticalOffset(at > 0 && _lines[at - 1].Count == 0 ? _lines[at - 1].Top : _lines[at].Top);
    }

    public CreatorTile? TileOf(ArtistRow row) => _tiles.GetValueOrDefault(row);

    private void Relayout()
    {
        _dirty = true;
        InvalidateMeasure();
    }

    // ───────────── 置き場所の計算 ─────────────

    private void EnsureLayout()
    {
        var width = Math.Floor(_viewport.Width);
        if (!_dirty && width == _layoutWidth)
            return;
        UiActivity.Mark("CreatorShelf.Layout");
        // 見えている最初のカードを目印にする。いちばん上を見ているときは、上のまま
        var anchor = _toTop || _offset < 1 ? null : _lines.Find(l => l.Count > 0 && l.Top + l.Height > _offset);
        var (key, delta) = anchor is null ? (null, 0.0) : (anchor.Section.Rows[anchor.First].Key, anchor.Top - _offset);
        Place(width);
        (_dirty, _layoutWidth) = (false, width);
        if (_toTop)
            _offset = 0;
        _toTop = false;
        if (key is not null && _lines.Find(l => Enumerable.Range(l.First, l.Count).Any(i => l.Section.Rows[i].Key == key)) is { } line)
            _offset = line.Top - delta;
        _offset = Clamp(_offset);
    }

    private void Place(double width)
    {
        _lines.Clear();
        _columns = Math.Max(1, (int)((width + Gap) / (_target + Gap)));
        _cardWidth = Math.Floor((width - Gap * (_columns - 1)) / _columns);
        double top = 0;
        foreach (var section in _sections)
        {
            if (top > 0)
                top += SectionSpace;
            if (section.Title.Length > 0)
            {
                _lines.Add(new Line(section, 0, 0, top, HeaderHeight));
                top += HeaderHeight + HeaderSpace;
            }
            if (section.IsClosed)
                continue;
            var height = CreatorTile.HeightOf(section.Shape, _cardWidth);
            for (var first = 0; first < section.Rows.Count; first += _columns)
            {
                _lines.Add(new Line(section, first, Math.Min(_columns, section.Rows.Count - first), top, height));
                top += height + (section.Shape == CardShape.Slim ? SlimGap : Gap);
            }
        }
        _total = _lines.Count == 0 ? 0 : _lines[^1].Top + _lines[^1].Height + BottomSpace;
    }

    private double LeftOf(int column) => _columns == 1 ? 0 : Math.Round(column * (_layoutWidth - _cardWidth) / (_columns - 1));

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
        return _viewport;
    }

    /// <summary>見えている行と、上に半画面・下に 1 画面ぶんのカード・見出しを作り、ほかは片付ける。</summary>
    private void Realize()
    {
        _places.Clear();
        var cards = new List<(ArtistRow Row, CardShape Shape, Rect Place)>();
        var sections = new HashSet<ShelfSection>();
        for (var i = FirstNear(_offset - _viewport.Height / 2); i < _lines.Count && _lines[i].Top < _offset + _viewport.Height * 2; i++)
        {
            var line = _lines[i];
            if (line.Count == 0)
            {
                sections.Add(line.Section);
                var header = HeaderFor(line.Section);
                header.Measure(new Size(_layoutWidth, line.Height));
                _places[header] = new Rect(0, line.Top, _layoutWidth, line.Height);
                continue;
            }
            for (var n = 0; n < line.Count; n++)
                cards.Add((line.Section.Rows[line.First + n], line.Section.Shape, new Rect(LeftOf(n), line.Top, _cardWidth, line.Height)));
        }
        var shown = cards.Select(c => c.Row).ToHashSet();
        foreach (var (row, tile) in _tiles.Where(t => !shown.Contains(t.Key)).ToList())
        {
            _tiles.Remove(row);
            tile.Show(null, default);
            InternalChildren.Remove(tile);
            _spare.Push(tile);
        }
        foreach (var gone in _headers.Keys.Where(s => !sections.Contains(s)).ToList())
        {
            InternalChildren.Remove(_headers[gone]);
            _headers.Remove(gone);
        }
        foreach (var (row, shape, place) in cards)
        {
            if (!_tiles.TryGetValue(row, out var tile))
            {
                tile = _spare.Count > 0 ? _spare.Pop() : NewTile();
                _tiles[row] = tile;
                InternalChildren.Add(tile);
            }
            tile.RevealOnHover = RevealOnHover;
            tile.Show(row, shape);
            tile.IsCurrent = _ring && ReferenceEquals(row, _current);
            tile.Measure(place.Size);
            _places[tile] = place;
        }
    }

    private CreatorTile NewTile()
    {
        var tile = new CreatorTile();
        tile.Pressed += (t, newTab) =>
        {
            if (t.Row is not { } row)
                return;
            SetCurrent(row, ring: false);
            (newTab ? OpenedInNewTab : Opened)?.Invoke(row);
        };
        tile.RegisterPressed += t => { if (t.Row is { } row) RegisterRequested?.Invoke(row); };
        tile.MouseRightButtonUp += (_, e) =>
        {
            if (tile.Row is not { } row)
                return;
            e.Handled = true;
            SetCurrent(row, ring: false);
            MenuRequested?.Invoke(row, tile);
        };
        return tile;
    }

    private FrameworkElement HeaderFor(ShelfSection section)
    {
        if (_headers.TryGetValue(section, out var made))
            return made;
        var text = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        text.Inlines.Add(new System.Windows.Documents.Run(section.Title) { FontSize = 15, FontWeight = FontWeights.Bold, Foreground = Themes.Palette.Brush("Text") });
        var count = new System.Windows.Documents.Run($"　{section.Rows.Count:N0}人") { FontSize = 13 };
        count.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "SubtleTextBrush");
        text.Inlines.Add(count);
        var header = section.Action == ShelfAction.None ? (FrameworkElement)text : WithButton(text, section.Action);
        InternalChildren.Add(header);
        return _headers[section] = header;
    }

    private StackPanel WithButton(TextBlock text, ShelfAction action)
    {
        var (label, tip) = action switch
        {
            ShelfAction.ShowNext => ("ほかの人を見る", "しばらく見ていない別の人に入れ替えます（毎日、自動でも入れ替わります）"),
            ShelfAction.Open => ("見る", "畳んである人を、ここに並べます"),
            _ => ("畳む", "人数だけの表示に戻します"),
        };
        var button = new Button { Content = label, ToolTip = tip, FontSize = 13, Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        button.SetResourceReference(StyleProperty, "GhostButton");
        button.Click += (_, _) => SectionPressed?.Invoke(action);
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { text, button } };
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

    // ───────────── 選ぶ・キーの操作 ─────────────

    /// <summary>選んでいる人（最後に押した・矢印で選んだ）。</summary>
    public ArtistRow? Current => _current;

    /// <param name="ring">枠を出すか（キーボードで選んだときだけ）。</param>
    private void SetCurrent(ArtistRow? row, bool ring)
    {
        if (_current is { } old && _tiles.TryGetValue(old, out var before))
            before.IsCurrent = false;
        (_current, _ring) = (row, ring);
        if (row is not null && _tiles.TryGetValue(row, out var tile))
            tile.IsCurrent = ring;
    }

    /// <summary>その人のカードを見える所に出して、枠を付ける（登録したあとなど）。</summary>
    public void Reveal(string key)
    {
        EnsureLayout();
        foreach (var line in _lines)
        {
            for (var i = line.First; i < line.First + line.Count; i++)
            {
                if (line.Section.Rows[i].Key != key)
                    continue;
                SetCurrent(line.Section.Rows[i], ring: true);
                ShowLine(line);
                return;
            }
        }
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
        if (!e.Handled && Keyboard.Modifiers == (key == Key.F10 ? ModifierKeys.Shift : ModifierKeys.None))
            e.Handled = HandleKey(key);
    }

    /// <summary>矢印・Home / End・PageUp / PageDown で選び、Enter で開く、メニューのキーでメニュー。</summary>
    internal bool HandleKey(Key key)
    {
        EnsureLayout();
        if (_current is { } chosen && key is Key.Enter or Key.Space or Key.Apps or Key.F10)
        {
            if (key is Key.Enter or Key.Space)
                Opened?.Invoke(chosen);
            else if (_tiles.TryGetValue(chosen, out var tile))
                MenuRequested?.Invoke(chosen, tile);
            return true;
        }
        if (Neighbor(key) is not { } next)
            return false;
        SetCurrent(next.Line.Section.Rows[next.Line.First + next.Column], ring: true);
        ShowLine(next.Line);
        return true;
    }

    private (Line Line, int Column)? Neighbor(Key key)
    {
        var rows = _lines.FindAll(l => l.Count > 0);
        if (rows.Count == 0 || key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown))
            return null;
        if (key is Key.Home or Key.End)
            return key == Key.Home ? (rows[0], 0) : (rows[^1], rows[^1].Count - 1);
        var at = _current is { } current ? rows.FindIndex(l => Enumerable.Range(l.First, l.Count).Any(i => ReferenceEquals(l.Section.Rows[i], current))) : -1;
        if (at < 0)
            return (rows.Find(l => l.Top >= _offset) ?? rows[0], 0); // まだ選んでいない: 見えている最初の人
        var column = Enumerable.Range(0, rows[at].Count).First(i => ReferenceEquals(rows[at].Section.Rows[rows[at].First + i], _current));
        return key switch
        {
            Key.Left => column > 0 ? (rows[at], column - 1) : at > 0 ? (rows[at - 1], rows[at - 1].Count - 1) : (rows[at], column),
            Key.Right => column + 1 < rows[at].Count ? (rows[at], column + 1) : at + 1 < rows.Count ? (rows[at + 1], 0) : (rows[at], column),
            Key.Up => Same(Math.Max(0, at - 1)),
            Key.Down => Same(Math.Min(rows.Count - 1, at + 1)),
            Key.PageUp => Same(Page(-1)),
            _ => Same(Page(1)),
        };

        (Line, int) Same(int row) => (rows[row], Math.Min(column, rows[row].Count - 1));

        // 1 画面ぶん離れた段
        int Page(int by)
        {
            var row = at;
            while (row + by >= 0 && row + by < rows.Count && Math.Abs(rows[row].Top - rows[at].Top) < _viewport.Height * 0.8)
                row += by;
            return row;
        }
    }

    /// <summary>その段が見えるところまで、いちばん少なく動かす。まとまりの最初の段なら、見出しも見せる。</summary>
    private void ShowLine(Line line)
    {
        var top = line.First == 0 && line.Section.Title.Length > 0 ? line.Top - HeaderSpace - HeaderHeight : line.Top;
        if (line == _lines.Find(l => l.Count > 0))
            top = 0;
        if (top < _offset)
            SetVerticalOffset(top);
        else if (line.Top + line.Height + 8 > _offset + _viewport.Height)
            SetVerticalOffset(line.Top + line.Height + 8 - _viewport.Height);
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

    private sealed class Peer(CreatorShelf owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;

        protected override string GetClassNameCore() => nameof(CreatorShelf);

        protected override string GetNameCore() => "作者";
    }
}
