using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 右端の日付の列（2026-12-16 ユーザー承認の絵）。日付と、件数の棒。押す・押したまま動かすと、その日へ移る。今見えている日は青い棒と白い字。
/// 何も届かなかった日は出さない。長いときは、見ている日に合わせて一緒に動く。
/// </summary>
internal sealed class DayRail : FrameworkElement
{
    private const double RowHeight = 27, MonthHeight = 33, TopSpace = 4, DayWidth = 34, LongestBar = 47;

    private static readonly Brush Bar = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x5A, 0x5A, 0x61)));
    private static readonly Brush Accent = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0x0A, 0x84, 0xFF)));
    private static readonly Brush Muted = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2)));
    private static readonly Brush HoverBrush = SiteMark.Frozen(new SolidColorBrush(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF)));

    /// <summary>1 行（日か、月の見出し）。</summary>
    private readonly record struct Row(ArrivalDay? Day, string Label, double Top, double Height);

    private readonly List<Row> _rows = [];
    private DateOnly? _current;
    private double _offset, _total;
    private int _hover = -1;

    /// <summary>まだ大きさが決まっていない・隠れている間に日が替わったので、描くときに位置を決める。</summary>
    private bool _isBehind;

    public DayRail()
    {
        Width = LongestBar + 9 + DayWidth;
        ClipToBounds = true;
        Cursor = Cursors.Hand;
    }

    /// <summary>押した日。</summary>
    public event Action<ArrivalDay>? Picked;

    public void Show(IReadOnlyList<ArrivalDay> days)
    {
        _rows.Clear();
        double top = TopSpace;
        var month = (DownloadDay.Today.Year, DownloadDay.Today.Month);
        foreach (var day in days)
        {
            // 月が替わったところに「11月」（年も替わったら年から）
            if ((day.Date.Year, day.Date.Month) is var next && next != month)
            {
                _rows.Add(new Row(null, next.Year == month.Year ? $"{next.Month}月" : $"{next.Year}年{next.Month}月", top, MonthHeight));
                top += MonthHeight;
                month = next;
            }
            _rows.Add(new Row(day, day.Short, top, RowHeight));
            top += RowHeight;
        }
        _total = top + TopSpace;
        _hover = -1;
        Follow();
        InvalidateVisual();
    }

    /// <summary>今、壁のいちばん上に見えている日。</summary>
    public DateOnly? Current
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
        if (_rows.FindIndex(r => r.Day is not null && r.Day.Date == _current) is >= 0 and var at)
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
    internal static double BarWidth(int count) => Math.Clamp(Math.Round(Math.Sqrt(count) * 5), 4, LongestBar);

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
            var current = row.Day is not null && row.Day.Date == _current;
            var middle = row.Day is null ? top + 20 : top + (RowHeight - 3) / 2;
            if (row.Day is { } day)
            {
                if (i == _hover)
                    dc.DrawRoundedRectangle(HoverBrush, null, new Rect(0, top, ActualWidth, RowHeight - 3), 6, 6);
                var width = BarWidth(day.Items.Count);
                dc.DrawRoundedRectangle(current ? Accent : Bar, null, new Rect(ActualWidth - DayWidth - 9 - width, Math.Round(middle - 3), width, 6), 3, 3);
            }
            var label = new FormattedText(row.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(font, FontStyles.Normal, current || row.Day is null ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), 13,
                current || i == _hover ? Brushes.White : Muted, dpi);
            dc.DrawText(label, new Point(ActualWidth - label.Width - 2, middle - label.Height / 2));
        }
    }

    private int RowAt(Point at) => _rows.FindIndex(r => r.Day is not null && at.Y + _offset >= r.Top && at.Y + _offset < r.Top + r.Height);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var row = RowAt(e.GetPosition(this));
        if (row == _hover)
            return;
        _hover = row;
        ToolTip = row >= 0 && _rows[row].Day is { } day
            ? $"{day.Date.Month}月{day.Date.Day}日 {day.Date.ToString("dddd", CultureInfo.GetCultureInfo("ja-JP"))}　{day.Items.Count:N0}件" : null;
        InvalidateVisual();
        if (IsMouseCaptured && row >= 0)
            Picked?.Invoke(_rows[row].Day!);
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
            Picked?.Invoke(_rows[row].Day!);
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
