using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>種類ごとの色・アイコン（Segoe Fluent Icons）。</summary>
public static class KindVisuals
{
    public static Color ColorOf(MediaKind kind) => kind switch
    {
        MediaKind.Video => Color.FromRgb(0xFF, 0x5C, 0x7A),
        MediaKind.Manga => Color.FromRgb(0xFF, 0xB5, 0x47),
        MediaKind.Audio => Color.FromRgb(0x2E, 0xD3, 0xA0),
        MediaKind.Game => Color.FromRgb(0x8B, 0x6C, 0xFF),
        MediaKind.Image or MediaKind.Photo => Color.FromRgb(0x33, 0xC6, 0xFF),
        _ => Color.FromRgb(0x8C, 0x94, 0xA8),
    };

    public static string GlyphOf(MediaKind kind) => kind switch
    {
        MediaKind.Video => "",
        MediaKind.Manga => "",
        MediaKind.Audio => "",
        MediaKind.Game => "",
        MediaKind.Image or MediaKind.Photo => "",
        _ => "",
    };

    public static readonly IValueConverter Brush = new KindConverter(kind => Frozen(new SolidColorBrush(ColorOf(kind))));

    /// <summary>サムネイルがないときの背景（種類の色を暗く流したグラデーション）。</summary>
    public static readonly IValueConverter Placeholder = new KindConverter(kind =>
    {
        var color = ColorOf(kind);
        return Frozen(new LinearGradientBrush(
            Color.FromArgb(0x66, color.R, color.G, color.B),
            Color.FromRgb(0x1F, 0x1C, 0x2A),
            new System.Windows.Point(0, 0),
            new System.Windows.Point(1, 1)));
    });

    public static readonly IValueConverter Glyph = new KindConverter(GlyphOf);

    private static T Frozen<T>(T freezable) where T : System.Windows.Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private sealed class KindConverter(Func<MediaKind, object> convert) : IValueConverter
    {
        private readonly Dictionary<MediaKind, object> _cache = [];

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var kind = value is MediaKind k ? k : MediaKind.Mixed;
            if (!_cache.TryGetValue(kind, out var result))
                _cache[kind] = result = convert(kind);
            return result;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
