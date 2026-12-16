using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>
/// 右端の日付の列（2026-12-16 ユーザー承認の絵。始めはダウンロードの画面だけで、同じ日に日付の順の一覧すべてに出すようにした）。
/// 日付と、件数の棒。押す・押したまま動かすと、その日へ移る。今見えている日は青い棒と白い字。何もない日は出さない。長いときは、見ている日に合わせて一緒に動く。
/// </summary>
internal sealed class DayRail : FrameworkElement
{
    private const double RowHeight = 27, MonthHeight = 33, TopSpace = 4, DayWidth = 34, LongestBar = 47;

    private static readonly Brush Bar = Themes.Palette.Brush("Track");
    private static readonly Brush Accent = Themes.Palette.Brush("Accent");
    private static readonly Brush Muted = Themes.Palette.Brush("SubtleText");
    private static readonly Brush HoverBrush = Themes.Palette.Brush("Hover");

    /// <summary>1 行（日か、月の見出し）。</summary>
    private readonly record struct Row(RailMark? Mark, string Label, double Top, double Height);

    private readonly List<Row> _rows = [];
    private string? _current;
    private double _offset, _total;
    private int _hover = -1;
    private double _scale = 5;

    /// <summary>まだ大きさが決まっていない・隠れている間に日が替わったので、描くときに位置を決める。</summary>
    private bool _isBehind;

    public DayRail()
    {
        Width = LongestBar + 9 + DayWidth;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
        var plain = new MenuItem { Header = "ふつうのスクロールバーにする" };
        plain.Click += (_, _) => PlainRequested?.Invoke();
        ContextMenu = new ContextMenu { Items = { plain } };
        ContextMenu.SetResourceReference(StyleProperty, "DarkContextMenu");
    }

    /// <summary>押した日。</summary>
    public event Action<RailMark>? Picked;

    /// <summary>右クリックの「ふつうのスクロールバーにする」（戻すのは設定と、表示のメニュー）。</summary>
    public event Action? PlainRequested;

    /// <param name="scaled">件数の棒を、この一覧の件数に合わせて縮めるか（何千件の月が並んでも、違いが見える）。</param>
    public void Show(IReadOnlyList<RailMark> marks, bool scaled = true)
    {
        _rows.Clear();
        double top = TopSpace;
        foreach (var mark in marks)
        {
            foreach (var heading in mark.Headings)
            {
                _rows.Add(new Row(null, heading, top, MonthHeight));
                top += MonthHeight;
            }
            _rows.Add(new Row(mark, mark.Label, top, RowHeight));
            top += RowHeight;
        }
        _total = top + TopSpace;
        _hover = -1;
        _scale = 5;
        if (scaled && marks.Where(m => !m.IsText).Select(m => m.Count).Order().ToList() is { Count: > 0 } counts)
            _scale = Math.Min(5, LongestBar / Math.Sqrt(counts[counts.Count * 9 / 10])); // 飛び抜けて多い日に合わせると、ほかが全部短くなる
        Follow();
        InvalidateVisual();
    }

    /// <summary>今、いちばん上に見えている日（<see cref="RailMark.Key"/>）。</summary>
    public string? Current
    {
        get => _current;
        set
        {
            if (_current == value)
                return;
            _current = value;
            Follow();
            InvalidateVisual();
        }
    }

    /// <summary>今の日が、いつも真ん中あたりに見えるようにする（全部入るときは動かさない）。押して移っている間は、押した所が逃げないように動かさない。</summary>
    private void Follow()
    {
        if (IsMouseCaptured)
            return;
        if (_isBehind = ActualHeight <= 0)
            return; // 高さ 0 のまま決めると、いちばん新しい日が上に隠れる（隠れている間は、前の大きさのままでも 0 になる）
        if (_rows.FindIndex(r => r.Mark is not null && r.Mark.Key == _current) is >= 0 and var at)
            _offset = Math.Clamp(_offset, _rows[at].Top + RowHeight - ActualHeight * 0.7, Math.Max(_rows[at].Top - ActualHeight * 0.3, _rows[at].Top + RowHeight - ActualHeight * 0.7));
        _offset = Math.Clamp(_offset, 0, Math.Max(0, _total - ActualHeight));
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        Follow();
        InvalidateVisual();
    }

    /// <summary>棒の長さ（件数の平方根。何百件の日があっても、ふつうの日の違いが見える）。</summary>
    internal static double BarWidth(int count, double scale = 5) => Math.Clamp(Math.Round(Math.Sqrt(count) * scale), 4, LongestBar);

    protected override void OnRender(DrawingContext dc)
    {
        if (_isBehind)
            Follow();
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // 棒のない所も押せる
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var font = TextElement.GetFontFamily(this);
        for (var i = 0; i < _rows.Count; i++)
        {
            var row = _rows[i];
            var top = Math.Round(row.Top - _offset);
            if (top + row.Height < 0 || top > ActualHeight)
                continue;
            var current = row.Mark is not null && row.Mark.Key == _current;
            var middle = row.Mark is null ? top + 20 : top + (RowHeight - 3) / 2;
            if (row.Mark is { } mark)
            {
                if (i == _hover)
                    dc.DrawRoundedRectangle(HoverBrush, null, new Rect(0, top, ActualWidth, RowHeight - 3), 6, 6);
                var width = BarWidth(mark.Count, _scale);
                if (!mark.IsText)
                    dc.DrawRoundedRectangle(current ? Accent : Bar, null, new Rect(ActualWidth - DayWidth - 9 - width, Math.Round(middle - 3), width, 6), 3, 3);
            }
            var label = new FormattedText(row.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(font, FontStyles.Normal, current || row.Mark is null ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), 13,
                current || i == _hover ? Themes.Palette.Brush("Text") : Muted, dpi);
            dc.DrawText(label, new Point(ActualWidth - label.Width - 2, middle - label.Height / 2));
        }
    }

    private int RowAt(Point at) => _rows.FindIndex(r => r.Mark is not null && at.Y + _offset >= r.Top && at.Y + _offset < r.Top + r.Height);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var row = RowAt(e.GetPosition(this));
        if (row == _hover)
            return;
        _hover = row;
        ToolTip = row >= 0 ? _rows[row].Mark!.Tip : null;
        InvalidateVisual();
        if (IsMouseCaptured && row >= 0)
            Picked?.Invoke(_rows[row].Mark!);
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = -1;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        e.Handled = true;
        CaptureMouse();
        Pick(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
        Follow();
        InvalidateVisual();
    }

    /// <summary>その場所の日へ移る（テストからも呼ぶ）。</summary>
    internal void Pick(Point at)
    {
        if (RowAt(at) is >= 0 and var row)
            Picked?.Invoke(_rows[row].Mark!);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (_total <= ActualHeight)
            return; // 全部見えている
        e.Handled = true;
        _offset = Math.Clamp(_offset - e.Delta / 120.0 * RowHeight * 3, 0, _total - ActualHeight);
        _hover = RowAt(e.GetPosition(this));
        InvalidateVisual();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(DayRail owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Custom;

        protected override string GetLocalizedControlTypeCore() => "日付の列";

        protected override string GetNameCore() => "日付へ移る";
    }
}
