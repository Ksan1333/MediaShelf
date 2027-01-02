using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect.Downloads;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;

namespace MediaShelf.Tests;

/// <summary>
/// v1.7.0（2026-11-09 ユーザー希望「UI を Pocket 版に寄せて」。強調色は Pocket と同じ青、左の一覧は色付きの札）。
/// 色の値と、描いた画素で確かめる。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class PocketLookTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    private static string Source(params string[] path) =>
        File.ReadAllText(Path.Combine([AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", .. path]));

    private static Dictionary<string, Color> ThemeColors() => StaRunner.Run(() =>
    {
        // このクラスだけを実行しても pack: の URI が読めるように、先に WPF の Application の初期化を走らせる（順序に頼らない）
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(Application).TypeHandle);
        var theme = new ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        // 色は取り込んだ表（Palette）にあるので、中の辞書の名前も集める
        static IEnumerable<string> KeysOf(ResourceDictionary d) => d.Keys.OfType<string>().Concat(d.MergedDictionaries.SelectMany(KeysOf));
        return KeysOf(theme).Distinct()
            .Where(k => theme[k] is SolidColorBrush)
            .ToDictionary(k => k, k => ((SolidColorBrush)theme[k]).Color);
    });

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }

    private static double Contrast(Color a, Color b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    [Fact]
    public void Theme_UsesPocketDarkColors()
    {
        var colors = ThemeColors();
        Assert.Equal(Color.FromRgb(0x00, 0x00, 0x00), colors["BgBrush"]);
        // 2026-12-15: 本体を少し明るい面（PanelBrush）にしたので、その上の面は Pocket より 1 段明るい
        Assert.Equal(Color.FromRgb(0x2A, 0x2A, 0x2D), colors["SurfaceBrush"]);
        Assert.Equal(Color.FromRgb(0x34, 0x34, 0x38), colors["Surface2Brush"]);
        Assert.Equal(Color.FromRgb(0x0A, 0x84, 0xFF), colors["AccentBrush"]);
        Assert.Equal(Color.FromRgb(0xFF, 0x45, 0x3A), colors["DangerBrush"]);
    }

    /// <summary>Pocket の ThemeContrastTest と同じ基準（本文 4.5、控えめな文字 3）。ユーザーは 2 度「地と文字が近くて見にくい」と指摘している。</summary>
    [Theory]
    [InlineData("TextBrush", 4.5)]
    [InlineData("SubtleTextBrush", 4.5)]
    [InlineData("DangerTextBrush", 4.5)]
    [InlineData("MutedBrush", 3.0)]
    public void Text_IsReadableOnEverySurface(string text, double minimum)
    {
        var colors = ThemeColors();
        foreach (var surface in new[] { "BgBrush", "ChromeBrush", "PanelBrush", "SurfaceBrush", "Surface2Brush" })
        {
            var ratio = Contrast(colors[text], colors[surface]);
            Assert.True(ratio >= minimum, $"{text} on {surface}: {ratio:F2}");
        }
    }

    [Fact]
    public void SelectedText_IsReadableOnTheSoftAccent()
    {
        var colors = ThemeColors();
        var ratio = Contrast(colors["Accent2Brush"], colors["AccentSoftBrush"]);
        Assert.True(ratio >= 4.5, $"{ratio:F2}");
    }

    /// <summary>YouTube の動画一覧の状態の札は、上に載せる白い文字が 4.5:1 以上で読める。</summary>
    [Theory]
    [InlineData(StateColors.Done)]
    [InlineData(StateColors.Failed)]
    [InlineData(StateColors.Error)]
    [InlineData(StateColors.Active)]
    [InlineData(StateColors.Neutral)]
    public void StateBadges_AreReadable(string color)
    {
        var ratio = Contrast(Colors.White, (Color)ColorConverter.ConvertFromString(color));
        Assert.True(ratio >= 4.5, $"{color}: {ratio:F2}");
    }

    /// <summary>
    /// 2026-12-15: 縮小の設定（BitmapScalingMode）は、絵のブラシに付けても効かない（枠に付けたときだけ効く）。
    /// サムネイルをブラシで描く枠には必ず付ける（なければ細い線や文字が途切れて粗く見える）。
    /// </summary>
    [Fact]
    public void EveryImageBrush_IsScaledInHighQuality()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App"));
        var brushes = 0;
        foreach (var file in Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")))
            foreach (var brush in System.Xml.Linq.XDocument.Load(file, System.Xml.Linq.LoadOptions.SetLineInfo).Descendants().Where(e => e.Name.LocalName == "ImageBrush"))
            {
                brushes++;
                // <Border.Background> などの 1 つ上が、描く枠
                var frame = brush.Ancestors().First(a => !a.Name.LocalName.Contains('.'));
                Assert.True(frame.Attributes().Any(a => a.Name.LocalName == "RenderOptions.BitmapScalingMode" && a.Value == "HighQuality"),
                    $"{Path.GetFileName(file)}:{((System.Xml.IXmlLineInfo)brush).LineNumber} の ImageBrush を描く {frame.Name.LocalName} に BitmapScalingMode がない");
            }
        Assert.True(brushes >= 10, $"ImageBrush が {brushes} 個しか見つからない");
    }

    /// <summary>紫の値が残っていない（アプリのアイコンの紫だけは親子で揃えた色なので残す）。</summary>
    [Fact]
    public void NoOldPurpleIsLeft()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App");
        var files = Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.EndsWith("AppLogo.xaml"));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            foreach (var old in new[] { "7C5CFF", "C27BFF", "6A48F5", "0B0A10", "10121A", "AccentGradient", "ThumbShade" })
                Assert.DoesNotContain(old, text);
        }
    }

    [Fact]
    public void Tiles_MatchPocketForTheSameScreens()
    {
        var (home, folder, settings) = (NavTiles.ColorOfScreen("ホーム"), NavTiles.ColorOfScreen("フォルダー"), NavTiles.ColorOfScreen("設定"));
        Assert.Equal(Color.FromRgb(0x0A, 0x84, 0xFF), home);
        Assert.Equal(Color.FromRgb(0x5C, 0x70, 0xF5), folder); // 2026-12-23: 見出しごとの色（ライブラリは青。いちばん上は藍）
        Assert.Equal(Color.FromRgb(0x63, 0x63, 0x66), settings);
    }

    /// <summary>年齢区分の色（2027-01-02）: R18 はピンク、R15 は黄色、全年齢は緑。札の文字は、どの色の上でも読める濃さ。</summary>
    [Fact]
    public void AgeColors_ArePinkYellowAndGreen_AndTheTextIsReadable()
    {
        static double Light(Color c)
        {
            static double Of(byte v) => v / 255.0 is var x && x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
            return 0.2126 * Of(c.R) + 0.7152 * Of(c.G) + 0.0722 * Of(c.B);
        }
        foreach (var of in new Func<AgeRating, Color>[] { AgeVisuals.ColorOf, AgeVisuals.TileColorOf })
        {
            var (pink, yellow, green) = (of(AgeRating.R18), of(AgeRating.R15), of(AgeRating.General));
            Assert.True(pink.R > pink.B && pink.B > pink.G, $"{pink}");
            Assert.True(yellow.R > 200 && yellow.G > 150 && yellow.B < 40, $"{yellow}");
            Assert.True(green.G > green.R * 2 && green.G > green.B * 2 - 10, $"{green}");
        }
        foreach (var age in new[] { AgeRating.R18, AgeRating.R15, AgeRating.General })
        {
            var (a, b) = (Light(AgeVisuals.ColorOf(age)), Light(AgeVisuals.TextColorOf(age)));
            Assert.True((Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05) >= 4.5, $"{age}");
        }
    }

    /// <summary>左の一覧に色のついた線のアイコンが描かれる（ホーム=青、サイト=赤。2026-12-15 に札の地をなくし、2026-12-23 に見出しごとの色にした）。</summary>
    [Fact]
    public void Sidebar_DrawsColoredTiles()
    {
        var pixels = Render(new SnapshotOptions(Path.Combine(_tempDir, "side.png"), 1280, 1100, 1.0, Demo: true) { Page = "メディア別" });
        bool Any(int top, int bottom, Func<int, int, int, bool> match) =>
            Enumerable.Range(top, bottom - top).Any(y => Enumerable.Range(22, 22).Any(x =>
            {
                var p = pixels[y * 1280 + x];
                return match((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255));
            }));
        // 高さは、お気に入りの数と上の段で変わるので、左の列のどこかにあればよい
        // 「集める」は下のほうにあるので（2026-12-23 に虹の順）、高い窓で見る
        Assert.True(Any(40, 1080, (r, g, b) => r < 40 && g is > 110 and < 170 && b > 230), "ホームのアイコンが青でない");
        Assert.True(Any(40, 1080, (r, g, b) => r > 240 && g is > 50 and < 110 && b < 100), "サイトのアイコンが赤でない");
    }

    /// <summary>選んだカードには右上に強調色の丸と太い枠が出る（前は 1px の枠だけ）。3 件選ぶと、選んだカードだけ強調色が増える。</summary>
    [Fact]
    public void SelectedCard_ShowsAMarkAndAThickFrame()
    {
        var pixels = Render(new SnapshotOptions(Path.Combine(_tempDir, "multi.png"), 1280, 800, 1.0, Demo: true) { Page = "メディア別", Multi = true });
        int Accent(int left, int right) => Enumerable.Range(145, 95).Sum(y => Enumerable.Range(left, right - left).Count(x => (pixels[y * 1280 + x] & 0xFFFFFF) == 0x0A84FF));
        // 2026-11-20: エクスプローラーと同じ並び（フォルダーの作品が先・ファイル名の順）で、選んだ「架空のまんが 第2巻」は 5 枚目、4 枚目（第1巻）は選んでいない
        Assert.True(Accent(832, 962) > 400, $"選んだカード: {Accent(832, 962)}");
        Assert.Equal(0, Accent(686, 816));
    }

    /// <summary>
    /// 要確認の理由がカードに出るのは受信箱の「要確認」だけ。「すべて」では 1 枚だけ背が伸びて、同じ行のカードの下が空いていた。
    /// </summary>
    [Fact]
    public void ReviewReason_IsOnlyOnTheReviewPage()
    {
        static bool Yellow(uint p) => (p >> 16 & 255) > 180 && (p >> 8 & 255) > 150 && (p & 255) < 110;
        var all = Render(new SnapshotOptions(Path.Combine(_tempDir, "all.png"), 1280, 800, 1.0, Demo: true) { Page = "メディア別" });
        var review = Render(new SnapshotOptions(Path.Combine(_tempDir, "review.png"), 1280, 800, 1.0, Demo: true) { Page = "要確認" });
        // カードの文字の欄（すべて: y=248〜293、要確認: y=338〜378）
        int Count(uint[] pixels, int top, int bottom) => Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(248, 1000).Count(x => Yellow(pixels[y * 1280 + x])));
        Assert.Equal(0, Count(all, 248, 293));
        // 2026-11-27 ユーザー希望「新しく入った作品の段とゴミ箱への段を新着の整理タイトルバーの下に移して」: 新着の整理には淡色の検索バーを出さなくなり、帯は 46 上がった
        Assert.True(Count(review, 338, 378) > 50, "要確認の画面に理由が描かれていない");
    }

    /// <summary>「ごみ箱へ」と同じ絵の「ごみ箱を開く」を帯に並べない（一覧の右クリックへ移した）。</summary>
    [Fact]
    public void OpenRecycleBin_MovedToTheGalleryMenu()
    {
        var shell = ShellXaml.Read();
        Assert.Contains("<MenuItem Header=\"ごみ箱を開く\" Command=\"{Binding OpenRecycleBinCommand}\"", shell);
        Assert.DoesNotContain("AutomationProperties.Name=\"ごみ箱を開く\"", shell);
    }

    /// <summary>狭いウィンドウ（960 幅）でもパンくずと操作のアイコンが 1 行に収まり、カードの始まりが広いときと同じ（y=145）。</summary>
    [Fact]
    public void FilterRow_StaysOnOneLine_InANarrowWindow()
    {
        var pixels = Render(new SnapshotOptions(Path.Combine(_tempDir, "narrow.png"), 960, 600, 1.0, Demo: true) { Page = "メディア別" });
        Assert.NotEqual(0x202022u, pixels[163 * 960 + 300] & 0xFFFFFF);
    }

    private static uint[] Render(SnapshotOptions options)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath)!);
        return StaRunner.Run(() =>
        {
            SnapshotScenario.Run(options);
            using var stream = File.OpenRead(options.OutputPath);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
            return pixels;
        });
    }
}
