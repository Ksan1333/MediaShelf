using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.Themes;
using MediaShelf.App.Views;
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

    /// <summary>XAML で使う色の名前が、色の表にある（2026-12-25。ない名前を書いても止まらず、注意の文がふつうの色で出ていた）。</summary>
    [Fact]
    public void EveryBrushNameInTheScreens_IsInThePalette()
    {
        var app = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Here())!, "..", "..", "src", "MediaShelf.App"));
        var palette = new Palette(light: false, Skin.Of(Skin.All[0].Id));
        var files = Directory.EnumerateFiles(app, "*.xaml", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\")).ToDictionary(f => f, File.ReadAllText);
        Assert.True(files.Count > 50);
        var own = files.Values.Concat(Directory.EnumerateFiles(app, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\")).Select(File.ReadAllText))
            .SelectMany(t => System.Text.RegularExpressions.Regex.Matches(t, @"(?:x:Key=""|Resources\["")(\w+Brush)""")).Select(m => m.Groups[1].Value).ToHashSet();
        var unknown = files.SelectMany(f => System.Text.RegularExpressions.Regex.Matches(f.Value, @"\{DynamicResource (\w+Brush)\}").Select(m => (File: Path.GetFileName(f.Key), Name: m.Groups[1].Value)))
            .Distinct().Where(x => !palette.Contains(x.Name) && !own.Contains(x.Name)).Select(x => $"{x.File}: {x.Name}").ToList();
        Assert.True(unknown.Count == 0, string.Join("\n", unknown));

        static string Here([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    }

    public static TheoryData<bool, string> Looks()
    {
        var data = new TheoryData<bool, string>();
        foreach (var skin in Skin.All)
        {
            data.Add(false, skin.Id);
            data.Add(true, skin.Id);
        }
        return data;
    }

    /// <summary>どちらの色でも、文字がどの面の上でも読める。ユーザーは 2 度「地と文字が近くて見にくい」と指摘している。</summary>
    [Theory]
    [MemberData(nameof(Looks))]
    public void Text_IsReadableOnEverySurface(bool light, string skin)
    {
        var palette = new Palette(light, Skin.Of(skin));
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
        // 白い文字を載せるボタンと、選んでいるボタン
        foreach (var (ground, minimum) in new[] { ("AccentButton", 4.5), ("AccentDeep", 4.5), ("Accent", 3.4) })
        {
            if (Contrast(Colors.White, Of(ground)) is var ratio && ratio < minimum)
                bad.Add($"白 / {ground}: {ratio:F2}");
        }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    /// <summary>選んだもの・乗せたものの地が、まわりの地と見分けられる。</summary>
    [Theory]
    [MemberData(nameof(Looks))]
    public void ChosenRows_StandOutFromTheGround(bool light, string skin)
    {
        var palette = new Palette(light, Skin.Of(skin));
        foreach (var (chosen, ground) in new[] { ("Surface2", "Chrome"), ("Surface2", "Panel"), ("Surface3", "Surface2"), ("Surface3", "Popup"), ("AccentSoft", "Panel") })
        {
            var ratio = Contrast((Color)palette[chosen + "Color"], (Color)palette[ground + "Color"]);
            Assert.True(ratio >= 1.12, $"{chosen} / {ground}: {ratio:F2}");
        }
    }

    /// <summary>画面のさし色（アイコンの色み。2026-12-30 ユーザー希望）にしても明るさは変わらないので、文字とボタンは同じように読める。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PageAccents_KeepTheBrightness(bool light)
    {
        var palette = new Palette(light);
        foreach (var screen in new[] { "即売会", "撮影会", "お役立ち情報", "生成", "プロンプト", "AIのサイト", "サイト", "新着の整理", "お手入れ", "バックアップ", "記録" })
        {
            foreach (var name in new[] { "Accent", "AccentButton", "AccentDeep", "Accent2", "AccentSoft" })
            {
                var standard = (Color)palette[name + "Color"];
                var tinted = Skin.PageTint(name, standard, NavTiles.DefaultColorOfScreen(screen), light);
                Assert.NotEqual(standard, tinted);
                Assert.True(Math.Abs(Luminance(tinted) - Luminance(standard)) < 0.01, $"{screen} {name}: {tinted}");
            }
        }
        var blue = (Color)palette["AccentColor"];
        Assert.Equal(blue, Skin.PageTint("Accent", blue, NavTiles.DefaultColorOfScreen("設定"), light)); // 灰色のアイコンの画面は、標準の青
    }

    /// <summary>集める（赤いアイコン）のボタンは、「ごみ箱へ」の赤と見分けられる色みにする。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RedPages_DoNotLookLikeDelete(bool light)
    {
        var palette = new Palette(light);
        var delete = Hue((Color)palette["DangerColor"]);
        foreach (var screen in new[] { "サイト", "新着の整理" })
        {
            var button = Hue(Skin.PageTint("AccentButton", (Color)palette["AccentButtonColor"], NavTiles.DefaultColorOfScreen(screen), light));
            var apart = Math.Abs(button - delete);
            Assert.True(Math.Min(apart, 360 - apart) >= 20, $"{screen}: {button:0} と {delete:0}");
        }
    }

    private static double Hue(Color color) => System.Drawing.Color.FromArgb(color.R, color.G, color.B).GetHue();

    /// <summary>左の目次の、選んだ行の色と印の色も、その画面のさし色になる。</summary>
    [Fact]
    public void ContentsTree_TakesTheColorOfItsPage()
    {
        static Color Of(RowColors rows, object key) => ((SolidColorBrush)rows[key]).Color;
        var (plain, tinted) = (new RowColors(), new RowColors { Page = "バックアップ" });
        Assert.Equal(Palette.Color("AccentSoft"), Of(plain, SystemColors.HighlightBrushKey));
        Assert.NotEqual(Of(plain, SystemColors.HighlightBrushKey), Of(tinted, SystemColors.HighlightBrushKey));
        Assert.Equal(Of(tinted, "AccentSoftBrush"), Of(tinted, SystemColors.InactiveSelectionHighlightBrushKey));
        Assert.Equal(Of(plain, SystemColors.HighlightTextBrushKey), Of(tinted, SystemColors.HighlightTextBrushKey));
        Assert.Null(plain["Accent2Brush"]);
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

    /// <summary>背景の画像を敷いたときに透けるのは窓の地だけ。カード・メニューなどの面は透けない。</summary>
    [Fact]
    public void OnlyTheWindowGround_LetsThePictureThrough()
    {
        var picture = new DrawingImage();
        picture.Freeze();
        var plain = new Palette(false);
        var with = new Palette(false, Skin.Standard, picture, PictureStrength.Clear);
        foreach (var name in new[] { "ShellChrome", "ShellPanel" })
        {
            Assert.Equal(255, ((Color)plain[name + "Color"]).A);
            Assert.InRange(((Color)with[name + "Color"]).A, 60, 220);
        }
        foreach (var name in new[] { "Chrome", "Panel", "Surface", "Surface2", "Popup" })
            Assert.Equal((Color)plain[name + "Color"], (Color)with[name + "Color"]);
        Assert.IsType<ImageBrush>(with["ShellPictureBrush"]);
        Assert.IsType<SolidColorBrush>(plain["ShellPictureBrush"]);
    }

    /// <summary>画面の色は、開いたまま替わる。XAML は DynamicResource で引き、コードは描くたびに引く（static readonly に覚えると、替えても古い色のまま残る）。</summary>
    [Fact]
    public void Colors_AreNeverKeptByTheScreens()
    {
        var names = new Palette(false).MergedDictionaries[0].Keys.Cast<string>().ToHashSet();
        var bad = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App"), "*.*", SearchOption.AllDirectories))
        {
            if (path.Contains(@"\obj\", StringComparison.Ordinal) || path.Contains(@"\bin\", StringComparison.Ordinal))
                continue;
            if (path.EndsWith(".xaml", StringComparison.Ordinal))
                bad.AddRange(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), @"\{StaticResource (\w+)\}").Where(m => names.Contains(m.Groups[1].Value)).Select(m => $"{Path.GetFileName(path)}: {m.Value}"));
            else if (path.EndsWith(".cs", StringComparison.Ordinal))
                bad.AddRange(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), @"static readonly [^;\n]*Palette\.(Brush|Color|Pick|Pen)\(").Select(m => $"{Path.GetFileName(path)}: {m.Value}"));
        }
        Assert.True(bad.Count == 0, string.Join("\n", bad));
    }

    /// <summary>背景の画像は、大きければ縮めてデータのフォルダーに写す。ほかの名前のファイルには触らない。</summary>
    [Fact]
    public void BackgroundPicture_IsCopiedSmall_AndOnlyOursAreRemoved()
    {
        using var temp = new TempDirectory();
        var source = temp.Combine("架空の壁紙.png");
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(
            System.Windows.Media.Imaging.BitmapSource.Create(3000, 1500, 96, 96, PixelFormats.Gray8, null, new byte[3000 * 1500], 3000)));
        using (var stream = File.Create(source))
            encoder.Save(stream);
        var folder = temp.Combine("data");

        var name = BackgroundPicture.Import(source, folder);
        var read = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(BackgroundPicture.Load(folder, name));
        Assert.Equal((2560, 1280), (read.PixelWidth, read.PixelHeight));

        File.WriteAllText(Path.Combine(folder, "settings.json"), "{}");
        BackgroundPicture.Remove(folder, "settings.json");
        BackgroundPicture.Remove(folder, @"..\架空の壁紙.png");
        Assert.True(File.Exists(Path.Combine(folder, "settings.json")));
        Assert.True(File.Exists(source));
        BackgroundPicture.Remove(folder, name);
        Assert.Null(BackgroundPicture.Load(folder, name));
    }

    /// <summary>色の組と背景の画像も設定に残る。なくなった名前の組は標準になる。</summary>
    [Fact]
    public void Look_IsRemembered()
    {
        using var temp = new TempDirectory();
        var store = new ViewSettingsStore(temp.Combine("settings.json"));
        Assert.Equal(new Look(), store.Load().Look);
        store.Save(store.Load() with { Skin = "sakura", BackgroundPicture = "background-1.jpg", BackgroundStrength = PictureStrength.Clear });
        Assert.Equal(new Look(AppTheme.Dark, "sakura", "background-1.jpg", PictureStrength.Clear), store.Load().Look);
        Assert.Same(Skin.Standard, Skin.Of("架空の組"));
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen
    {
        /// <summary>さし色は、自分で Theme.xaml を取り込む画面の中にも届き、外すと戻る（生成の画面のように、部品の辞書をじかに読む画面でも）。</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void PageAccent_ReachesThePagesInside(bool loadsParts) => UiThread.Run(() =>
        {
            var text = new TextBlock();
            text.SetResourceReference(TextBlock.ForegroundProperty, "Accent2Brush");
            var page = new UserControl { Content = text };
            if (loadsParts)
                page.Resources = new ResourceDictionary { Source = new Uri("/MediaShelf;component/Create/CreateParts.xaml", UriKind.Relative) };
            else
                page.Resources.MergedDictionaries.Add(new Palette());
            var host = new ContentControl { Content = page };
            Color Now() => ((SolidColorBrush)text.Foreground).Color;
            var standard = Now();
            PageAccent.SetOf(host, "即売会");
            var green = Now();
            Assert.True(green.G > green.R && green.G > green.B, green.ToString());
            Assert.Equal(green, ((SolidColorBrush)PageAccent.Brush(text, "Accent2")).Color);
            PageAccent.SetOf(host, "生成");
            Assert.True(Now().R > Now().B);
            PageAccent.SetOf(host, null);
            Assert.Equal(standard, Now());
            return Task.CompletedTask;
        });
    }
}
