using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

[Collection(ViewCollection.Name)]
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

        // 3 つ目のタブの閉じるボタンの場所（1 つのときは検索欄の文字のないところ）: 3 つのときだけ文字が描かれる
        int Colors(uint[] pixels) => Enumerable.Range(4, 34).SelectMany(y => Enumerable.Range(700, 100).Select(x => pixels[y * 1280 + x])).Distinct().Count();
        Assert.True(Colors(threePixels) > Colors(onePixels) + 5, $"{Colors(onePixels)} → {Colors(threePixels)}");
        // 今のタブ（左端）だけ地が明るい（2026-12-15: 角丸の札。ほかのタブは帯と同じ地）
        static bool IsActiveTab(uint p) => (p & 0xFFFFFF) == 0x343438;
        Assert.Contains(Enumerable.Range(12, 26).SelectMany(y => Enumerable.Range(330, 60).Select(x => threePixels[y * 1280 + x])), IsActiveTab);
        Assert.DoesNotContain(Enumerable.Range(12, 26).SelectMany(y => Enumerable.Range(430, 360).Select(x => threePixels[y * 1280 + x])), IsActiveTab);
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
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.Contains(Enumerable.Range(285, 45).SelectMany(y => Enumerable.Range(264, 230).Select(x => first[y * 1280 + x])), IsAccent); // 「引き継いで始める」
        var second = StaRunner.Run(() => Pixels(sites));
        // 選んだサイトのタブ。2026-12-15: 画面の名前のパンくずの段に入れた（前は次の段）
        Assert.Contains(Enumerable.Range(52, 28).SelectMany(y => Enumerable.Range(335, 45).Select(x => second[y * 1280 + x])), IsAccent);
        Assert.DoesNotContain(Enumerable.Range(285, 45).SelectMany(y => Enumerable.Range(264, 230).Select(x => second[y * 1280 + x])), IsAccent); // 案内はもう出ない
    }

    /// <summary>コミケモード（2026-12-15）を、左の一覧から通しで描く（一覧と配置図。サークル・配置図は架空。中身は ComikePageTests で確かめる）。</summary>
    [Fact]
    public void Comike_DrawsTheListAndTheMap()
    {
        var (list, map) = (Path.Combine(_tempDir, "comike-list.png"), Path.Combine(_tempDir, "comike-map.png"));
        StaRunner.Run(() =>
        {
            var options = new SnapshotOptions(list, 1280, 800, 1.0, Demo: true) { Page = ShellViewModel.ComikeLabel };
            SnapshotScenario.Run(options);
            SnapshotScenario.Run(options with { OutputPath = map, SettingsTab = "配置図" });
            return 0;
        });
        var (listPixels, mapPixels) = StaRunner.Run(() => (Pixels(list), Pixels(map)));
        // 中身の広さ（左の一覧・上の段を除く）に、どちらも色のあるものが並び、2 つの画面は大きく違う
        var area = Enumerable.Range(200, 560).SelectMany(y => Enumerable.Range(280, 960).Select(x => y * 1280 + x)).ToList();
        Assert.True(area.Select(i => listPixels[i]).Distinct().Count() > 200);
        Assert.True(area.Select(i => mapPixels[i]).Distinct().Count() > 200);
        Assert.True(area.Count(i => listPixels[i] != mapPixels[i]) > area.Count / 5);
    }

    /// <summary>
    /// ダウンロードの画面（2026-12-16 作り直し）を通しで描く。届いたものは色のついた絵、待っているものは色のない絵。取れなかったものは一覧にする。
    /// 中身は ArrivalTests で確かめる。
    /// </summary>
    [Fact]
    public void Downloads_DrawsTheWallAndTheProblems()
    {
        var (wall, problems) = (Path.Combine(_tempDir, "downloads.png"), Path.Combine(_tempDir, "downloads-problems.png"));
        StaRunner.Run(() =>
        {
            var options = new SnapshotOptions(wall, 1600, 1000, 1.0, Demo: true) { Page = "ダウンロード" };
            SnapshotScenario.Run(options);
            SnapshotScenario.Run(options with { OutputPath = problems, SettingsTab = "取れなかったもの" });
            return 0;
        });
        Assert.InRange(MediaShelf.App.Collect.Downloads.DownloadDay.Now() - DateTimeOffset.Now, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(1)); // 見本の時刻を残さない
        var (wallPixels, problemPixels) = StaRunner.Run(() => (Pixels(wall), Pixels(problems)));
        static bool IsColorful(uint p) => new[] { p >> 16 & 0xFF, p >> 8 & 0xFF, p & 0xFF } is var c && c.Max() - c.Min() > 70;
        double Colorful(uint[] pixels, int top, int height) =>
            Enumerable.Range(top, height).SelectMany(y => Enumerable.Range(250, 1210).Select(x => pixels[y * 1600 + x])).Average(p => IsColorful(p) ? 1.0 : 0);
        Assert.True(Colorful(wallPixels, 215, 155) > 0.5, "届いた絵に色がない"); // 1 段目: 全部届いた
        Assert.True(Colorful(wallPixels, 655, 185) < 0.05, "待っている絵に色がある"); // 3 段目: 全部待っている
        Assert.True(Colorful(problemPixels, 250, 600) < 0.05);
        Assert.Equal(0x2A2A2Du, problemPixels[293 * 1600 + 1000] & 0xFFFFFF); // 取れなかったものの 1 行目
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
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした（カードは y=92 から）
        const uint background = 0x202022;
        Assert.NotEqual(background, pixels[110 * 1280 + 760] & 0xFFFFFF);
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
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.Equal(0, Diff(140, 178));
        Assert.True(Diff(193, 326) > 200, "入れる先がメディアで絞られていない");
        Assert.True(Diff(55, 76) > 200, "グループのパンくずが出ていない");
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
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.Equal(0, Diff(0, 230, 42, 520));
        Assert.True(Diff(520, 1240, 92, 240) > 2000, "右の頭が「表示」の節に替わっていない");
        // 2026-11-30・12-15: ツールに「スマホから見る」「コミケモード」が入り、ツリーは 1 行ずつ下がった。2026-12-16:「タグ別」を外して 1 行上がった（メディアの行 y=532〜556・表示の行 y=582〜607）
        Assert.True(Diff(20, 220, 532, 557) > 200, "目次のメディアの印が外れていない");
        Assert.True(Diff(20, 220, 582, 608) > 200, "目次の表示に印が付いていない");
        Assert.True(Diff(320, 420, 55, 76) > 50, "帯の節の名前が替わっていない");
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
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.Equal(0, Diff(142, 176, 280, 900)); // 操作のボタン（帯が伸びて角丸は動くので左右を除く）
        Assert.True(Diff(182, 210, 320, 700) > 500, "見つかった先が描かれていない");
        Assert.True(Diff(146, 172, 940, 1140) > 20, "探す欄に言葉が描かれていない");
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
