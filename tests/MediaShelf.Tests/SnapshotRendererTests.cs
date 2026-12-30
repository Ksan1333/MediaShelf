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

    /// <summary>画面のタブを描く（窓のいちばん上に横）。足した分だけ並び、今のタブだけが、下の段と同じ色でつながる。</summary>
    [Fact]
    public void ScreenTabs_AreDrawnOnTop()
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

        // タブは左から幅 190。文字の下（y=37）の地を、下の段（y=45）と比べる
        static bool IsActive(uint[] pixels, int tab) => Enumerable.Range(20 + 190 * tab, 150).All(x => pixels[37 * 1280 + x] == pixels[45 * 1280 + x]);
        Assert.Equal((true, false), (IsActive(onePixels, 0), IsActive(onePixels, 1)));
        Assert.Equal((true, false, false), (IsActive(threePixels, 0), IsActive(threePixels, 1), IsActive(threePixels, 2))); // 今のタブだけ
        Assert.False(Enumerable.Range(400, 150).SelectMany(x => Enumerable.Range(10, 30).Select(y => y * 1280 + x)).All(i => onePixels[i] == threePixels[i])); // 3 つ目のタブの題名
    }

    /// <summary>
    /// MediaPick の統合の段階3: 集めるの画面。引き継ぐ前は案内と主のボタン、引き継いだあとはサイトのタブ（選んだものに色が付く）が出る。色は集めるのさし色。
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
        var accent = PageColor.Of("サイト");
        bool IsAccent(uint p) => (p & 0xFFFFFF) == accent;
        var first = StaRunner.Run(() => Pixels(welcome));
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、中身が下がった
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.Contains(Enumerable.Range(338, 45).SelectMany(y => Enumerable.Range(264, 230).Select(x => first[y * 1280 + x])), IsAccent); // 「引き継いで始める」
        var second = StaRunner.Run(() => Pixels(sites));
        // 選んだサイトの札（上の段のすぐ下の帯）
        Assert.Contains(Enumerable.Range(140, 55).SelectMany(y => Enumerable.Range(335, 45).Select(x => second[y * 1280 + x])), IsAccent);
        Assert.DoesNotContain(Enumerable.Range(338, 45).SelectMany(y => Enumerable.Range(264, 230).Select(x => second[y * 1280 + x])), IsAccent); // 案内はもう出ない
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
    /// サイトの右のダウンロードの欄を通しで描く。届いたものは色のついた絵、待っているものは色のない絵。取れなかったものは一覧にする。
    /// 中身は ArrivalTests で確かめる。
    /// </summary>
    [Fact]
    public void Downloads_DrawsTheWallAndTheProblems()
    {
        var (wall, problems) = (Path.Combine(_tempDir, "downloads.png"), Path.Combine(_tempDir, "downloads-problems.png"));
        StaRunner.Run(() =>
        {
            var options = new SnapshotOptions(wall, 1600, 1900, 1.0, Demo: true) { Page = "ダウンロード" };
            SnapshotScenario.Run(options);
            SnapshotScenario.Run(options with { OutputPath = problems, SettingsTab = "取れなかったもの" });
            return 0;
        });
        Assert.InRange(MediaShelf.App.Collect.Downloads.DownloadDay.Now() - DateTimeOffset.Now, TimeSpan.FromMinutes(-1), TimeSpan.FromMinutes(1)); // 見本の時刻を残さない
        var (wallPixels, problemPixels) = StaRunner.Run(() => (Pixels(wall), Pixels(problems)));
        static bool IsColorful(uint p) => new[] { p >> 16 & 0xFF, p >> 8 & 0xFF, p & 0xFF } is var c && c.Max() - c.Min() > 70;
        double Colorful(uint[] pixels, int top, int height) =>
            Enumerable.Range(top, height).SelectMany(y => Enumerable.Range(1180, 375).Select(x => pixels[y * 1600 + x])).Average(p => IsColorful(p) ? 1.0 : 0);
        // 2026-12-22: 画面をやめ、サイトの右の欄にした（x は 1174 から 1562）
        Assert.True(Colorful(wallPixels, 450, 125) > 0.5, "届いた絵に色がない"); // 1 段目: 全部届いた
        Assert.True(Colorful(wallPixels, 1625, 215) < 0.05, "待っている絵に色がある"); // 7 段目: 全部待っている
        Assert.True(Colorful(problemPixels, 490, 460) < 0.05);
        Assert.Equal(0x2A2A2Du, problemPixels[500 * 1600 + 1500] & 0xFFFFFF); // 取れなかったものの 1 行目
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
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした。2026-12-17: 上の段が 2 段になった（カードは y=145 から）
        const uint background = 0x202022;
        Assert.NotEqual(background, pixels[163 * 1280 + 760] & 0xFFFFFF);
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
        Assert.Equal(0, Diff(193, 231));
        Assert.True(Diff(246, 379) > 200, "入れる先がメディアで絞られていない");
        Assert.True(Diff(55, 76) > 200, "グループのパンくずが出ていない");
    }

    /// <summary>
    /// 設定は左に目次、右に選んだ節だけ。目次で「表示」を選ぶと、右の頭が「表示」の節に替わり、目次の印（1 行目のメディア・2 行目の表示）と
    /// アドレスバーの節の名前も動く。サイドバー（x&lt;230）は同じ。
    /// </summary>
    [Fact]
    public void Settings_TocShowsTheChosenSection()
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
        Assert.Equal(0, Diff(0, 230, 135, 790));
        Assert.True(Diff(430, 1240, 145, 293) > 2000, "右の頭が「表示」の節に替わっていない");
        // 2026-12-17: 目次はサイドバーから画面の中の左（x=250〜420）へ移した
        // 2026-12-19: 先頭に「機能」が増えて、1 行（25px）下がった
        Assert.Equal(0, Diff(250, 420, 156, 181));
        Assert.True(Diff(250, 420, 182, 207) > 200, "目次のメディアの印が外れていない");
        Assert.True(Diff(250, 420, 208, 232) > 200, "目次の表示に印が付いていない");
        Assert.True(Diff(290, 420, 55, 76) > 50, "帯の節の名前が替わっていない");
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
        Assert.Equal(0, Diff(195, 229, 280, 900)); // 操作のボタン（帯が伸びて角丸は動くので左右を除く）
        Assert.True(Diff(235, 263, 320, 700) > 500, "見つかった先が描かれていない");
        Assert.True(Diff(199, 225, 940, 1140) > 20, "探す欄に言葉が描かれていない");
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
