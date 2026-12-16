using System.IO;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.Themes;
using Xunit;

namespace MediaShelf.Tests;

/// <summary>画面の色の表（2026-12-16。ダークとライト）。</summary>
public sealed class PaletteTests
{
    private static double Luminance(Color c)
    {
        static double Part(byte v) { var x = v / 255.0; return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); }
        return 0.2126 * Part(c.R) + 0.7152 * Part(c.G) + 0.0722 * Part(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    /// <summary>どちらの色でも、文字がどの面の上でも読める。ユーザーは 2 度「地と文字が近くて見にくい」と指摘している。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Text_IsReadableOnEverySurface(bool light)
    {
        var palette = new Palette(light);
        Color Of(string name) => (Color)palette[name + "Color"];
        var bad = new List<string>();
        void Check(string text, string ground, double minimum)
        {
            var ratio = Contrast(Of(text), Of(ground));
            if (ratio < minimum)
                bad.Add($"{text} / {ground}: {ratio:F2}");
        }
        foreach (var ground in new[] { "Bg", "Chrome", "Panel", "Surface", "Surface2", "Popup" })
        {
            foreach (var text in new[] { "Text", "SoftText", "SubtleText", "DangerText" })
                Check(text, ground, 4.5);
            foreach (var text in new[] { "Muted", "Accent2", "Warning", "Success", "Pause" })
                Check(text, ground, light ? 4.0 : 3.0);
        }
        foreach (var text in new[] { "Text", "Accent2" })
            Check(text, "AccentSoft", 4.5);
        for (var i = 1; i <= 7; i++)
            Check($"Section{i}", "Panel", 4.5);
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    /// <summary>選んだもの・乗せたものの地が、まわりの地と見分けられる。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChosenRows_StandOutFromTheGround(bool light)
    {
        var palette = new Palette(light);
        foreach (var (chosen, ground) in new[] { ("Surface2", "Chrome"), ("Surface2", "Panel"), ("Surface3", "Surface2"), ("Surface3", "Popup"), ("AccentSoft", "Panel") })
        {
            var ratio = Contrast((Color)palette[chosen + "Color"], (Color)palette[ground + "Color"]);
            Assert.True(ratio >= 1.12, $"{chosen} / {ground}: {ratio:F2}");
        }
    }

    /// <summary>選んだテーマは設定に残る。前の設定ファイル（テーマがない）はダークのまま。</summary>
    [Fact]
    public void Theme_IsRemembered()
    {
        using var temp = new TempDirectory();
        var path = temp.Combine("settings.json");
        var store = new ViewSettingsStore(path);
        File.WriteAllText(path, "{}");
        Assert.Equal(AppTheme.Dark, store.Load().Theme);
        store.Save(store.Load() with { Theme = AppTheme.System });
        Assert.Equal(AppTheme.System, store.Load().Theme);
    }
}
