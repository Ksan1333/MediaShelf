using System.Globalization;
using System.Windows.Data;
using System.Windows.Media;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>種類ごとの色・アイコン（Segoe Fluent Icons）。</summary>
public static class KindVisuals
{
    /// <summary>
    /// カードのアイコンの色。v0.60.0 から種類ごとの色をやめ、どの種類も同じ淡い灰色（v1.7.0 で Pocket の灰色に揃えた）。
    /// 種類は札の文字とアイコンで見分ける。種類の決まらない作品だけ濃い灰色。色の札は左の一覧だけ（NavTiles）。
    /// </summary>
    public static Color ColorOf(MediaKind kind) => kind switch
    {
        MediaKind.Mixed => Color.FromRgb(0x8E, 0x8E, 0x93),
        _ => Color.FromRgb(0xC7, 0xC7, 0xCC),
    };

    public static string GlyphOf(MediaKind kind) => kind switch
    {
        MediaKind.Video => "",
        MediaKind.Manga => "",
        MediaKind.Audio => "",
        MediaKind.Game => "",
        MediaKind.Image => "",
        _ => "",
    };

    public static readonly IValueConverter Brush = new KindConverter(kind => Frozen(new SolidColorBrush(ColorOf(kind))));

    /// <summary>サムネイルがないときの背景（種類の色を暗く流したグラデーション）。</summary>
    public static readonly IValueConverter Placeholder = new KindConverter(kind =>
    {
        var color = ColorOf(kind);
        return Frozen(new LinearGradientBrush(
            Color.FromArgb(0x66, color.R, color.G, color.B),
            Themes.Palette.Color("Surface2"),
            new System.Windows.Point(0, 0),
            new System.Windows.Point(1, 1)));
    });

    public static readonly IValueConverter Glyph = new KindConverter(GlyphOf);

    private static T Frozen<T>(T freezable) where T : System.Windows.Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    private sealed class KindConverter(Func<MediaKind, object> convert) : Themes.IPaintConverter
    {
        // NavTiles と同じく、別々のスレッドで描く画面（並列に動く描画のテスト）から同時に足しても壊れないものにする（2026-11-20。値は Freeze 済みのブラシか文字）
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(MediaKind, Color), object> _cache = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            _cache.GetOrAdd((value is MediaKind k ? k : MediaKind.Mixed, Themes.Palette.Color("Surface2")), key => convert(key.Item1));

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
