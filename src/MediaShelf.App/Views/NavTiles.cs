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

    /// <summary>
    /// 既定の色。サイドバーは見出しごとに 1 つの色にまとめ、項目ごとに少しずつ変える（2026-12-23 ユーザー指定「作るを橙色基調で、集めるを赤色基調、
    /// ツールを紫色で、ライブラリを青基調、イベントを緑色基調、PCの色を白色で。んで色を少しずつ変えてほしい」）。PC の行は、一覧の行の側で白にする。
    /// 上から順に、藍 → 水色 → 緑 → 黄橙 → 赤 → 紫と、虹の順に続くようにする（同日「サイドバーをもっと虹色になるように並べたい」）。
    /// </summary>
    public static Color DefaultColorOfScreen(string? label) => label switch
    {
        "ホーム" => Color.FromRgb(0x0A, 0x84, 0xFF),
        // ライブラリ：青
        "フォルダー" => Color.FromRgb(0x5C, 0x70, 0xF5),
        "メディア別" => Color.FromRgb(0x3F, 0x7E, 0xFF),
        "作者別" => Color.FromRgb(0x2D, 0x96, 0xFF),
        "おすすめ" => Color.FromRgb(0x36, 0xB1, 0xFA),
        "コレクション" => Color.FromRgb(0x56, 0xCC, 0xF2),
        // 作る：橙
        "生成" => Color.FromRgb(0xFA, 0xAC, 0x1E),
        "生成結果" => Color.FromRgb(0xFF, 0xA0, 0x2B),
        "プロンプト" => Color.FromRgb(0xFF, 0x92, 0x33),
        "モデル" => Color.FromRgb(0xFF, 0x83, 0x2C),
        "AIのサイト" => Color.FromRgb(0xFF, 0x6C, 0x1A),
        "GPUの温度" => Color.FromRgb(0xF0, 0x62, 0x1A),
        "生成のコツ" => Color.FromRgb(0xE8, 0xA0, 0x58),
        // 集める：赤
        "サイト" => Color.FromRgb(0xFF, 0x45, 0x3A),
        "新着の整理" => Color.FromRgb(0xFF, 0x6F, 0x7D),
        "ダウンロード" => Color.FromRgb(0xE8, 0x44, 0x5A),
        "要確認" => Color.FromRgb(0xFF, 0x8A, 0x80),
        // イベント：緑
        "即売会" or ViewModels.ShellViewModel.EventNewsLabel => Color.FromRgb(0x2F, 0xC6, 0x5A),
        "撮影会" or "登録した人が出る撮影会" => Color.FromRgb(0x55, 0xCF, 0x58),
        "お役立ち情報" => Color.FromRgb(0x88, 0xDB, 0x58),
        // ツール：紫（お手入れの中の画面も）
        "お手入れ" => Color.FromRgb(0xD5, 0x6F, 0xE3),
        "スマホから見る" => Color.FromRgb(0xC5, 0x68, 0xF0),
        "データの救出" => Color.FromRgb(0xB2, 0x66, 0xFA),
        "記録" => Color.FromRgb(0x9D, 0x6B, 0xFF),
        ViewModels.ShellViewModel.LibrarySetupLabel => Color.FromRgb(0x95, 0x6C, 0xFF), // 2026-12-25
        "バックアップ" => Color.FromRgb(0x8F, 0x7B, 0xFF),
        "重複" => Color.FromRgb(0xA3, 0x74, 0xFF),
        "掃除" => Color.FromRgb(0xB5, 0x7C, 0xF7),
        "ファイルの見張り" => Color.FromRgb(0xC5, 0x83, 0xF0),
        "容量を減らす" => Color.FromRgb(0xD3, 0x8A, 0xE8),
        // ホームのカード
        "新刊" => Color.FromRgb(0xE5, 0x6B, 0x3C), // 2026-12-18
        "作者の新作" => Color.FromRgb(0xD6, 0x4C, 0x8A), // 2026-12-23
        "題名の候補" => Color.FromRgb(0x2F, 0x8F, 0xB3), // 2026-12-19
        ViewModels.ShellViewModel.DlsiteCandidatesLabel => Color.FromRgb(0x2F, 0x9E, 0x8F), // 2026-12-23
        ViewModels.ShellViewModel.AlbumsLabel => Color.FromRgb(0x4B, 0x9A, 0x5F), // 2026-12-23
        "タグの一覧" => Color.FromRgb(0xE5, 0xA0, 0x00),
        "設定" => Color.FromRgb(0x63, 0x63, 0x66),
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

    /// <summary>
    /// 色の順に並べるときの位置（2026-12-25 ユーザー指定「ホーム画面の並びが色で並んでないので色で並ぶようにしてほしい」）。
    /// 左の一覧の見出しと同じ、青 → 緑 → 橙 → 赤 → 紫の順。灰色は最後。
    /// </summary>
    public static double RainbowOrder(object? value)
    {
        var c = ColorOf(value);
        double max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B)), range = max - min;
        if (range < 24)
            return 360;
        var hue = 60 * (max == c.R ? (c.G - c.B) / range : max == c.G ? 2 + (c.B - c.R) / range : 4 + (c.R - c.G) / range);
        return (240 - hue + 720) % 360; // 240 = 青と紫の境（バックアップの青紫は、紫のほうへ入れる）
    }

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
