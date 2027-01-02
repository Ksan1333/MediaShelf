using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>
/// 年齢区分の色（2027-01-02 ユーザー指定「R-18 だったらピンク、R-15 だったら黄色、全年齢だったら緑色」）。カードの右上の札と、メディアのアイコンで使う。
/// 札の文字は、ピンクと緑では白、黄色では黒（どれも文字との明るさの比は 4.8 より大きい）。
/// </summary>
public static class AgeVisuals
{
    public static Color ColorOf(AgeRating rating) => rating switch
    {
        AgeRating.R18 => Color.FromRgb(0xD6, 0x24, 0x6E),
        AgeRating.R15 => Color.FromRgb(0xFF, 0xC4, 0x00),
        AgeRating.General => Color.FromRgb(0x1E, 0x7B, 0x34),
        _ => Color.FromRgb(0x48, 0x48, 0x4A),
    };

    /// <summary>札の文字の色。</summary>
    public static Color TextColorOf(AgeRating rating) => rating == AgeRating.R15 ? Color.FromRgb(0x1C, 0x1C, 0x1E) : Colors.White;

    /// <summary>メディアのアイコンの色（暗い地の線の絵としても読めるように、札より明るくする）。区分の分かる作品がなければ、ライブラリの青。</summary>
    public static Color TileColorOf(AgeRating rating) => rating switch
    {
        AgeRating.R18 => Color.FromRgb(0xFF, 0x4F, 0x9A),
        AgeRating.R15 => Color.FromRgb(0xF5, 0xB8, 0x00),
        AgeRating.General => Color.FromRgb(0x30, 0xB8, 0x58),
        _ => NavTiles.ColorOfScreen(ViewModels.ShellViewModel.MediaHubLabel),
    };

    public static readonly IValueConverter Badge = new AgeConverter(ColorOf);

    public static readonly IValueConverter BadgeText = new AgeConverter(TextColorOf);

    private sealed class AgeConverter(Func<AgeRating, Color> colorOf) : IValueConverter
    {
        // 別々のスレッドで描く画面（並列に動く描画のテスト）からも使うので、Freeze したブラシを持つ（KindVisuals と同じ）
        private readonly System.Collections.Concurrent.ConcurrentDictionary<AgeRating, SolidColorBrush> _cache = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            _cache.GetOrAdd(value is AgeRating rating ? rating : AgeRating.Unrated, rating =>
            {
                var brush = new SolidColorBrush(colorOf(rating));
                brush.Freeze();
                return brush;
            });

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
