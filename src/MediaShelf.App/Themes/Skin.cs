using System.Windows.Media;

namespace MediaShelf.App.Themes;

/// <summary>
/// 色の組。強調の色を替え、地の灰色を少しだけその色に寄せる。明るさは標準と同じなので、文字の読みやすさは変わらない。
/// ボタンの位置・大きさには触れない（気分を変えるときは、配置ではなくここを足す）。
/// </summary>
public sealed class Skin
{
    private readonly double _hue;
    private readonly Dictionary<string, (uint Dark, uint Light)> _accents;

    private Skin(string id, string label, double hue, (uint, uint) accent, uint button, uint deep, (uint, uint) accent2)
    {
        (Id, Label, _hue) = (id, label, hue);
        _accents = new()
        {
            ["Accent"] = accent,
            ["AccentButton"] = (button, button),
            ["AccentDeep"] = (deep, deep),
            ["Accent2"] = accent2,
        };
        Sample = Solid(button);
    }

    private Skin() => (Id, Label, _accents, Sample) = ("", "標準", [], Solid(0x0071E3));

    /// <summary>設定に書く名前。標準は空。</summary>
    public string Id { get; }

    public string Label { get; }

    /// <summary>設定の見本の色。</summary>
    public SolidColorBrush Sample { get; }

    public static Skin Standard { get; } = new();

    public static IReadOnlyList<Skin> All { get; } =
    [
        Standard,
        new("sakura", "桜", 340, (0xEE4480, 0xD6336C), 0xC2255C, 0x9C1A48, (0xFF9DBE, 0xA61E4D)),
        new("fuji", "藤", 265, (0x9966FF, 0x7C3AED), 0x7C3AED, 0x5F27C4, (0xC6A9FF, 0x5B21B6)),
        new("umi", "海", 187, (0x148C99, 0x0E7C86), 0x0E7C86, 0x0A5F67, (0x7FD9E2, 0x0A5F67)),
        new("mori", "森", 150, (0x22935A, 0x1E8449), 0x1B7A43, 0x135C32, (0x82DDA8, 0x135C32)),
        new("yuyake", "夕焼け", 22, (0xE85D14, 0xD9480F), 0xC2410C, 0x98340E, (0xFFB38C, 0x98340E)),
    ];

    /// <summary>前に選んだものがなくなっていたら標準。</summary>
    public static Skin Of(string? id) => All.FirstOrDefault(s => s.Id == id) ?? Standard;

    /// <summary>表の色を、この組の色にする。注意・成功・絵の上の札などの、意味のある色は変えない。</summary>
    internal Color Tint(string name, Color color, bool light)
    {
        if (_accents.Count == 0)
            return color;
        if (_accents.TryGetValue(name, out var accent))
            return Rgb(light ? accent.Light : accent.Dark);
        return name switch
        {
            "AccentSoft" => Hue(color, _hue, light ? 0.75 : 0.5),
            "Chrome" or "Panel" or "Surface" or "Surface2" or "Surface3" or "Popup" or "Track" => Hue(color, _hue, light ? 0.35 : 0.14),
            "Bg" when light => Hue(color, _hue, 0.35),
            "VeilTop" or "VeilBottom" => Hue(color, _hue, light ? 0.35 : 0.14),
            _ => color,
        };
    }

    /// <summary>画面のさし色（<see cref="PageAccent"/>）。強調の色を、その画面のアイコンの色みにする。灰色のアイコンならそのまま。</summary>
    internal static Color PageTint(string name, Color color, Color icon, bool light)
    {
        double r = icon.R / 255.0, g = icon.G / 255.0, b = icon.B / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), range = max - min;
        if (range < 0.1)
            return color;
        var hue = (60 * (max == r ? (g - b) / range : max == g ? (b - r) / range + 2 : (r - g) / range + 4) + 360) % 360;
        var saturation = range / (1 - Math.Abs(max + min - 1));
        // 赤いアイコン（集める）は、落ち着いたばら色にする。そのままでは、主のボタンが「消す」のボタンと同じ赤になる
        if (hue is > 340 or < 15)
            (hue, saturation) = (338, 0.55);
        return Hue(color, hue, name == "AccentSoft" ? 0.5 : saturation);
    }

    /// <summary>見た目の明るさ（輝度）を変えずに、色みだけを替える。</summary>
    private static Color Hue(Color color, double hue, double saturation)
    {
        var target = Luminance(color.R, color.G, color.B);
        double low = 0, high = 1;
        for (var i = 0; i < 20; i++)
        {
            var middle = (low + high) / 2;
            var (r, g, b) = FromHsl(hue, middle, saturation);
            if (Luminance(r, g, b) < target)
                low = middle;
            else
                high = middle;
        }
        var made = FromHsl(hue, high, saturation);
        return Color.FromArgb(color.A, made.R, made.G, made.B);
    }

    private static (byte R, byte G, byte B) FromHsl(double hue, double lightness, double saturation)
    {
        var chroma = saturation * Math.Min(lightness, 1 - lightness);
        byte Channel(double n)
        {
            var k = (n + hue / 30) % 12;
            return (byte)Math.Round(255 * (lightness - chroma * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1))));
        }
        return (Channel(0), Channel(8), Channel(4));
    }

    private static double Luminance(byte r, byte g, byte b)
    {
        static double Part(byte v) { var x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Part(r) + 0.7152 * Part(g) + 0.0722 * Part(b);
    }

    private static SolidColorBrush Solid(uint rgb)
    {
        var brush = new SolidColorBrush(Rgb(rgb));
        brush.Freeze(); // どのスレッドの画面からも使う
        return brush;
    }

    private static Color Rgb(uint rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
}
