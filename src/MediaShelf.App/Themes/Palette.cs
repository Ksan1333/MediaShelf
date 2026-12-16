using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace MediaShelf.App.Themes;

/// <summary>画面の色（2026-12-16。Kiln の統合の段階 5）。System は Windows の「アプリ モードの選択」に合わせる。</summary>
public enum AppTheme { Dark, Light, System }

/// <summary>
/// 画面の色の表。ダークとライトの 2 組があり、どちらを使うかは起動のときに 1 回だけ決める（色は StaticResource で配るので、開いたままでは変えない）。
/// 色はここだけで定義する。Theme.xaml と CollectTheme.xaml が取り込み、コードで描く部品は <see cref="Pick"/> で選ぶ。
/// ダークの値は MediaShelf Pocket のダークと同じ（2026-11-09 ユーザー希望）で、2026-12-15 に面を 1 段ずつ明るくした。
/// </summary>
public sealed class Palette : ResourceDictionary
{
    /// <summary>名前・ダーク・ライト。名前に「Brush」を付けたブラシと、「Color」を付けた色を作る。</summary>
    private static readonly (string Name, uint Dark, uint Light)[] Table =
    [
        ("Bg", 0xFF000000, 0xFFECECF0), // いちばん奥の地（プレビューの枠・一覧の中の欄）
        ("Chrome", 0xFF18181A, 0xFFEFEFF3), // 窓の地（最上段とサイドバー）
        ("Panel", 0xFF202022, 0xFFFAFAFB), // その上の本体の面（2026-12-15）
        ("Surface", 0xFF2A2A2D, 0xFFFFFFFF),
        ("Surface2", 0xFF343438, 0xFFDFDFE6),
        ("Surface3", 0xFF434349, 0xFFCDCDD6),
        ("Popup", 0xFF343438, 0xFFFFFFFF), // メニューの地
        ("Border", 0x2EFFFFFF, 0x2E000000),
        ("Text", 0xFFFFFFFF, 0xFF1C1C1E),
        ("SoftText", 0xFFECECF0, 0xFF2A2A2E), // 絵の下の名前など、白より少し静かな文字
        ("SubtleText", 0xFFAEAEB2, 0xFF515158), // 設定など、地の上で読ませる説明文（v0.48.0）
        ("Muted", 0xFF9E9EA4, 0xFF5E5E66),
        ("Accent", 0xFF0A84FF, 0xFF0071E3),
        ("AccentButton", 0xFF0071E3, 0xFF0071E3), // 白い文字を載せる帯のボタン
        ("AccentDeep", 0xFF0060C0, 0xFF0060C0),
        ("Accent2", 0xFF64B5FF, 0xFF0060C0), // 強調の文字・リンク・選んだ枠
        ("AccentSoft", 0xFF18334E, 0xFFD3E6FB), // 選んだ行の地
        ("Usage", 0xFFFF8A3D, 0xFFE86A17), // ドライブの使用量の棒
        ("Warning", 0xFFFFD60A, 0xFF855300), // 注意の文字・印
        ("WarningFill", 0xFFFFD60A, 0xFFF7BE00), // 黒い文字を載せる注意の札
        ("WarningSoft", 0xFF3A3000, 0xFFFFF1C2),
        ("Danger", 0xFFFF453A, 0xFFD92D20),
        ("DangerText", 0xFFFF6F66, 0xFFB42318), // 赤い文字（2026-12-15。塗りとアイコンは Danger）
        ("Pause", 0xFFFF9F0A, 0xFF9E4B00), // 温度のグラフの「一時停止」
        ("Success", 0xFF30D158, 0xFF157A35),
        ("SuccessFill", 0xFF30D158, 0xFF30D158), // 黒い文字を載せる緑の札
        ("Accent2Fill", 0xFF64B5FF, 0xFF64B5FF), // 黒い文字を載せる水色の札
        ("Favorite", 0xFFFFD60A, 0xFFC98700),
        ("Folder", 0xFFFF9F0A, 0xFFE08600), // フォルダーのアイコン（Pocket の札と同じ色）
        ("Badge", 0x8C000000, 0x8C000000), // サムネイルの上の札の地（絵の上なので、どちらも同じ）
        ("BadgeStar", 0xFFFFD60A, 0xFFFFD60A), // その札に書く★（2026-12-16。ライトの濃い金色では読めなかった）
        ("Track", 0xFF5A5A61, 0xFFB4B4BE), // 切り替えスイッチ・日付の列の、切のときの地
        ("Hover", 0x18FFFFFF, 0x12000000),
        ("Edge", 0x40FFFFFF, 0x40000000),
        ("Veil", 0xB30A0A0B, 0xD9FFFFFF), // 絵の上に重ねる一覧の地
        ("VeilTop", 0x661C1C1E, 0x66F7F7F9), // ぼかした絵の上のグラデーション
        ("VeilBottom", 0xF01C1C1E, 0xF0F7F7F9),
        // 設定の節の見出し（メディア・表示・キーボード・集める・作る・Windows との連携・データと削除）
        ("Section1", 0xFF7CB8FF, 0xFF1F5FB0),
        ("Section2", 0xFF7FDCC4, 0xFF0B7A62),
        ("Section3", 0xFF9DB8FF, 0xFF3F57B5),
        ("Section4", 0xFF7FD3E8, 0xFF0E7490),
        ("Section5", 0xFFF2A272, 0xFFB0501B),
        ("Section6", 0xFFC7C7CC, 0xFF515158),
        ("Section7", 0xFF9BD88A, 0xFF3B7A2A),
    ];

    /// <summary>ライトの色を使うか。</summary>
    public static bool IsLight { get; private set; }

    [ThreadStatic] private static bool _dark;

    /// <summary>窓の地。</summary>
    public static Brush Window => Brush("Chrome");

    public Palette() : this(IsLight && !_dark) { }

    internal Palette(bool light)
    {
        foreach (var (name, dark, lit) in Table)
        {
            var color = From(light ? lit : dark);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            this[name + "Color"] = color;
            this[name + "Brush"] = brush;
        }
    }

    /// <summary>設定で選んだもの。どの窓でも同じで、画面に効くのは次の起動から。</summary>
    public static AppTheme Chosen { get; set; }

    /// <summary>今の画面の色と、選んだものの色が違うか（次の起動で替わる）。</summary>
    public static bool ChangesOnRestart => Resolve(Chosen) != IsLight;

    /// <summary>起動のとき、画面を作る前に 1 回だけ決める。</summary>
    public static void Choose(AppTheme theme) => IsLight = Resolve(Chosen = theme);

    private static bool Resolve(AppTheme theme) => theme == AppTheme.Light || theme == AppTheme.System && WindowsIsLight();

    /// <summary>コードで描く部品の色（名前は表のもの）。</summary>
    public static Color Color(string name)
    {
        foreach (var row in Table)
        {
            if (row.Name == name)
                return From(IsLight ? row.Light : row.Dark);
        }
        throw new ArgumentException("色の表にない名前: " + name);
    }

    public static Brush Brush(string name) => Frozen(Color(name));

    /// <summary>表にない、その部品だけの色。</summary>
    public static Brush Pick(uint dark, uint light) => Frozen(From(IsLight ? light : dark));

    /// <summary>ビューア・動画のように、いつも黒い地の画面の色と部品（Theme.xaml のダーク）。</summary>
    internal static void LoadDark(ResourceDictionary into)
    {
        _dark = true;
        try { into.Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative); }
        finally { _dark = false; }
    }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static Color From(uint argb) => System.Windows.Media.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>Windows の「アプリ モードの選択」がライトか（読めなければダーク）。</summary>
    private static bool WindowsIsLight()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is 1; }
        catch (Exception e) when (e is System.IO.IOException or System.Security.SecurityException) { return false; }
    }
}

/// <summary>いつも黒い地の画面（ビューア・動画）が、Theme.xaml の代わりに取り込む。</summary>
public sealed class DarkTheme : ResourceDictionary
{
    public DarkTheme() => Palette.LoadDark(this);
}
