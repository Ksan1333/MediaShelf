using System.Collections.Concurrent;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// サイトの丸い印（2026-12-16。届いた絵の左上と、日ごとの件数）。サイトのアイコンがあれば灰色の丸にアイコン、なければサイトの色の丸に頭文字（サイトの画面の帯と同じ）。
/// </summary>
internal static class SiteMark
{
    /// <summary>サイトのアイコン（提供元 → 絵）。集めるの画面が入れる。</summary>
    public static Func<string, ImageSource?> Icon { get; set; } = _ => null;

    private static readonly ConcurrentDictionary<string, Brush> Colors = new();
    private static readonly Brush IconGround = Frozen(new SolidColorBrush(Color.FromRgb(0x43, 0x43, 0x49)));
    private static readonly Pen Edge = FrozenPen(new SolidColorBrush(Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF)), 1);
    private static readonly Typeface Letter = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    private static readonly Typeface Glyphs = new(new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    public static void Draw(DrawingContext dc, string source, Point topLeft, double size, double pixelsPerDip)
    {
        var center = new Point(topLeft.X + size / 2, topLeft.Y + size / 2);
        if (Icon(source) is { } icon)
        {
            dc.DrawEllipse(IconGround, Edge, center, size / 2 - 0.5, size / 2 - 0.5);
            var side = Math.Round(size * 0.6);
            dc.DrawImage(icon, new Rect(Math.Round(center.X - side / 2), Math.Round(center.Y - side / 2), side, side));
            return;
        }
        var isWeb = source == Sources.Web; // 対応していないサイト: 頭文字ではなく地球
        dc.DrawEllipse(isWeb ? IconGround : ColorBrush(DownloadJob.ColorOf(source)), Edge, center, size / 2 - 0.5, size / 2 - 0.5);
        var text = new FormattedText(isWeb ? "\uE774" : CreatorAccounts.SiteName(source)[..1].ToUpperInvariant(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, isWeb ? Glyphs : Letter,
            Math.Round(size * (isWeb ? 0.6 : 0.5)), Brushes.White, pixelsPerDip);
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));
    }

    /// <summary>色（#RRGGBB）の塗り。同じ色は使い回す。</summary>
    internal static Brush ColorBrush(string color) => Colors.GetOrAdd(color, c => Frozen(new SolidColorBrush((Color)ColorConverter.ConvertFromString(c))));

    internal static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }

    internal static Pen FrozenPen(Brush brush, double thickness)
    {
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }
}
