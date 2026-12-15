using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace MediaShelf.App.Collect.Creators;

/// <summary>丸い札 1 枚（名前と件数）。</summary>
internal sealed class Chip : Button
{
    private readonly TextBlock _label = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Run _name = new(), _count = new();

    public Chip(string text, string? count = null, string? glyph = null, Brush? glyphBrush = null, string? glyphAfter = null)
    {
        SetResourceReference(StyleProperty, "PillButton");
        _name.Text = text;
        _label.Inlines.Add(_name);
        if (count is not null)
        {
            _count.SetResourceReference(TextElement.ForegroundProperty, "SubtleTextBrush");
            _count.Text = count;
            _label.Inlines.Add(new Run("\u2002"));
            _label.Inlines.Add(_count);
        }
        if (glyph is null && glyphAfter is null)
        {
            Content = _label;
            return;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (glyph is not null)
            row.Children.Add(Icon(glyph, 13, new Thickness(0, 0, 7, 0), glyphBrush));
        row.Children.Add(_label);
        if (glyphAfter is not null)
            row.Children.Add(Icon(glyphAfter, 10, new Thickness(7, 1, 0, 0), null));
        Content = row;

        static TextBlock Icon(string glyph, double size, Thickness margin, Brush? brush)
        {
            var icon = new TextBlock { Text = glyph, FontSize = size, Margin = margin, VerticalAlignment = VerticalAlignment.Center };
            icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            if (brush is not null)
                icon.Foreground = brush;
            return icon;
        }
    }

    /// <summary>名前（件数を除く）。</summary>
    public string Text => _name.Text;

    public string Count => _count.Text;

    /// <summary>名前と件数を入れ替えて、測り直す（段を測っている途中に呼ぶ）。</summary>
    public void Remeasure(string text, int count)
    {
        var number = count.ToString("N0", System.Globalization.CultureInfo.CurrentCulture);
        if (_name.Text != text || _count.Text != number)
        {
            (_name.Text, _count.Text) = (text, number);
            // 文字を変えただけでは、札は前の大きさのまま（中の文字だけが測り直しの対象になる）ので、札までの部品をすべて測り直させる
            for (DependencyObject? at = _label; at is not null && !ReferenceEquals(at, this); at = VisualTreeHelper.GetParent(at))
                (at as UIElement)?.InvalidateMeasure();
            InvalidateMeasure();
        }
        Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
    }

    public bool IsOn { get => Tag is true; init => Tag = value; }
}

/// <summary>
/// 棚の上の札の段: 決まった札 → 作者のタグ（先頭から、入るだけ）→ 残りのタグのメニュー。右端にボタンを 1 つ。
/// 決まった札だけで幅を使い切るときは折り返し、タグは残りのタグのメニューから選ぶ。
/// </summary>
internal sealed class ChipRow : Panel
{
    /// <summary>残りのタグの札の名前。タグの札が 1 つも出ていないときは短くする（狭い窓で、この札だけが次の行に残らないように）。</summary>
    public const string OtherTags = "ほかのタグ", AllTags = "タグ";

    private const double Gap = 8, LineGap = 8, DividerSpace = 8, ActionSpace = 24;

    private IReadOnlyList<UIElement> _fixed = [];
    private IReadOnlyList<Chip> _tags = [];
    private UIElement? _divider, _action;
    private Chip? _more;
    private int _others;
    private readonly List<(UIElement Child, Point At)> _places = [];

    /// <summary>今見えているタグの札（テスト用）。</summary>
    public IEnumerable<Chip> ShownTags => _tags.Where(t => t.Visibility == Visibility.Visible);

    /// <param name="always">いつも出す札。</param>
    /// <param name="tags">タグの札。選んでいるものは、幅に入らなくても出す。</param>
    /// <param name="others">札を作っていないタグの数。</param>
    /// <param name="more">残りのタグのメニュー（件数には、出していないタグの数を入れる）。</param>
    /// <param name="action">右端のボタン。</param>
    public void Fill(IReadOnlyList<UIElement> always, IReadOnlyList<Chip> tags, int others, Chip? more, UIElement action)
    {
        InternalChildren.Clear();
        (_fixed, _tags, _others, _more, _action) = (always, tags, others, more, action);
        _divider = new Border { Width = 1, Height = 18, Background = (Brush)FindResource("BorderBrush") };
        foreach (var child in always)
            InternalChildren.Add(child);
        InternalChildren.Add(_divider);
        foreach (var tag in tags)
            InternalChildren.Add(tag);
        if (more is not null)
            InternalChildren.Add(more);
        InternalChildren.Add(action);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        _places.Clear();
        foreach (UIElement child in InternalChildren)
        {
            if (!ReferenceEquals(child, _more))
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
        if (_action is null)
            return default;
        var width = double.IsInfinity(availableSize.Width) ? 1600 : availableSize.Width;
        var firstLine = width - _action.DesiredSize.Width - ActionSpace;

        _more?.Remeasure(OtherTags, _tags.Count + _others); // いちばん長いときの幅を空けて、入るタグを決める
        var shown = TagsThatFit(firstLine - WidthOf(_fixed) - (DividerSpace * 2 + 1));
        var rest = _tags.Count - shown.Count + _others;
        var showsMore = _more is not null && rest > 0;
        if (showsMore)
            _more!.Remeasure(shown.Count > 0 ? OtherTags : AllTags, rest);
        foreach (var tag in _tags)
            Set(tag, shown.Contains(tag));
        Set(_divider!, shown.Count > 0 || showsMore);
        if (_more is not null)
            Set(_more, showsMore);

        double x = 0, y = 0, line = 0;
        foreach (var child in _fixed)
            Put(child);
        if (_divider!.Visibility == Visibility.Visible)
        {
            if (x + DividerSpace * 2 + 1 + (shown.Count > 0 ? shown[0] : _more!).DesiredSize.Width <= firstLine || y > 0)
            {
                _places.Add((_divider, new Point(x - Gap + DividerSpace, y + (line - _divider.DesiredSize.Height) / 2)));
                x += DividerSpace * 2 + 1 - Gap;
            }
            else
                Set(_divider, false); // 次の行から始まるなら、仕切りは要らない
        }
        foreach (var tag in shown)
            Put(tag);
        if (showsMore)
            Put(_more!);
        var height = Math.Max(y + line, _action.DesiredSize.Height);
        _places.Add((_action, new Point(width - _action.DesiredSize.Width, Math.Max(0, (Math.Min(line, height) - _action.DesiredSize.Height) / 2))));
        return new Size(width, height);

        void Put(UIElement child)
        {
            var size = child.DesiredSize;
            if (x > 0 && x + size.Width > (y == 0 ? firstLine : width))
                (x, y) = (0, y + line + LineGap);
            _places.Add((child, new Point(x, y)));
            x += size.Width + Gap;
            line = Math.Max(line, size.Height);
        }

        // 見えなくするだけで、場所の計算には響かないもの（Hidden。Collapsed にすると、測り直しが終わらなくなる）
        static void Set(UIElement child, bool isShown) => child.Visibility = isShown ? Visibility.Visible : Visibility.Hidden;
    }

    private static double WidthOf(IEnumerable<UIElement> children) => children.Sum(c => c.DesiredSize.Width + Gap) - Gap;

    /// <summary>その幅に入るタグの札（先頭から。全部入らなければ、残りのタグのメニューの分も空ける）。選んでいる札は、いつも入れる。</summary>
    private List<Chip> TagsThatFit(double width)
    {
        var chosen = _tags.FirstOrDefault(t => t.IsOn);
        if (_tags.Count > 0 && _others == 0 && WidthOf(_tags) <= width)
            return [.. _tags];
        var left = width - (_more is null ? 0 : _more.DesiredSize.Width + Gap) - (chosen is null ? 0 : chosen.DesiredSize.Width + Gap);
        var fit = new List<Chip>();
        foreach (var tag in _tags)
        {
            if (ReferenceEquals(tag, chosen))
            {
                fit.Add(tag);
                chosen = null;
                continue;
            }
            left -= tag.DesiredSize.Width + Gap;
            if (left < -Gap)
                break;
            fit.Add(tag);
        }
        if (chosen is not null)
            fit.Add(chosen);
        return fit;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var placed = new HashSet<UIElement>();
        foreach (var (child, at) in _places)
        {
            child.Arrange(new Rect(at, child.DesiredSize));
            placed.Add(child);
        }
        foreach (UIElement child in InternalChildren)
        {
            if (!placed.Contains(child))
                child.Arrange(default);
        }
        return finalSize;
    }
}
