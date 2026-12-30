using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace MediaShelf.App.Themes;

/// <summary>画面の色。System は Windows の「アプリ モードの選択」に合わせる。</summary>
public enum AppTheme { Dark, Light, System }

/// <summary>背景の画像の見え方。</summary>
public enum PictureStrength { Faint, Medium, Clear }

/// <summary>設定で選んだ見た目（テーマ・色の組・背景の画像）。</summary>
public sealed record Look(AppTheme Theme = AppTheme.Dark, string Skin = "", string? Picture = null, PictureStrength Strength = PictureStrength.Medium);

/// <summary>
/// 画面の色の表。ダークとライトの 2 組に、色の組（<see cref="Skin"/>）を重ねる。色はここだけで定義する。
/// XAML は <c>{DynamicResource 〜Brush}</c> で使い、コードで描く部品は <see cref="Brush"/>・<see cref="Pick"/>・<see cref="Pen"/> を描くたびに呼ぶ
/// （static readonly に覚えない）。<see cref="Apply"/> で、開いている画面もその場で替わる。
/// </summary>
public sealed class Palette : LiveColors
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
        ("WantMark", 0xFF64B5FF, 0xFF0060C0), // 即売会の ○（行きたい）。一覧と地図の丸と同じ青で、さし色では変えない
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
        ("SeekLoaded", 0xFF85858F, 0xFF8A8A96), // シークバーの、読み込めている所（下地の Surface3 と、再生した所の Accent の間）
        ("Hover", 0x18FFFFFF, 0x12000000),
        ("Edge", 0x40FFFFFF, 0x40000000),
        ("Veil", 0xB30A0A0B, 0xD9FFFFFF), // 絵の上に重ねる一覧の地
        ("VeilTop", 0x661C1C1E, 0x66F7F7F9), // ぼかした絵の上のグラデーション
        ("VeilBottom", 0xF01C1C1E, 0xF0F7F7F9),
        // 設定の節の見出し（メディア・表示・キーボード・集める・作る・Windows との連携・データと削除）
        ("Section1", 0xFF7CB8FF, 0xFF1F5FB0),
        ("Section2", 0xFF7FDCC4, 0xFF0B7A62),
        ("Section3", 0xFF9DB8FF, 0xFF3F57B5),
        ("Section4", 0xFFFF9A93, 0xFFB3261E), // サイドバーの「集める」と同じ赤
        ("Section5", 0xFFF2A272, 0xFFB0501B),
        ("Section6", 0xFFC7C7CC, 0xFF515158),
        ("Section7", 0xFF9BD88A, 0xFF3B7A2A),
    ];

    /// <summary>コードで描く部品と、集めるの画面が使う別の名前（右の名前と同じ色）。</summary>
    private static readonly (string Name, string Of)[] Aliases =
    [
        ("ApplicationBackground", "Panel"),
        ("TextFillColorPrimary", "Text"),
        ("TextFillColorSecondary", "SubtleText"),
        ("TextFillColorTertiary", "Muted"),
        ("CardBackgroundFillColorDefault", "Surface"),
        ("CardBackgroundFillColorSecondary", "Surface2"),
        ("CardStrokeColorDefault", "Border"),
        ("ControlFillColorSecondary", "Surface2"),
        ("SubtleFillColorSecondary", "Surface3"),
        ("SystemAccentColorPrimary", "Accent"),
        ("SystemFillColorCritical", "DangerText"),
    ];

    /// <summary>1 つの見た目の、すべての色とブラシ（作ったら変えない。どのスレッドからも使える）。</summary>
    private sealed class Set
    {
        private readonly bool _named;
        public readonly bool IsLight;
        public readonly bool IsStandard;
        public readonly Dictionary<string, Color> Colors = [];
        public readonly Dictionary<string, Brush> Brushes = [];
        public readonly ConcurrentDictionary<(uint, uint), Brush> Picks = new();
        public readonly ConcurrentDictionary<(string, double, bool), Pen> Pens = new();

        /// <param name="named">画面を替えるときに、このブラシを今の色のものへ取り替えてよいか（いつも黒い地の画面のものは替えない）。</param>
        public Set(bool light, Skin skin, ImageSource? picture, PictureStrength strength, bool named)
        {
            (IsLight, IsStandard, _named) = (light, skin == Skin.Standard, named);
            foreach (var (name, dark, lit) in Table)
                Add(name, skin.Tint(name, From(light ? lit : dark), light));
            foreach (var (name, of) in Aliases)
                Add(name, Colors[of]);
            // 窓の地。背景の画像を敷いているときだけ、下の絵が透ける（ほかの面は、文字を読めるように透けない）。本体の面は窓の地に重なるので、その分うすく
            var (chrome, panel) = picture is null ? (1.0, 1.0) : strength switch
            {
                PictureStrength.Faint => (0.86, 0.60),
                PictureStrength.Clear => (0.66, 0.40),
                _ => (0.76, 0.50),
            };
            Add("ShellChrome", Faded(Colors["Chrome"], chrome));
            Add("ShellPanel", Faded(Colors["Panel"], panel));
            Keep("ShellPicture", picture is null ? System.Windows.Media.Brushes.Transparent.Clone()
                : new ImageBrush(picture) { Stretch = Stretch.UniformToFill });
            Keep("Veil2", new LinearGradientBrush(Colors["VeilTop"], Colors["VeilBottom"], 90));
        }

        private void Add(string name, Color color)
        {
            Colors[name] = color;
            Keep(name, new SolidColorBrush(color));
        }

        private void Keep(string name, Brush brush)
        {
            brush.Freeze();
            Brushes[name] = brush;
            if (_named)
                Names.Add(brush, name);
        }

        private static Color Faded(Color c, double alpha) => System.Windows.Media.Color.FromArgb((byte)Math.Round(255 * alpha), c.R, c.G, c.B);
    }

    /// <summary>ブラシ → 表の名前。コードで入れたブラシを、今の色の同じ名前のものに取り替えるのに使う。</summary>
    private static readonly ConditionalWeakTable<Brush, object> Names = [];

    private static readonly Set Dark = new(false, Skin.Standard, null, default, named: false);
    private static Set _now = new(false, Skin.Standard, null, default, named: true);

    [ThreadStatic] private static bool _dark;
    private readonly Set? _fixed;

    /// <summary>ライトの色を使うか。</summary>
    public static bool IsLight => _now.IsLight;

    /// <summary>窓の地。</summary>
    public static Brush Window => Brush("Chrome");

    public Palette()
    {
        if (_dark)
            _fixed = Dark; // いつも黒い地の画面の中。見た目を替えても替わらない
        Start(live: !_dark);
    }

    internal Palette(bool light, Skin? skin = null, ImageSource? picture = null, PictureStrength strength = PictureStrength.Medium)
    {
        _fixed = new Set(light, skin ?? Skin.Standard, picture, strength, named: false);
        Start(live: false);
    }

    protected override ResourceDictionary Make()
    {
        var set = _fixed ?? _now;
        var made = new ResourceDictionary();
        foreach (var (name, color) in set.Colors)
            made[name + "Color"] = color;
        foreach (var (name, brush) in set.Brushes)
            made[name + "Brush"] = brush;
        return made;
    }

    /// <summary>強調の色の名前（<see cref="PageAccent"/> で、画面のアイコンの色みに替える）。</summary>
    private static readonly string[] Accents = ["Accent", "AccentButton", "AccentDeep", "Accent2", "AccentSoft", "SystemAccentColorPrimary"];

    /// <summary>画面のさし色。色の組を選んでいるときは、その色のままにするので空。</summary>
    internal static ResourceDictionary PageColors(Color icon)
    {
        var (set, made) = (_now, new ResourceDictionary());
        foreach (var name in set.IsStandard ? Accents : [])
        {
            var brush = new SolidColorBrush(Skin.PageTint(name, set.Colors[name], icon, set.IsLight));
            brush.Freeze();
            (made[name + "Color"], made[name + "Brush"]) = (brush.Color, brush);
        }
        return made;
    }

    /// <summary>設定で選んだもの。どの窓でも同じ。</summary>
    public static Look Chosen { get; private set; } = new();

    /// <summary>選び直したときに、開いている画面の色を替える処理（App が入れる。テスト・見本の画面では、設定だけが変わる）。</summary>
    public static Action<Look>? Changer { get; set; }

    /// <summary>設定で選び直した。</summary>
    public static void Change(Look look)
    {
        Chosen = look;
        Changer?.Invoke(look);
    }

    /// <summary>「OS に合わせる」で、Windows の色が今の画面と違うか。</summary>
    public static bool IsBehindWindows => Chosen.Theme == AppTheme.System && WindowsIsLight() != IsLight;

    /// <summary>選んだ見た目にする。画像は、読み込みに時間がかかるので先に読んでから渡す。</summary>
    public static void Choose(Look look, ImageSource? picture = null)
    {
        Chosen = look;
        _now = new Set(Resolve(look.Theme), Skin.Of(look.Skin), picture, look.Strength, named: true);
    }

    /// <summary>選んだ見た目にして、開いている窓の色もその場で替える。画面のスレッドで呼ぶ。</summary>
    public static void Apply(Look look, ImageSource? picture, IEnumerable<FrameworkElement> windows)
    {
        Choose(look, picture);
        RefreshAll();
        foreach (var window in windows)
            Repaint(window);
    }

    /// <summary>DynamicResource では届かないもの（コードで入れたブラシ・自分で描く部品・色を作る変換）を、今の色に替える。</summary>
    internal static void Repaint(DependencyObject element)
    {
        var locals = element.GetLocalValueEnumerator();
        List<(DependencyProperty, Brush)>? changes = null;
        while (locals.MoveNext())
        {
            if (locals.Current.Value is Brush old && !locals.Current.Property.ReadOnly && Current(old) is { } now && now != old)
                (changes ??= []).Add((locals.Current.Property, now));
        }
        foreach (var (property, brush) in changes ?? [])
            element.SetValue(property, brush);
        foreach (var property in Painted)
        {
            if (System.Windows.Data.BindingOperations.GetBindingExpression(element, property) is { } binding
                && (binding.ParentBinding.Converter is IPaintConverter || element.GetValue(property) is Brush shown && Current(shown) is { } fresh && fresh != shown))
                binding.UpdateTarget();
        }
        if (element is System.Windows.Controls.TextBlock text)
        {
            foreach (var inline in text.Inlines)
                Repaint(inline);
        }
        else if (element is System.Windows.Documents.Span span)
        {
            foreach (var inline in span.Inlines)
                Repaint(inline);
        }
        if (element is UIElement drawn && element.GetType().Assembly == typeof(Palette).Assembly)
            drawn.InvalidateVisual();
        if (element is IRepaint own)
            own.Repaint();
        if (element is not Visual)
            return;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            Repaint(VisualTreeHelper.GetChild(element, i));
    }

    /// <summary>色を作る変換（<see cref="IPaintConverter"/>）や、色を返すデータを結び付けているプロパティ。</summary>
    private static readonly DependencyProperty[] Painted =
    [
        System.Windows.Controls.Border.BackgroundProperty, System.Windows.Controls.TextBlock.ForegroundProperty, System.Windows.Shapes.Shape.FillProperty,
    ];

    private static Brush? Current(Brush brush) => !Names.TryGetValue(brush, out var name) ? null : name switch
    {
        string named => _now.Brushes[named],
        (uint dark, uint light) => Pick(dark, light),
        _ => null,
    };

    private static bool Resolve(AppTheme theme) => theme == AppTheme.Light || theme == AppTheme.System && WindowsIsLight();

    /// <summary>コードで描く部品の色（名前は表のもの）。</summary>
    public static Color Color(string name) => _now.Colors.TryGetValue(name, out var color) ? color : throw new ArgumentException("色の表にない名前: " + name);

    public static Brush Brush(string name) => _now.Brushes.TryGetValue(name, out var brush) ? brush : throw new ArgumentException("色の表にない名前: " + name);

    /// <summary>表の色の線。</summary>
    public static Pen Pen(string name, double thickness, bool round = false) => _now.Pens.GetOrAdd((name, thickness, round), static key =>
    {
        var cap = key.Item3 ? PenLineCap.Round : PenLineCap.Flat;
        var pen = new Pen(Brush(key.Item1), key.Item2) { StartLineCap = cap, EndLineCap = cap };
        pen.Freeze();
        return pen;
    });

    /// <summary>表にない、その部品だけの色。</summary>
    public static Brush Pick(uint dark, uint light)
    {
        var set = _now;
        return set.Picks.GetOrAdd((dark, light), key =>
        {
            var brush = new SolidColorBrush(From(set.IsLight ? key.Item2 : key.Item1));
            brush.Freeze();
            Names.Add(brush, key);
            return brush;
        });
    }

    /// <summary>ビューア・動画のように、いつも黒い地の画面の色と部品（Theme.xaml のダーク）。</summary>
    internal static void LoadDark(ResourceDictionary into)
    {
        _dark = true;
        try { into.Source = new Uri("/MediaShelf;component/Themes/Theme.xaml", UriKind.Relative); }
        finally { _dark = false; }
    }

    private static Color From(uint argb) => System.Windows.Media.Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);

    /// <summary>Windows の「アプリ モードの選択」がライトか（読めなければダーク）。</summary>
    private static bool WindowsIsLight()
    {
        try { return Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is 1; }
        catch (Exception e) when (e is System.IO.IOException or System.Security.SecurityException) { return false; }
    }
}

/// <summary>今の色からブラシを作る変換。見た目を替えたとき、結び付けたところを作り直す。</summary>
public interface IPaintConverter : System.Windows.Data.IValueConverter;

/// <summary>絵を先に描いて持っておく部品。見た目を替えたときに描き直す。</summary>
internal interface IRepaint
{
    void Repaint();
}

/// <summary>見た目を替えると、中身を入れ替える資源。</summary>
public abstract class LiveColors : ResourceDictionary
{
    [ThreadStatic] private static List<WeakReference<LiveColors>>? _alive;

    protected abstract ResourceDictionary Make();

    protected void Start(bool live)
    {
        MergedDictionaries.Add(Make());
        if (!live)
            return;
        _alive ??= [];
        if (_alive.Count % 64 == 63)
            _alive.RemoveAll(w => !w.TryGetTarget(out _));
        _alive.Add(new(this));
    }

    /// <summary>このスレッドの画面が使っているものを、すべて今の色にする。</summary>
    internal static void RefreshAll()
    {
        foreach (var weak in _alive?.ToArray() ?? [])
        {
            if (weak.TryGetTarget(out var colors))
                colors.MergedDictionaries[0] = colors.Make();
        }
        _alive?.RemoveAll(w => !w.TryGetTarget(out _));
    }
}

/// <summary>一覧・ツリーの、選んだ行の色（Windows の部品が使う名前で配る）。</summary>
public sealed class RowColors : LiveColors
{
    private string _inactive = "AccentSoft";
    private string? _page;

    public RowColors() => Start(live: true);

    /// <summary>この画面のさし色にする（<see cref="PageAccent"/>。画面の外に置いた、左の目次で使う）。</summary>
    public string? Page
    {
        get => _page;
        set
        {
            _page = value;
            MergedDictionaries[0] = Make();
        }
    }

    /// <summary>ほかの所を押しているときの、選んだ行の地。</summary>
    public string Inactive
    {
        get => _inactive;
        set
        {
            _inactive = value;
            MergedDictionaries[0] = Make();
        }
    }

    protected override ResourceDictionary Make()
    {
        var made = _page is null ? [] : Palette.PageColors(Views.NavTiles.ColorOfScreen(_page));
        Brush Row(string name) => made[name + "Brush"] as Brush ?? Palette.Brush(name);
        made[SystemColors.HighlightBrushKey] = Row("AccentSoft");
        made[SystemColors.InactiveSelectionHighlightBrushKey] = Row(_inactive);
        made[SystemColors.HighlightTextBrushKey] = made[SystemColors.InactiveSelectionHighlightTextBrushKey] = Palette.Brush("Text");
        return made;
    }
}

/// <summary>いつも黒い地の画面（ビューア・動画）が、Theme.xaml の代わりに取り込む。</summary>
public sealed class DarkTheme : ResourceDictionary
{
    public DarkTheme() => Palette.LoadDark(this);
}
