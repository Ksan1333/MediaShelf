using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>
/// 色ラベル（2026-11-22 ユーザー希望「★評価・色ラベル」）の名前と色。色はダークの地の上でも見分けられ、
/// ラベルの点（文字を載せない）に使う。
/// </summary>
public static class ColorLabelVisuals
{
    public static readonly IReadOnlyList<ColorLabel> All = [ColorLabel.Red, ColorLabel.Orange, ColorLabel.Yellow, ColorLabel.Green, ColorLabel.Blue, ColorLabel.Purple, ColorLabel.Gray];

    public static string NameOf(ColorLabel label) => label switch
    {
        ColorLabel.Red => "赤",
        ColorLabel.Orange => "橙",
        ColorLabel.Yellow => "黄",
        ColorLabel.Green => "緑",
        ColorLabel.Blue => "青",
        ColorLabel.Purple => "紫",
        ColorLabel.Gray => "灰",
        _ => "なし",
    };

    public static Color ColorOf(ColorLabel label) => label switch
    {
        ColorLabel.Red => Color.FromRgb(0xFF, 0x45, 0x3A),
        ColorLabel.Orange => Color.FromRgb(0xFF, 0x9F, 0x0A),
        ColorLabel.Yellow => Color.FromRgb(0xFF, 0xD6, 0x0A),
        ColorLabel.Green => Color.FromRgb(0x30, 0xD1, 0x58),
        ColorLabel.Blue => Color.FromRgb(0x0A, 0x84, 0xFF),
        ColorLabel.Purple => Color.FromRgb(0xBF, 0x5A, 0xF2),
        ColorLabel.Gray => Color.FromRgb(0x98, 0x98, 0x9D),
        _ => Colors.Transparent,
    };

    public static readonly IValueConverter Brush = new BrushConverter();

    private sealed class BrushConverter : IValueConverter
    {
        // 別々のスレッドで描く画面からも使うので、Freeze したブラシを持つ（AgeVisuals と同じ）
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ColorLabel, SolidColorBrush> _cache = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            _cache.GetOrAdd(value is ColorLabel label ? label : ColorLabel.None, label =>
            {
                var brush = new SolidColorBrush(ColorOf(label));
                brush.Freeze();
                return brush;
            });

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
