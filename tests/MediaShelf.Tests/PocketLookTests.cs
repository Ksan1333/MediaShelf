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
        return theme.Keys.OfType<string>()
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

    /// <summary>
    /// 2026-12-15: ダウンロード一覧の状態の文字に、前の明るい背景用の濃い色が残っていて、暗い行の上で読みにくかった（1.6〜2.0:1）。
    /// 文字の色は行と欄の地の上で、札の色は上に載せる白い文字で、どれも 4.5:1 以上にする。
    /// </summary>
    [Fact]
    public void DownloadStates_AreReadable()
    {
        static Color Parse(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        foreach (var state in Enum.GetValues<DownloadState>())
        {
            foreach (var surface in new[] { "#343438", "#2A2A2D" })
            {
                var text = Contrast(Parse(StateColors.TextFor(state)), Parse(surface));
                Assert.True(text >= 4.5, $"{state} の文字 on {surface}: {text:F2}");
            }
            var badge = Contrast(Colors.White, Parse(StateColors.For(state)));
            Assert.True(badge >= 4.5, $"{state} の札: {badge:F2}");
        }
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
        Assert.Equal(Color.FromRgb(0xFF, 0x9F, 0x0A), folder);
        Assert.Equal(Color.FromRgb(0x63, 0x63, 0x66), settings);
    }

    /// <summary>基本メディアは名前を変えても同じ色。自分のメディアは名前を変えても色が変わらない。</summary>
    [Fact]
    public void MediaTile_DoesNotChangeWithTheName()
    {
        static MediaDefinition Media(string id, string name, string icon, string? builtin) =>
            new(id, name, icon, MediaKind.Video, builtin, 0, false, [], []);

        Assert.Equal(Color.FromRgb(0xFF, 0x37, 0x5F), NavTiles.ColorOfMedia(Media("a", "動画", "video", BuiltinMedia.Video)));
        Assert.Equal(Color.FromRgb(0xFF, 0x37, 0x5F), NavTiles.ColorOfMedia(Media("a", "アニメ", "video", BuiltinMedia.Video)));
        Assert.Equal(Color.FromRgb(0x30, 0xB8, 0x58), NavTiles.ColorOfMedia(Media("b", "マンガ", "book", BuiltinMedia.Document)));
        Assert.Equal(NavTiles.ColorOfMedia(Media("c", "CG", "🎨", null)), NavTiles.ColorOfMedia(Media("c", "絵", "🎨", null)));
    }

    /// <summary>左の一覧に色のついた線のアイコンが描かれる（ホーム=青、フォルダー=橙。2026-12-15 に札の地をなくした）。</summary>
    [Fact]
    public void Sidebar_DrawsColoredTiles()
    {
        var pixels = Render(new SnapshotOptions(Path.Combine(_tempDir, "side.png"), 1280, 800, 1.0, Demo: true) { Page = "メディア別" });
        bool Any(int top, int bottom, Func<int, int, int, bool> match) =>
            Enumerable.Range(top, bottom - top).Any(y => Enumerable.Range(22, 22).Any(x =>
            {
                var p = pixels[y * 1280 + x];
                return match((int)(p >> 16 & 255), (int)(p >> 8 & 255), (int)(p & 255));
            }));
        // 2026-11-12: タブの帯を窓の上に移し、左の一覧はその下のカードにしたので 46px 下・8px 右
        // 2026-11-24: サイドバーの見出しカード（MediaShelf）をタブの帯の左端へ移したので 50px 上
        // 2026-11-27: サイドバーのいちばん上に ≡ とアプリの名前を置いたので 42px 下
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.True(Any(54, 70, (r, g, b) => r < 40 && g is > 110 and < 170 && b > 230), "ホームのアイコンが青でない");
        Assert.True(Any(120, 140, (r, g, b) => r > 240 && g is > 140 and < 190 && b < 80), "フォルダーのアイコンが橙でない");
    }

    /// <summary>選んだカードには右上に強調色の丸と太い枠が出る（前は 1px の枠だけ）。3 件選ぶと、選んだカードだけ強調色が増える。</summary>
    [Fact]
    public void SelectedCard_ShowsAMarkAndAThickFrame()
    {
        var pixels = Render(new SnapshotOptions(Path.Combine(_tempDir, "multi.png"), 1280, 800, 1.0, Demo: true) { Page = "メディア別", Multi = true });
        int Accent(int left, int right) => Enumerable.Range(92, 95).Sum(y => Enumerable.Range(left, right - left).Count(x => (pixels[y * 1280 + x] & 0xFFFFFF) == 0x0A84FF));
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
        // カードの文字の欄（すべて: y=195〜240、要確認: y=285〜325。2026-12-15 に上へ詰めた）
        int Count(uint[] pixels, int top, int bottom) => Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(248, 1000).Count(x => Yellow(pixels[y * 1280 + x])));
        Assert.Equal(0, Count(all, 195, 240));
        // 2026-11-27 ユーザー希望「新しく入った作品の段とゴミ箱への段を新着の整理タイトルバーの下に移して」: 新着の整理には淡色の検索バーを出さなくなり、帯は 46 上がった
        Assert.True(Count(review, 285, 325) > 50, "要確認の画面に理由が描かれていない");
    }

    /// <summary>「ごみ箱へ」と同じ絵の「ごみ箱を開く」を帯に並べない（一覧の右クリックへ移した）。</summary>
    [Fact]
    public void OpenRecycleBin_MovedToTheGalleryMenu()
    {
        var shell = Source("Views", "ShellView.xaml");
        Assert.Contains("<MenuItem Header=\"ごみ箱を開く\" Command=\"{Binding OpenRecycleBinCommand}\"", shell);
        Assert.DoesNotContain("AutomationProperties.Name=\"ごみ箱を開く\"", shell);
    }

    /// <summary>狭いウィンドウ（960 幅）でもパンくずと操作のアイコンが 1 行に収まり、カードの始まりが広いときと同じ（y=92）。</summary>
    [Fact]
    public void FilterRow_StaysOnOneLine_InANarrowWindow()
    {
        var pixels = Render(new SnapshotOptions(Path.Combine(_tempDir, "narrow.png"), 960, 600, 1.0, Demo: true) { Page = "メディア別" });
        Assert.NotEqual(0x202022u, pixels[110 * 960 + 300] & 0xFFFFFF);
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
