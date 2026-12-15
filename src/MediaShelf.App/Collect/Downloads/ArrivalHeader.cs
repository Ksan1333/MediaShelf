using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Media;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>日の見出し（2026-12-16）: 左に「今夜 12月16日 水曜日」、右にサイトごとの件数と合計。</summary>
internal sealed class ArrivalHeader : FrameworkElement
{
    private static readonly Brush Text = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xF0)));
    private static readonly Brush Muted = SiteMark.Frozen(new SolidColorBrush(Color.FromRgb(0xAE, 0xAE, 0xB2)));

    private ArrivalDay? _day;

    public ArrivalDay? Day => _day;

    public void Show(ArrivalDay day)
    {
        if (ReferenceEquals(_day, day))
            return;
        _day = day;
        ToolTip = string.Join("\n", day.Sites.Select(s => $"{Sources.DisplayName(s.Source)}　{s.Count:N0}件"));
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize) => new(0, 0);

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnRender(DrawingContext dc)
    {
        if (_day is not { } day)
            return;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var middle = ActualHeight / 2;
        FormattedText Words(string text, double size, Brush brush, bool bold = false) => new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal), size, brush, dpi);
        void Draw(FormattedText text, double left, double shift = 0) => dc.DrawText(text, new Point(left, middle - text.Height / 2 + shift));

        var title = Words(day.Title, 20, Brushes.White, bold: true);
        var subtitle = Words(day.Subtitle, 14, Muted);
        Draw(title, 0);
        Draw(subtitle, Math.Ceiling(title.Width) + 12, 1);
        var left = Math.Ceiling(title.Width) + 12 + Math.Ceiling(subtitle.Width) + 24;

        var total = Words($"{day.Items.Count:N0}件", 14, Muted);
        var at = ActualWidth - Math.Ceiling(total.Width);
        if (at < left)
            return;
        Draw(total, at, 1);
        // サイトの印と件数（入りきらないときは出さない。件数はツールチップにもある）
        var counts = day.Sites.Select(s => (s.Source, Text: Words(s.Count.ToString("N0", CultureInfo.CurrentCulture), 14, Text))).ToList();
        at -= counts.Sum(c => 20 + 7 + Math.Ceiling(c.Text.Width) + 12) + 6;
        if (at < left)
            return;
        foreach (var (source, count) in counts)
        {
            SiteMark.Draw(dc, source, new Point(at, Math.Round(middle - 10)), 20, dpi);
            Draw(count, at + 27, 1);
            at += 27 + Math.Ceiling(count.Width) + 12;
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ArrivalHeader owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Header;

        protected override string GetNameCore() => owner._day is { } day ? $"{day.Title} {day.Subtitle} {day.Items.Count:N0}件" : "";
    }
}
