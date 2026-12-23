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

    /// <summary>
    /// 設定で選べる色（v1.12.0。2026-11-10 ユーザー希望「ライブラリのアイコンの色は設定で選べるようにして」）。名前は画面に出す。
    /// </summary>
    public static IReadOnlyList<(string Name, Color Color)> Palette { get; } =
    [
        ("青", Color.FromRgb(0x0A, 0x84, 0xFF)),
        ("水色", Color.FromRgb(0x5E, 0xC8, 0xE5)),
        ("青緑", Color.FromRgb(0x00, 0xA8, 0x9F)),
        ("緑", Color.FromRgb(0x30, 0xB8, 0x58)),
        ("黄緑", Color.FromRgb(0x8E, 0xC6, 0x3F)),
        ("黄", Color.FromRgb(0xE5, 0xA0, 0x00)),
        ("橙", Color.FromRgb(0xFF, 0x7A, 0x45)),
        ("赤", Color.FromRgb(0xFF, 0x37, 0x5F)),
        ("桃", Color.FromRgb(0xE5, 0x6B, 0xC4)),
        ("紫", Color.FromRgb(0xAF, 0x52, 0xDE)),
        ("藍", Color.FromRgb(0x5E, 0x5C, 0xE6)),
        ("灰", Color.FromRgb(0x8E, 0x8E, 0x93)),
    ];

    /// <summary>設定で選んだ色（キーはメディアの ID か「すべて」）。ないものは既定の色。</summary>
    public static Dictionary<string, Color> Chosen { get; } = [];

    /// <summary>「#RRGGBB」を色にする（読めなければ null）。</summary>
    public static Color? Parse(string? hex)
    {
        if (hex is not { Length: 7 } || hex[0] != '#' || !uint.TryParse(hex.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v))
            return null;
        return Color.FromRgb((byte)(v >> 16), (byte)(v >> 8), (byte)v);
    }

    public static string ToHex(Color color) => $"#{color.R:X2}{color.G:X2}{color.B:X2}";

    /// <summary>左の一覧の名前（メディア以外）の色。</summary>
    public static Color ColorOfScreen(string? label) =>
        label is not null && Chosen.TryGetValue(label, out var chosen) ? chosen : DefaultColorOfScreen(label);

    public static Color DefaultColorOfScreen(string? label) => label switch
    {
        "ホーム" => Color.FromRgb(0x0A, 0x84, 0xFF),
        "フォルダー" => Color.FromRgb(0xFF, 0x9F, 0x0A),
        "新着の整理" => Color.FromRgb(0x5E, 0x5C, 0xE6),
        "バックアップ" => Color.FromRgb(0x32, 0xAD, 0xE6),
        "サイト" => Color.FromRgb(0x30, 0xB0, 0xC7),
        "ダウンロード" => Color.FromRgb(0x30, 0xD1, 0x58),
        "重複" => Color.FromRgb(0xFF, 0x6B, 0x5F),
        "お手入れ" => Color.FromRgb(0x2F, 0xA8, 0xC4),
        "掃除" => Color.FromRgb(0x4C, 0xB0, 0x6A),
        "容量を減らす" => Color.FromRgb(0xE0, 0x8A, 0x2E), // 2026-12-20
        "ファイルの見張り" => Color.FromRgb(0xAF, 0x52, 0xDE), // 2026-12-20
        "記録" => Color.FromRgb(0x34, 0xA8, 0x85), // 2026-12-20
        "おすすめ" => Color.FromRgb(0xE5, 0x6B, 0xC4), // 2026-12-20
        "コレクション" => Color.FromRgb(0x8E, 0xC6, 0x3F), // 2026-12-20
        "生成" => Color.FromRgb(0xD9, 0x62, 0x2B),
        "生成結果" => Color.FromRgb(0x3E, 0x8F, 0x82),
        "プロンプト" => Color.FromRgb(0xB0, 0x5A, 0x28),
        "モデル" => Color.FromRgb(0x9A, 0x64, 0x40),
        "GPUの温度" => Color.FromRgb(0xC2, 0x4B, 0x2F),
        "生成のコツ" => Color.FromRgb(0x6B, 0x7F, 0x3A),
        "新刊" => Color.FromRgb(0xE5, 0x6B, 0x3C), // 2026-12-18: ホームの新刊のカード
        "作者の新作" => Color.FromRgb(0xD6, 0x4C, 0x8A), // 2026-12-23: ホームの作者の新作のカード
        "題名の候補" => Color.FromRgb(0x2F, 0x8F, 0xB3), // 2026-12-19: ホームの、漫画の題名を選ぶカード
        "スマホから見る" => Color.FromRgb(0xBF, 0x5A, 0xF2),
        "コミケモード" => Color.FromRgb(0xE5, 0x6B, 0xC4),
        "データの救出" => Color.FromRgb(0xE0, 0x7A, 0x3F),
        "メディア別" => Color.FromRgb(0x00, 0xA8, 0x9F),
        "タグの一覧" => Color.FromRgb(0xE5, 0xA0, 0x00),
        "作者別" => Color.FromRgb(0x34, 0xC7, 0x59),
        "設定" => Color.FromRgb(0x63, 0x63, 0x66),
        "要確認" => Color.FromRgb(0xFF, 0x9F, 0x0A),
        _ => Gray,
    };

    /// <summary>メディアの色。基本メディアは名前を変えても同じ色、自分のメディアはアイコンで決まる。</summary>
    public static Color ColorOfMedia(MediaDefinition media) =>
        Chosen.TryGetValue(media.Id, out var chosen) ? chosen : DefaultColorOfMedia(media);

    public static Color DefaultColorOfMedia(MediaDefinition media) => media.BuiltinKey switch
    {
        BuiltinMedia.Image => Color.FromRgb(0xFF, 0x7A, 0x45),
        BuiltinMedia.Video => Color.FromRgb(0xFF, 0x37, 0x5F),
        BuiltinMedia.Document => Color.FromRgb(0x30, 0xB8, 0x58),
        BuiltinMedia.Audio => Color.FromRgb(0xAF, 0x52, 0xDE),
        BuiltinMedia.Game => Color.FromRgb(0xD6, 0x40, 0x9F),
        BuiltinMedia.Fan => Color.FromRgb(0xFF, 0x9F, 0x0A),
        _ => CustomMedia[media.Icon.Sum(c => c) % CustomMedia.Length],
    };

    public static Color ColorOf(object? value) => value switch
    {
        NavItem { Media: { } media } => ColorOfMedia(media),
        NavItem nav => ColorOfScreen(nav.Label),
        MediaRow row => ColorOfMedia(row.Media),
        MediaDefinition media => ColorOfMedia(media),
        string label => ColorOfScreen(label),
        _ => Gray,
    };

    /// <summary>NavItem・MediaRow・MediaDefinition・画面の名前から札の地のブラシを作る。</summary>
    public static readonly IValueConverter Brush = new TileConverter();

    private static LinearGradientBrush Tile(Color color)
    {
        // 上を 18% 白へ寄せる（Pocket の NavIconTile と同じ）
        static byte Lift(byte c) => (byte)(c + (255 - c) * 0.18);
        // ライトでは、明るい地の上の線の絵としても読めるように、少し濃くする
        if (Themes.Palette.IsLight)
        {
            static byte Deep(byte c) => (byte)(c * 0.78);
            var deep = Color.FromRgb(Deep(color.R), Deep(color.G), Deep(color.B));
            return new LinearGradientBrush(deep, deep, 90);
        }
        var brush = new LinearGradientBrush(Color.FromRgb(Lift(color.R), Lift(color.G), Lift(color.B)), color, 90);
        brush.Freeze();
        return brush;
    }

    private sealed class TileConverter : Themes.IPaintConverter
    {
        // 1 つの変換器を、別々のスレッドで描く画面（並列に動く描画のテスト）からも使うので、同時に足しても壊れないものにする
        // （2026-11-20: Dictionary だと同時に足したときに壊れ、そのあとの描画がすべて失敗していた。ブラシは Freeze 済みなのでどのスレッドでも使える）
        private readonly System.Collections.Concurrent.ConcurrentDictionary<(Color, bool), LinearGradientBrush> _cache = new();

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            _cache.GetOrAdd((ColorOf(value ?? parameter), Themes.Palette.IsLight), static key => Tile(key.Item1));

        public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
