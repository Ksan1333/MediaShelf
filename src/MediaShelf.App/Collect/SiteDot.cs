using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Collect;

/// <summary>サイトの丸い印 1 つ（<see cref="SiteMark"/>。ダウンロードの画面の絞り込みの札・取れなかったものの一覧）。</summary>
internal sealed class SiteDot : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(nameof(Source), typeof(string), typeof(SiteDot),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>提供元。</summary>
    public string Source { get => (string)GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    static SiteDot()
    {
        // 作るときに値を入れると、テンプレートの中の指定（VerticalAlignment="Top" など）より強くなってしまう
        IsHitTestVisibleProperty.OverrideMetadata(typeof(SiteDot), new UIPropertyMetadata(false));
        VerticalAlignmentProperty.OverrideMetadata(typeof(SiteDot), new FrameworkPropertyMetadata(VerticalAlignment.Center));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Source is { Length: > 0 } source)
            SiteMark.Draw(dc, source, default, Math.Min(ActualWidth, ActualHeight), VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }
}

/// <summary>進み具合の輪の真ん中の印。</summary>
internal enum RingMark { None, Done, Warning }

/// <summary>進み具合の輪（2026-12-16。ダウンロードの画面の帯）。全部届いたら緑の輪と ✓、取れなかったものだけが残っているときは ⚠。</summary>
internal sealed class ProgressRing : FrameworkElement
{
    private const double Thickness = 4;

    private static readonly Pen Track = Round(Color.FromRgb(0x43, 0x43, 0x49));
    private static readonly Pen Accent = Round(Color.FromRgb(0x0A, 0x84, 0xFF));
    private static readonly Pen Success = Round(Color.FromRgb(0x30, 0xD1, 0x58));
    private static readonly Typeface Icons = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private double value;
    private RingMark mark;

    /// <param name="value">0〜1。</param>
    public void Show(double value, RingMark mark)
    {
        value = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        if (this.value == value && this.mark == mark)
            return;
        (this.value, this.mark) = (value, mark);
        InvalidateVisual();
    }

    private static Pen Round(Color color)
    {
        var pen = new Pen(new SolidColorBrush(color), Thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(ActualWidth, ActualHeight);
        var radius = size / 2 - Thickness;
        if (radius <= 0)
            return;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        dc.DrawEllipse(null, mark == RingMark.Done ? Success : Track, center, radius, radius);
        if (mark == RingMark.None && value >= 1)
            dc.DrawEllipse(null, Accent, center, radius, radius);
        else if (mark == RingMark.None && value > 0)
        {
            var angle = value * 2 * Math.PI;
            var arc = new StreamGeometry();
            using (var path = arc.Open())
            {
                path.BeginFigure(new Point(center.X, center.Y - radius), isFilled: false, isClosed: false);
                path.ArcTo(new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle)), new Size(radius, radius), 0, value > 0.5, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
            }
            arc.Freeze();
            dc.DrawGeometry(null, Accent, arc);
        }
        if (mark == RingMark.None)
            return;
        var glyph = new FormattedText(mark == RingMark.Done ? "" : "", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Icons, size * 0.38,
            mark == RingMark.Done ? Success.Brush : Brushes.Gold, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(glyph, new Point(center.X - glyph.Width / 2, center.Y - glyph.Height / 2));
    }
}
