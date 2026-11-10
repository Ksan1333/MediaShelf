using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>
/// 画面ごとの色の札（v1.7.0。2026-11-09 ユーザー選択「色付きの札」）。MediaShelf Pocket の NavIconTile と同じく、
/// 上が少し明るいグラデーションの地に白いアイコンを置く。Pocket にある画面（ホーム・フォルダー・動画・本・設定など）は同じ色にする。
/// </summary>
public static class NavTiles
{
    private static readonly Color Gray = Color.FromRgb(0x8E, 0x8E, 0x93);

    /// <summary>自分で足したメディアの色（名前を変えても変わらないようアイコンから選ぶ）。</summary>
    private static readonly Color[] CustomMedia =
    [
        Color.FromRgb(0x5E, 0xC8, 0xE5),
        Color.FromRgb(0xE5, 0x6B, 0xC4),
        Color.FromRgb(0x7D, 0x7A, 0xFF),
        Color.FromRgb(0x62, 0xC2, 0x6E),
        Color.FromRgb(0xE0, 0x8A, 0x3C),
        Color.FromRgb(0x4F, 0xB3, 0xA9),
    ];

    /// <summary>左の一覧の名前（メディア以外）の色。</summary>
    public static Color ColorOfScreen(string? label) => label switch
    {
        "ホーム" => Color.FromRgb(0x0A, 0x84, 0xFF),
        "フォルダー" => Color.FromRgb(0xFF, 0x9F, 0x0A),
        "受信箱" => Color.FromRgb(0x5E, 0x5C, 0xE6),
        "バックアップ" => Color.FromRgb(0x32, 0xAD, 0xE6),
        "重複" => Color.FromRgb(0xFF, 0x6B, 0x5F),
        "すべて" => Color.FromRgb(0x00, 0xA8, 0x9F),
        "タグ" => Color.FromRgb(0xE5, 0xA0, 0x00),
        "ガイド" => Color.FromRgb(0x32, 0xAD, 0xE6),
        "設定" => Color.FromRgb(0x63, 0x63, 0x66),
        "要確認" => Color.FromRgb(0xFF, 0x9F, 0x0A),
        "favorites" => Color.FromRgb(0xE5, 0xA0, 0x00),
        _ => Gray,
    };

    /// <summary>メディアの色。基本メディアは名前を変えても同じ色、自分のメディアはアイコンで決まる。</summary>
    public static Color ColorOfMedia(MediaDefinition media) => media.BuiltinKey switch
    {
        BuiltinMedia.Image => Color.FromRgb(0xFF, 0x7A, 0x45),
        BuiltinMedia.Video => Color.FromRgb(0xFF, 0x37, 0x5F),
        BuiltinMedia.Document => Color.FromRgb(0x30, 0xB8, 0x58),
        BuiltinMedia.Audio => Color.FromRgb(0xAF, 0x52, 0xDE),
        BuiltinMedia.Game => Color.FromRgb(0xD6, 0x40, 0x9F),
        _ => CustomMedia[media.Icon.Sum(c => c) % CustomMedia.Length],
    };

    public static Color ColorOf(object? value) => value switch
    {
        NavItem { Media: { } media } => ColorOfMedia(media),
        NavItem nav => ColorOfScreen(nav.Label),
        MediaRow row => ColorOfMedia(row.Media),
        MediaDefinition media => ColorOfMedia(media),
        HomeStat stat => ColorOfScreen(stat.Key),
        string label => ColorOfScreen(label),
        _ => Gray,
    };

    /// <summary>NavItem・MediaRow・MediaDefinition・HomeStat・画面の名前から札の地のブラシを作る。</summary>
    public static readonly IValueConverter Brush = new TileConverter();

    private static LinearGradientBrush Tile(Color color)
    {
        // 上を 18% 白へ寄せる（Pocket の NavIconTile と同じ）
        static byte Lift(byte c) => (byte)(c + (255 - c) * 0.18);
        var brush = new LinearGradientBrush(Color.FromRgb(Lift(color.R), Lift(color.G), Lift(color.B)), color, 90);
        brush.Freeze();
        return brush;
    }

    private sealed class TileConverter : IValueConverter
    {
        private readonly Dictionary<Color, LinearGradientBrush> _cache = [];

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var color = ColorOf(value ?? parameter);
            if (!_cache.TryGetValue(color, out var brush))
                _cache[color] = brush = Tile(color);
            return brush;
        }

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
