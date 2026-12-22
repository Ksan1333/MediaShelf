using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>列を決めていないカードを、どの列に置くか。</summary>
public enum ColumnFill
{
    /// <summary>前から同じ数ずつ、左の列から（中身の高さが変わっても、カードがほかの列へ移らない）。</summary>
    Even,

    /// <summary>いちばん短い列へ（高さのまちまちなカードを、すき間なく並べる）。</summary>
    Shortest,

    /// <summary>左から右へ 1 段ずつ。同じ段のカードは高さをそろえる。</summary>
    Rows,
}

/// <summary>
/// 窓が広いときは、カードを何列かに分けて並べる（2026-12-15 ユーザー「画面を最大にすると、重複、スマホから見る、バックアップで画面が横にびよーんと伸びるのが気になる」）。
/// 幅に上限を付けて左に寄せる形は、前に「全画面にするとカードが左端に寄ってる」「左に寄ってるので、全体にしてほしい」と言われてやめている。
/// そこで、1 枚の幅を広げる代わりに列を増やして、画面の全体を使う。狭い窓では 1 列（上から順に積む）。
/// </summary>
public sealed class PageColumns : Panel
{
    public static readonly DependencyProperty MinColumnWidthProperty = Register(nameof(MinColumnWidth), 620.0);
    public static readonly DependencyProperty MaxColumnWidthProperty = Register(nameof(MaxColumnWidth), double.PositiveInfinity);
    public static readonly DependencyProperty MaxColumnsProperty = Register(nameof(MaxColumns), 3);
    public static readonly DependencyProperty GapProperty = Register(nameof(Gap), 12.0);
    public static readonly DependencyProperty RowGapProperty = Register(nameof(RowGap), 12.0);
    public static readonly DependencyProperty FillProperty = Register(nameof(Fill), ColumnFill.Even);
    public static readonly DependencyProperty KeepPlacesProperty = Register(nameof(KeepPlaces), false);
    public static readonly DependencyProperty FitToCountProperty = Register(nameof(FitToCount), false);
    public static readonly DependencyProperty StretchLastProperty = Register(nameof(StretchLast), false);
    public static readonly DependencyProperty NarrowBelowProperty = Register(nameof(NarrowBelow), 0.0);

    /// <summary>置く列（0 がいちばん左、-1 はいちばん右）。列が足りなければ右端の列。決めなければ <see cref="Fill"/> に従う。</summary>
    public static readonly DependencyProperty ColumnProperty = DependencyProperty.RegisterAttached("Column", typeof(int?), typeof(PageColumns),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>またがる列の数（列を決めたカードだけ）。-1 は「全部の列より 1 つ少なく」（1 列のときは 1）。</summary>
    public static readonly DependencyProperty SpanProperty = DependencyProperty.RegisterAttached("Span", typeof(int), typeof(PageColumns),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>2 列以上に分けているか（中の部品が、トリガーで形を変えるのに使う）。</summary>
    public static readonly DependencyProperty IsWideProperty = DependencyProperty.RegisterAttached("IsWide", typeof(bool), typeof(PageColumns),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>1 列の幅が <see cref="NarrowBelow"/> に足りないか（同上）。</summary>
    public static readonly DependencyProperty IsNarrowProperty = DependencyProperty.RegisterAttached("IsNarrow", typeof(bool), typeof(PageColumns),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>その列のいちばん上のカードか（パネルが付ける。上の線を引かない、など）。</summary>
    public static readonly DependencyProperty IsTopProperty = DependencyProperty.RegisterAttached("IsTop", typeof(bool), typeof(PageColumns),
        new FrameworkPropertyMetadata(false));

    /// <summary>1 列に要る幅。これより狭くなるなら、列を減らす。</summary>
    public double MinColumnWidth { get => (double)GetValue(MinColumnWidthProperty); set => SetValue(MinColumnWidthProperty, value); }

    /// <summary>1 列の幅の上限（余った幅は右に空ける）。</summary>
    public double MaxColumnWidth { get => (double)GetValue(MaxColumnWidthProperty); set => SetValue(MaxColumnWidthProperty, value); }

    public int MaxColumns { get => (int)GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }

    /// <summary>列と列の間。</summary>
    public double Gap { get => (double)GetValue(GapProperty); set => SetValue(GapProperty, value); }

    /// <summary>上下のカードの間。</summary>
    public double RowGap { get => (double)GetValue(RowGapProperty); set => SetValue(RowGapProperty, value); }

    public ColumnFill Fill { get => (ColumnFill)GetValue(FillProperty); set => SetValue(FillProperty, value); }

    /// <summary>
    /// <see cref="ColumnFill.Shortest"/> で一度決めた列を、カードが増減するか列の数が変わるまで変えない
    /// （高さが 1px 変わっただけで、うしろのカードが全部ほかの列へ移るため）。
    /// </summary>
    public bool KeepPlaces { get => (bool)GetValue(KeepPlacesProperty); set => SetValue(KeepPlacesProperty, value); }

    private List<UIElement> _keptCards = [];
    private int[] _keptColumns = [];
    private int _keptCount;

    /// <summary>列の数を、中のカードの数までにする（少ないときは 1 枚を広くする）。</summary>
    public bool FitToCount { get => (bool)GetValue(FitToCountProperty); set => SetValue(FitToCountProperty, value); }

    /// <summary>それぞれの列のいちばん下のカードを、いちばん高い列の下端まで伸ばす（並んだカードの下をそろえる）。</summary>
    public bool StretchLast { get => (bool)GetValue(StretchLastProperty); set => SetValue(StretchLastProperty, value); }

    public double NarrowBelow { get => (double)GetValue(NarrowBelowProperty); set => SetValue(NarrowBelowProperty, value); }

    public static int? GetColumn(DependencyObject element) => (int?)element.GetValue(ColumnProperty);
    public static void SetColumn(DependencyObject element, int? value) => element.SetValue(ColumnProperty, value);
    public static int GetSpan(DependencyObject element) => (int)element.GetValue(SpanProperty);
    public static void SetSpan(DependencyObject element, int value) => element.SetValue(SpanProperty, value);
    public static bool GetIsWide(DependencyObject element) => (bool)element.GetValue(IsWideProperty);
    public static void SetIsWide(DependencyObject element, bool value) => element.SetValue(IsWideProperty, value);
    public static bool GetIsNarrow(DependencyObject element) => (bool)element.GetValue(IsNarrowProperty);
    public static void SetIsNarrow(DependencyObject element, bool value) => element.SetValue(IsNarrowProperty, value);

    public static bool GetIsTop(DependencyObject element) => (bool)element.GetValue(IsTopProperty);
    public static void SetIsTop(DependencyObject element, bool value) => element.SetValue(IsTopProperty, value);

    private static DependencyProperty Register<T>(string name, T value) => DependencyProperty.Register(name, typeof(T), typeof(PageColumns),
        new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsMeasure));

    /// <summary>その幅で分ける列の数と、1 列の幅。</summary>
    public static (int Count, double Width) Columns(double width, double min, double max, double gap, int maxColumns)
    {
        var count = Math.Clamp((int)Math.Floor((width + gap) / (min + gap)), 1, Math.Max(1, maxColumns));
        return (count, Math.Min(max, Math.Max(0, (width - gap * (count - 1)) / count)));
    }

    private (int Count, double Width) Columns(double width)
    {
        var most = FitToCount ? Math.Min(MaxColumns, InternalChildren.Cast<UIElement>().Count(c => c.Visibility != Visibility.Collapsed)) : MaxColumns;
        return Columns(width, MinColumnWidth, MaxColumnWidth, Gap, most);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? MinColumnWidth : availableSize.Width;
        var (count, column) = Columns(width);
        // 中の部品が形を変えるので、測る前に知らせる
        SetIsWide(this, count > 1);
        SetIsNarrow(this, column < NarrowBelow);
        return new Size(width, Place(count, column, measure: true, (_, _) => { }));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (count, column) = Columns(finalSize.Width);
        Place(count, column, measure: false, (child, rect) => child.Arrange(rect));
        return finalSize;
    }

    /// <summary>1 枚ずつ置く場所を決める（measure なら、決める前に幅を渡して測る）。返すのは全体の高さ。</summary>
    private double Place(int count, double column, bool measure, Action<UIElement, Rect> put)
    {
        var children = InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed).ToList();
        var freeCards = children.Where(c => GetColumn(c) is null).ToList();
        var free = freeCards.Count;
        var keeps = KeepPlaces && Fill == ColumnFill.Shortest;
        var kept = keeps && _keptCount == count && _keptCards.SequenceEqual(freeCards) ? _keptColumns : null;
        var chosen = new int[free];
        var bottoms = new double[count]; // それぞれの列の、次に置く高さ
        var last = new int[count];
        Array.Fill(last, -1);
        var placed = new List<(UIElement Child, Rect Rect, int Column, int Span)>();

        void Add(UIElement child, int at, int span, double top, double height)
        {
            placed.Add((child, new Rect(at * (column + Gap), top, Width(span), height), at, span));
            for (var c = at; c < at + span; c++)
            {
                bottoms[c] = top + height + RowGap;
                last[c] = placed.Count - 1;
            }
        }
        double Width(int span) => column * span + Gap * (span - 1);
        double Height(UIElement child, int span, double top)
        {
            if (measure)
            {
                SetIsTop(child, top == 0);
                child.Measure(new Size(Width(span), double.PositiveInfinity));
            }
            return child.DesiredSize.Height;
        }

        var index = 0;
        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (GetColumn(child) is { } wanted)
            {
                var at = wanted < 0 ? count - 1 : Math.Min(wanted, count - 1);
                var span = Math.Clamp(GetSpan(child) < 0 ? count - 1 : GetSpan(child), 1, count - at);
                var top = Enumerable.Range(at, span).Max(c => bottoms[c]);
                Add(child, at, span, top, Height(child, span, top));
            }
            else if (Fill == ColumnFill.Rows)
            {
                // この段に入る分をまとめて測り、いちばん高いものにそろえる
                var row = children.Skip(i).TakeWhile(c => GetColumn(c) is null).Take(count).ToList();
                var top = bottoms.Max();
                var height = row.Max(c => Height(c, 1, top));
                for (var c = 0; c < row.Count; c++)
                    Add(row[c], c, 1, top, height);
                i += row.Count - 1;
            }
            else
            {
                var at = chosen[index] = kept?[index] ?? (Fill == ColumnFill.Even ? index * count / free : Array.IndexOf(bottoms, bottoms.Min()));
                Add(child, at, 1, bottoms[at], Height(child, 1, bottoms[at]));
                index++;
            }
        }

        if (keeps && measure && kept is null)
            (_keptCards, _keptColumns, _keptCount) = (freeCards, chosen, count);

        var total = placed.Count == 0 ? 0 : bottoms.Max() - RowGap;
        for (var i = 0; i < placed.Count; i++)
        {
            var (child, rect, at, span) = placed[i];
            if (StretchLast && Enumerable.Range(at, span).All(c => last[c] == i))
                rect.Height = Math.Max(rect.Height, total - rect.Top);
            put(child, rect);
        }
        return total;
    }
}
