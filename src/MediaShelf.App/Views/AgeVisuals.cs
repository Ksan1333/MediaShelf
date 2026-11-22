using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>
/// カードの右上の年齢区分の札の色（2026-11-22 ユーザー希望「年齢区分をラベルで出してほしい」）。MediaShelf Pocket の年齢区分の色
/// （一般 = 緑・R15 = 橙・R18 = 赤）にそろえ、白い文字が読めるように濃いめの色にする（文字との明るさの比は 5 ほど）。
/// </summary>
public static class AgeVisuals
{
    public static Color ColorOf(AgeRating rating) => rating switch
    {
        AgeRating.R18 => Color.FromRgb(0xD7, 0x00, 0x15),
        AgeRating.R15 => Color.FromRgb(0xB3, 0x5C, 0x00), // 赤（R18）と見分けやすい橙
        AgeRating.General => Color.FromRgb(0x1E, 0x7B, 0x34),
        _ => Color.FromRgb(0x48, 0x48, 0x4A),
    };

    public static readonly IValueConverter Badge = new AgeConverter();

    private sealed class AgeConverter : IValueConverter
    {
        // 別々のスレッドで描く画面（並列に動く描画のテスト）からも使うので、Freeze したブラシを持つ（KindVisuals と同じ）
        private readonly System.Collections.Concurrent.ConcurrentDictionary<AgeRating, SolidColorBrush> _cache = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            _cache.GetOrAdd(value is AgeRating rating ? rating : AgeRating.Unrated, rating =>
            {
                var brush = new SolidColorBrush(ColorOf(rating));
                brush.Freeze();
                return brush;
            });

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
