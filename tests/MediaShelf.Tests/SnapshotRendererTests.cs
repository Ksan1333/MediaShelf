using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

public sealed class SnapshotRendererTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "MediaShelf.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void RenderToPng_WritesShellImageWithoutShowingWindow()
    {
        var path = Path.Combine(_tempDir, "shell.png");

        var (width, height, distinctColors) = StaRunner.Run(() =>
        {
            SnapshotRenderer.RenderToPng(new ShellView(), 1280, 800, 1.0, path);
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new int[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
            return (frame.PixelWidth, frame.PixelHeight, pixels.Distinct().Count());
        });

        Assert.Equal(1280, width);
        Assert.Equal(800, height);
        // 単色（何も描画されていない）でないこと
        Assert.True(distinctColors > 10, $"distinct colors: {distinctColors}");
    }

    [Fact]
    public void RenderToPng_DoesNotOverwriteExistingFile()
    {
        Directory.CreateDirectory(_tempDir);
        var path = Path.Combine(_tempDir, "exists.png");
        File.WriteAllText(path, "keep");

        Assert.Throws<AggregateException>(() =>
            StaRunner.Run(() => { SnapshotRenderer.RenderToPng(new ShellView(), 320, 200, 1.0, path); return 0; }));
        Assert.Equal("keep", File.ReadAllText(path));
    }

    [Fact]
    public void DemoScenario_ScansFictionalLibraryAndWritesImage()
    {
        var path = Path.Combine(_tempDir, "demo.png");

        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1280, 800, 1.0, Demo: true));
            return 0;
        });

        Assert.True(new FileInfo(path).Length > 1000);
    }

    /// <summary>v0.71.0: 画面のタブの帯を描く。足したタブの名前が描かれ、今のタブだけ地が明るい（v1.7.0 から Pocket に合わせて上の線をやめた）。</summary>
    [Fact]
    public void ScreenTabs_AreDrawnAboveTheHeader()
    {
        var one = Path.Combine(_tempDir, "one-tab.png");
        var three = Path.Combine(_tempDir, "three-tabs.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(one, 1280, 800, 1.0, Demo: true) { Page = "フォルダー" });
            SnapshotScenario.Run(new SnapshotOptions(three, 1280, 800, 1.0, Demo: true) { Page = "フォルダー", Tabs = true });
            return 0;
        });
        var (onePixels, threePixels) = StaRunner.Run(() => (Pixels(one), Pixels(three)));

        // 2 つ目・3 つ目のタブの場所（帯の中、1 つ目のタブと＋より右。v0.72.0 からタブは 220px）: 3 つのときだけ文字が描かれる
        int Colors(uint[] pixels) => Enumerable.Range(4, 34).SelectMany(y => Enumerable.Range(520, 380).Select(x => pixels[y * 1280 + x])).Distinct().Count();
        Assert.True(Colors(threePixels) > Colors(onePixels) + 5, $"{Colors(onePixels)} → {Colors(threePixels)}");
        // 今のタブ（左端）の地は下の画面と同じ黒（2026-11-12 Chrome と同じ形）。帯（#1C1C1E）のほかのタブの場所にはこの地がない
        static bool IsActiveTab(uint p) => (p & 0xFFFFFF) == 0x000000;
        Assert.Contains(Enumerable.Range(12, 26).SelectMany(y => Enumerable.Range(150, 50).Select(x => threePixels[y * 1280 + x])), IsActiveTab);
        Assert.DoesNotContain(Enumerable.Range(12, 26).SelectMany(y => Enumerable.Range(600, 40).Select(x => threePixels[y * 1280 + x])), IsActiveTab);
    }

    /// <summary>
    /// MediaPick の統合の段階3: 集めるの画面。引き継ぐ前は案内と青いボタン、引き継いだあとはサイトのタブ（選んだものは青）が出る。
    /// サイトの中身はブラウザ（WebView2）が別の窓に描くので写らない。
    /// </summary>
    [Fact]
    public void Collect_ShowsWelcomeThenSiteTabs()
    {
        var welcome = Path.Combine(_tempDir, "collect-welcome.png");
        var sites = Path.Combine(_tempDir, "collect-sites.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(welcome, 1280, 800, 1.0, Demo: true) { Page = "集める" });
            SnapshotScenario.Run(new SnapshotOptions(sites, 1280, 800, 1.0, Demo: true) { Page = "サイト" });
            return 0;
        });
        static bool IsAccent(uint p) => (p & 0xFFFFFF) == 0x0A84FF;
        var first = StaRunner.Run(() => Pixels(welcome));
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、中身が下がった
        Assert.Contains(Enumerable.Range(395, 50).SelectMany(y => Enumerable.Range(264, 200).Select(x => first[y * 1280 + x])), IsAccent); // 「引き継いで始める」
        var second = StaRunner.Run(() => Pixels(sites));
        Assert.Contains(Enumerable.Range(205, 40).SelectMany(y => Enumerable.Range(260, 100).Select(x => second[y * 1280 + x])), IsAccent); // 選んだサイトのタブ
        Assert.DoesNotContain(Enumerable.Range(395, 50).SelectMany(y => Enumerable.Range(264, 200).Select(x => second[y * 1280 + x])), IsAccent); // 案内はもう出ない
    }

    /// <summary>
    /// 2026-11-11 ユーザー希望: ダウンロードは上の Chrome 風のタブ（ダウンロード中・完了・失敗・エラー）で分ける。
    /// 選んだタブは下の欄と同じ色でつながり、ほかのタブは地の黒のまま。
    /// </summary>
    [Fact]
    public void CollectDownloads_ChromeTabs()
    {
        var path = Path.Combine(_tempDir, "collect-failed.png");
        StaRunner.Run(() => { SnapshotScenario.Run(new SnapshotOptions(path, 1280, 800, 1.0, Demo: true) { Page = "ダウンロード", SettingsTab = "失敗" }); return 0; });
        var pixels = StaRunner.Run(() => Pixels(path));
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、タブが下がった
        Assert.Equal(0x1C1C1Eu, pixels[230 * 1280 + 600] & 0xFFFFFF); // 失敗のタブ（選んでいる）
        Assert.Equal(0x000000u, pixels[230 * 1280 + 440] & 0xFFFFFF); // 完了のタブ（選んでいない）
    }

    /// <summary>v0.72.0: 見出しを詰め、検索と絞り込みを 1 行にしたので、カードが前より上（y=175 あたり）から始まる。「その他」のカードの場所で確かめる。</summary>
    [Fact]
    public void Cards_StartRightBelowTheFilterRow()
    {
        var path = Path.Combine(_tempDir, "all.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1280, 800, 1.0, Demo: true) { Page = "メディア別", GroupBy = MediaShelf.App.Services.GroupBy.Auto, GroupDisplay = MediaShelf.App.Services.GroupDisplay.Folders });
            return 0;
        });
        var pixels = StaRunner.Run(() => Pixels(path));
        const uint background = 0x000000;
        Assert.NotEqual(background, pixels[175 * 1280 + 760] & 0xFFFFFF); // 前の版はここが何もない背景（カードは y=218 から）
    }

    /// <summary>
    /// v0.80.0（2026-11-06 ユーザー指摘「受信箱でフォルダに入ると、入れる先の表示が消える」）: グループの帯が受信箱の帯と同じ行にあり、上に重なって隠していた。
    /// グループに入っても受信箱の帯（y=200〜240）は入る前と同じに描かれ、グループの帯はその下（y=255〜290）に出る。
    /// </summary>
    [Fact]
    public void InboxBand_StaysVisible_WhenAGroupIsOpen()
    {
        var outside = Path.Combine(_tempDir, "inbox.png");
        var inside = Path.Combine(_tempDir, "inbox-group.png");
        StaRunner.Run(() =>
        {
            var options = new SnapshotOptions(outside, 1280, 800, 1.0, Demo: true) { Page = "新着の整理", GroupBy = MediaShelf.App.Services.GroupBy.Auto, GroupDisplay = MediaShelf.App.Services.GroupDisplay.Folders };
            SnapshotScenario.Run(options);
            SnapshotScenario.Run(options with { OutputPath = inside, InGroup = true });
            return 0;
        });
        var (a, b) = StaRunner.Run(() => (Pixels(outside), Pixels(inside)));
        int Diff(int top, int bottom) => Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(264, 980).Count(x => a[y * 1280 + x] != b[y * 1280 + x]));
        // v0.81.0: 受信箱の帯は 2 段（操作と探す欄・入れる先。y=200〜280）になり、グループの帯はその下（y=295〜330）
        // v1.15.0: 新着の整理はメディアのカードに入ると、入れる先（下の段）がそのメディアだけになる。上の段（操作と探す欄）は同じ
        // 2026-11-13: 新着の整理には検索欄・絞り込みの段を出さなくなったので、帯は 47 上がった
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、帯は 55 下がった
        // 2026-11-27 ユーザー希望「新しく入った作品の段とゴミ箱への段を新着の整理タイトルバーの下に移して」: 新着の整理には淡色の検索バーを出さなくなり、帯は 46 上がった
        // 2026-11-27 ユーザー指摘「新着の整理が望んだとおりになっていない。パンくずリストの下においてほしいという意図だった」: タブと帯はパンくずの下になり、帯は 96 下がった（グループのパンくずは帯の上、y=150〜188）
        Assert.Equal(0, Diff(253, 288));
        Assert.True(Diff(294, 326) > 200, "入れる先がメディアで絞られていない");
        Assert.True(Diff(150, 188) > 200, "グループのパンくずが出ていない");
    }

    /// <summary>
    /// v1.0.2（2026-11-06 ユーザー選択「1 ページにする」）: 設定は左に目次、右に全部の節。目次で「表示」を選ぶと、
    /// 右の頭（y=150〜300）が「表示」の節に替わり、目次の印（メディアの行 y=158〜182・表示の行 y=211〜235）と帯の節の名前も動く。サイドバー（x&lt;230）は同じ。
    /// 2026-11-15: 目次をほかの画面と同じ左のツリー（x=265〜483）にし、上に帯（設定 › 節。y=95〜131）を出した。
    /// </summary>
    [Fact]
    public void Settings_TocScrollsToTheChosenSection()
    {
        var media = Path.Combine(_tempDir, "settings-media.png");
        var view = Path.Combine(_tempDir, "settings-view.png");
        StaRunner.Run(() =>
        {
            var options = new SnapshotOptions(media, 1280, 800, 1.0, Demo: true) { Page = "設定", SettingsTab = "メディア" };
            SnapshotScenario.Run(options);
            SnapshotScenario.Run(options with { OutputPath = view, SettingsTab = "表示" });
            return 0;
        });
        var (a, b) = StaRunner.Run(() => (Pixels(media), Pixels(view)));
        int Diff(int left, int right, int top, int bottom) =>
            Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(left, right - left).Count(x => a[y * 1280 + x] != b[y * 1280 + x]));
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、目次はサイドバーのツリー（メディアの行 y=591〜617・表示の行 y=644〜670）に移し、パンくず（y=150〜188）は検索バーの下
        Assert.Equal(0, Diff(0, 230, 80, 560));
        Assert.True(Diff(520, 1240, 200, 350) > 2000, "右の頭が「表示」の節に替わっていない");
        // 2026-11-30: ツールに「スマホから見る」が入り、ツリーは 1 行（38）下がった（メディアの行 y=629〜655・表示の行 y=682〜708）
        Assert.True(Diff(30, 220, 629, 655) > 200, "目次のメディアの印が外れていない");
        Assert.True(Diff(30, 220, 682, 708) > 200, "目次の表示に印が付いていない");
        Assert.True(Diff(320, 420, 158, 180) > 50, "帯の節の名前が替わっていない");
    }

    /// <summary>
    /// v0.81.0（2026-11-06 ユーザー回答「名前で検索して選ぶ」）: 「入れる先を探す」に言葉を入れると、帯の 2 段目（y=235〜262）に見つかった先が描かれる。
    /// 1 段目の操作のボタン（y=192〜226）は探す前と同じ（2026-11-13 に入れる先の段をなくしたので、見つかった先は 2 段目）。
    /// </summary>
    [Fact]
    public void DestinationSearch_DrawsTheFoundFoldersBelowTheDestinations()
    {
        var plain = Path.Combine(_tempDir, "inbox.png");
        var search = Path.Combine(_tempDir, "inbox-search.png");
        StaRunner.Run(() =>
        {
            var options = new SnapshotOptions(plain, 1280, 800, 1.0, Demo: true) { Page = "新着の整理" };
            SnapshotScenario.Run(options);
            SnapshotScenario.Run(options with { OutputPath = search, DestinationSearch = "秋の" });
            return 0;
        });
        var (a, b) = StaRunner.Run(() => (Pixels(plain), Pixels(search)));
        int Diff(int top, int bottom, int left, int right) => Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(left, right - left).Count(x => a[y * 1280 + x] != b[y * 1280 + x]));
        // 2026-11-13: 新着の整理には検索欄・絞り込みの段を出さなくなったので、帯は 47 上がった
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、帯は 55 下がった
        // 2026-11-27 ユーザー希望「新しく入った作品の段とゴミ箱への段を新着の整理タイトルバーの下に移して」: 新着の整理には淡色の検索バーを出さなくなり、帯は 46 上がった
        // 2026-11-27 ユーザー指摘「新着の整理が望んだとおりになっていない。パンくずリストの下においてほしいという意図だった」: タブと帯はパンくずの下になり、帯は 96 下がった
        Assert.Equal(0, Diff(250, 286, 280, 900)); // 操作のボタン（帯が伸びて角丸は動くので左右を除く）
        Assert.True(Diff(294, 330, 340, 1030) > 500, "見つかった先が描かれていない");
        Assert.True(Diff(256, 282, 925, 1145) > 20, "探す欄に言葉が描かれていない");
    }

    private static uint[] Pixels(string path)
    {
        using var stream = File.OpenRead(path);
        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
        var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var pixels = new uint[converted.PixelWidth * converted.PixelHeight];
        converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
        return pixels;
    }

    [Fact]
    public void Render_AppliesScale()
    {
        var size = StaRunner.Run(() =>
        {
            var bitmap = SnapshotRenderer.Render(new ShellView(), 800, 500, 1.5);
            return (bitmap.PixelWidth, bitmap.PixelHeight);
        });
        Assert.Equal((1200, 750), size);
    }
}
