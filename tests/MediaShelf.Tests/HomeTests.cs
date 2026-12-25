using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.57.0: ホーム（v0.58.0 からお気に入り・続きから・最近使った。最近追加はなくした）、設定の「ルート」、ガイドの章（メディア・要確認・フォルダー・一括命名）。
/// ファイル名はすべて架空。
/// </summary>
public sealed class HomeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public HomeTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private void Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
    }

    private void WriteBookZip(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var name in new[] { "001.jpg", "002.jpg" })
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write([1, 2, 3]);
        }
    }

    private void Library()
    {
        Write(@"10_video\架空の動画.mp4");
        Write(@"10_video\架空の見ていない動画.mp4");
        WriteBookZip(@"30_manga\架空のまんが.zip");
        Write(@"50_game\架空のゲーム\Game.exe");
        Write(@"60_picture\架空の絵.png"); // 画像は初期で隠すメディア
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    private MediaShelf.Core.Catalog.WorkSummary Work(string title) => _library.ListWorks().Single(w => w.Title == title);

    private ShellViewModel Shell()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        return shell;
    }

    /// <summary>
    /// 2026-12-23 ユーザー指定: サイドバーの色は見出しごとにまとめ（ライブラリ=青、集める=赤、作る=橙、イベント=緑、ツール=紫）、項目ごとに少しずつ変える。
    /// 画面を足したときに色を決め忘れると、灰色になってここで分かる。
    /// </summary>
    [Fact]
    public void SidebarColors_AreOneFamilyPerSection()
    {
        static double Hue(System.Windows.Media.Color c)
        {
            double r = c.R, g = c.G, b = c.B, max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
            var h = max == r ? (g - b) / (max - min) : max == g ? 2 + (b - r) / (max - min) : 4 + (r - g) / (max - min);
            return (h * 60 + 360) % 360;
        }
        var ranges = new Dictionary<string, (double From, double To)>
        {
            ["ライブラリ"] = (190, 235), ["イベント"] = (95, 145), ["作る"] = (15, 40), ["集める"] = (345, 370), ["ツール"] = (255, 305),
        };
        var navs = Shell().NavItems.Where(n => ranges.ContainsKey(n.Section) && !n.IsMedia).ToList();
        Assert.Equal(ranges.Keys, navs.Select(n => n.Section).Distinct());
        Assert.All(navs, n =>
        {
            var hue = Hue(MediaShelf.App.Views.NavTiles.DefaultColorOfScreen(n.Label));
            var (from, to) = ranges[n.Section];
            Assert.True(hue >= from && hue <= to || hue + 360 >= from && hue + 360 <= to, $"{n.Section} › {n.Label} の色相 {hue:0}");
        });
        Assert.Equal(navs.Count, navs.Select(n => MediaShelf.App.Views.NavTiles.DefaultColorOfScreen(n.Label)).Distinct().Count()); // 同じ色はない

        // 上から下へ、色相が同じ向きに 1 周より短く進む（虹の順。2026-12-23 ユーザー決定「サイドバーをもっと虹色になるように並べたい」）
        var hues = navs.Select(n => Hue(MediaShelf.App.Views.NavTiles.DefaultColorOfScreen(n.Label))).ToList();
        var steps = hues.Zip(hues.Skip(1), (above, below) => (above - below + 360) % 360).ToList();
        Assert.All(steps, step => Assert.InRange(step, 0.5, 90));
        Assert.InRange(steps.Sum(), 180, 359);
    }

    /// <summary>v0.60.0: 見出し「仕分け」（「整理」の下の「整理」をやめた）。準備中の「棚」は出さない。</summary>
    [Fact]
    public void Sidebar_HasNoDuplicateSectionName_AndNoUnfinishedShelf() => UiThread.Run(() =>
    {
        var items = Shell().NavItems;
        Assert.DoesNotContain(items, n => n.Label == "棚");
        Assert.DoesNotContain(items, n => n.Section == n.Label);
        // v1.8.0（2026-11-09 ユーザー指定）: [ホーム、フォルダー、受信箱、バックアップ、タグ] ライブラリ[すべて、メディア…] アプリ[ガイド、設定]
        // 見出し「仕分け」と整理の画面はなくした（要確認は受信箱の中のタブ）。v1.12.0（2026-11-10 ユーザー希望）: バックアップの下に「重複」
        var shell = Shell();
        var shown = shell.NavView.Cast<NavItem>().ToList();
        // v1.12.0（2026-11-10 ユーザー指定）: 受信箱は「新着の整理」に名前を変え、バックアップと重複はホームの中のタブ
        // 2026-11-11 ユーザー指定「ライブラリセクションをすべて、メディア別、作者別、タグ別としてまとめて。ツールはバックアップと重複と新着の整理」
        // 「全ては消してフォルダを持ってこよう」: メディアは左の一覧に出さない
        Assert.Equal(["ホーム"], shell.HomeNavs.Select(n => n.Label)); // 2026-12-17: ホームの下にお気に入りが入るので、別の一覧
        Assert.DoesNotContain(shown, n => n.Section == "");
        // 2026-12-16 ユーザー「タグ別の画面がいらないかもしれん。使ったことないから」: タグの一覧は、設定の「タグ」から開く
        Assert.Equal(["フォルダー", "メディア別", "作者別", "おすすめ", "コレクション"], shown.Where(n => n.Section == "ライブラリ").Select(n => n.Label));
        // 2026-11-30 ユーザー「スマホから見るはツールに組み込んで」: 重複の上に「スマホから見る」。2026-12-15 ユーザー「できればコミケモードが欲しいんだ。ツールあたりに」
        Assert.Equal(["お手入れ", "スマホから見る", "データの救出", "記録", "はじめの準備（試し）"], shown.Where(n => n.Section == "ツール").Select(n => n.Label));
        Assert.DoesNotContain(shown, n => n.IsMedia);
        // MediaPick の統合の段階3: 「集める」の欄（サイト、ダウンロード）
        Assert.Equal(["サイト", "新着の整理"], shown.Where(n => n.Section == "集める").Select(n => n.Label)); // 2026-12-17 ユーザー指定「新着の整理は集めるの３つ目に」
        Assert.All(shown.Where(n => n.Section == "集める"), n => Assert.Equal(n.Label != "新着の整理", n.IsCollect)); // 新着の整理は、ライブラリの一覧の画面のまま
        Assert.Equal(["設定"], shell.FooterNavs.Select(n => n.Label)); // 2026-11-11 ガイドは削除
        // 2026-12-16: Kiln を統合した「作る」の欄。GPU の温度・生成のコツは、生成の画面から開く
        Assert.Equal(["生成", "生成結果", "プロンプト", "モデル", "AIのサイト"], shown.Where(n => n.Section == "作る").Select(n => n.Label));
        Assert.Equal(["ライブラリ", "イベント", "作る", "集める", "ツール"], shown.Select(n => n.Section).Distinct());
        Assert.DoesNotContain(items, n => n.Section == "仕分け"); // v1.12.0: 前の「整理」の画面はなくしたまま
        Assert.DoesNotContain(items, n => n.Label == "一括命名");
        return Task.CompletedTask;
    });

    /// <summary>
    /// v0.66.0: 要確認は受信箱の中のタブ（v0.69.0: 一括命名はなくした）。タブを選んでも左の一覧と見出しは持ち主のまま。
    /// 左の一覧の持ち主をもう一度選んでもタブは変えない（一覧の作り直しで選び直されるため）。ホームのリンクからタブも開ける。
    /// </summary>
    [Fact]
    public void ReviewAndNaming_AreTabsInsideInboxAndOrganize() => UiThread.Run(() =>
    {
        var shell = Shell();
        NavItem Nav(string label) => shell.NavItems.Single(n => n.Label == label);

        shell.SelectedNav = Nav("新着の整理");
        Assert.True(shell.HasPageTabs);
        Assert.Equal(["新しく入った作品", "要確認"], shell.PageTabs.Select(t => t.Text));
        Assert.Same(Nav("新着の整理"), shell.SelectedPageTab!.Nav);

        shell.SelectedPageTab = shell.PageTabs[1];
        Assert.Equal("要確認", shell.SelectedNav.Label);
        Assert.Same(Nav("新着の整理"), shell.SidebarNav);
        shell.SidebarNav = Nav("新着の整理"); // 同じ持ち主: タブはそのまま
        Assert.Equal("要確認", shell.SelectedNav.Label);

        shell.SelectedNav = Nav("バックアップ");
        Assert.True(shell.IsBackupPage);
        Assert.False(shell.HasPageTabs); // 2026-11-10: バックアップは左の一覧の項目に戻した（ホームのタブはやめた）
        Assert.Same(Nav("お手入れ"), shell.SidebarNav); // 2026-12-16: お手入れの中
        shell.ReturnToSidebarItem(Nav("お手入れ"));
        Assert.True(shell.IsCarePage);

        shell.SidebarNav = Nav("メディア別");
        Assert.False(shell.HasPageTabs);
        Assert.Empty(shell.PageTabs);

        // 2026-11-11: メディアは左の一覧に出さない。メディアを開いているあいだは「メディア別」を選んで見せ、押すとメディアのカードへ戻る
        var media = shell.NavItems.First(n => n.IsMedia && !n.Media!.Hidden);
        shell.SelectedNav = media;
        Assert.Same(Nav("メディア別"), shell.SidebarNav);
        Assert.Same(media, shell.PageTitleNav);
        shell.ReturnToSidebarItem(Nav("メディア別"));
        Assert.Same(Nav("メディア別"), shell.SelectedNav);
        shell.ReturnToSidebarItem(Nav("バックアップ")); // 選ばれていない項目は、ふつうの選び直しに任せる
        Assert.Same(Nav("メディア別"), shell.SelectedNav);

        shell.OpenHomeLinkCommand.Execute("要確認");
        Assert.Equal("要確認", shell.SelectedNav.Label);
        Assert.Same(Nav("新着の整理"), shell.SidebarNav);
        return Task.CompletedTask;
    });

    /// <summary>v0.66.0: 受信箱・要確認のタブには件数を出す（作品があるとき）。</summary>
    [Fact]
    public void InboxTabs_ShowCounts() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "新着の整理");
        Assert.Equal(["新しく入った作品  0", "要確認  0"], shell.PageTabs.Select(t => t.Text));
        return Task.CompletedTask;
    });

    /// <summary>v0.60.0: 詳細（リスト）の見出しを押すとその列で並べ替え、同じ列をもう一度押すと向きが逆になる。</summary>
    [Fact]
    public void HeaderClick_SortsByThatColumn_AndTogglesDirection() => UiThread.Run(() =>
    {
        var shell = Shell();
        shell.SortByHeaderCommand.Execute(SortBy.Size);
        Assert.Equal((SortBy.Size, false), (shell.SortBy, shell.SortDescending));
        shell.SortByHeaderCommand.Execute(SortBy.Size);
        Assert.Equal((SortBy.Size, true), (shell.SortBy, shell.SortDescending));
        shell.SortByHeaderCommand.Execute(SortBy.Name);
        Assert.Equal((SortBy.Name, false), (shell.SortBy, shell.SortDescending));
        return Task.CompletedTask;
    });

    private static HomeCard Card(ShellViewModel shell, string page) => shell.Home.Cards.Single(c => c.Page == page);

    /// <summary>起動では読み込む前にホームへ切り替え、重い「すべて」の一覧を作らない。ホームに作品は並ばない。</summary>
    [Fact]
    public void Startup_OpensHomeBeforeLoading_AndBuildsNoList() => UiThread.Run(async () =>
    {
        Library();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.ShowHome();
        await shell.Home.Loading;
        Assert.Equal("…", Card(shell, "新着の整理").Title); // まだ読んでいないのに「0 件」「ようこそ」と出さない
        Assert.False(shell.IsHomeWelcome);

        await shell.ReloadAsync();
        await shell.Home.Loading;

        Assert.True(shell.IsHomePage);
        Assert.False(shell.IsHomeWelcome);
        Assert.Empty(shell.Works);
        Assert.Equal(("0 件", "新着はありません"), (Card(shell, "新着の整理").Title, Card(shell, "新着の整理").Detail));
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        Assert.NotEmpty(shell.Works);
        shell.ShowHome();
        Assert.Empty(shell.Works);
    });

    /// <summary>よく使う画面のアイコンとカードは、押すとその画面へ移る（どれも左の一覧から行ける画面の名前）。</summary>
    [Fact]
    public void IconsAndCards_OpenTheirPage() => UiThread.Run(() =>
    {
        var shell = Shell();
        shell.ShowHome();
        Assert.Equal(["作者別", "即売会", "撮影会", "お役立ち情報", "生成", "サイト", "新着の整理", "お手入れ", "記録"], shell.Home.Shortcuts.Select(n => n.Label));
        Assert.Equal(["生成結果", "新着の整理", "ダウンロード", "バックアップ"], shell.Home.Cards.Select(c => c.Page));
        foreach (var label in shell.Home.Shortcuts.Select(n => n.Label).Concat(shell.Home.Cards.Select(c => c.Page)).Append("要確認"))
        {
            shell.ShowHome();
            shell.OpenHomeLinkCommand.Execute(label);
            Assert.Equal(label == "ダウンロード" ? "サイト" : label, shell.SelectedNav.Label); // ダウンロードは、サイトの右の欄
        }
        return Task.CompletedTask;
    });

    /// <summary>よく使う画面のアイコンは、1 段に入らなければ、どの段もなるべく同じ数にして真ん中に並べる。</summary>
    [Theory]
    [InlineData(9, 1000, "9")]
    [InlineData(9, 736, "5 4")]
    [InlineData(9, 330, "3 3 3")]
    [InlineData(10, 440, "4 3 3")]
    [InlineData(2, 60, "1 1")]
    public void Icons_FillTheRowsEvenly(int count, double width, string expected) => UiThread.Run(() =>
    {
        var panel = new App.Views.EvenRows();
        for (var i = 0; i < count; i++)
            panel.Children.Add(new System.Windows.Controls.Border { Width = 108, Height = 100 });
        UiThread.Layout(panel, width, 600);
        var places = panel.Children.Cast<System.Windows.UIElement>().Select(c => c.TranslatePoint(default, panel)).GroupBy(p => p.Y).ToList();
        Assert.Equal(expected, string.Join(' ', places.Select(r => r.Count())));
        if (width >= 108)
            Assert.All(places, r => Assert.Equal(width, r.Min(p => p.X) + r.Max(p => p.X) + 108, 1)); // 左右の余りが同じ
        return Task.CompletedTask;
    });

    /// <summary>アイコンもカードも、左の一覧の見出しと同じ色の順（青 → 緑 → 橙 → 赤 → 紫）に並び、色のないカードはない（2026-12-25 ユーザー指定）。</summary>
    [Fact]
    public void Colours_GoInTheOrderOfTheSidebar()
    {
        string[] cards = [ShellViewModel.SeriesCandidatesLabel, ShellViewModel.DlsiteCandidatesLabel, ShellViewModel.EventNewsLabel, ShellViewModel.AlbumsLabel, ShellViewModel.ShootNewsLabel,
            ShellViewModel.ResultsLabel, ShellViewModel.NewReleasesLabel, "新着の整理", ShellViewModel.DownloadsLabel, ShellViewModel.ShopNewsLabel, ShellViewModel.BackupLabel];
        Assert.Equal(cards, cards.Reverse().OrderBy(App.Views.NavTiles.RainbowOrder));
        Assert.All(cards, c => Assert.True(App.Views.NavTiles.RainbowOrder(c) < 360, c));
        string[] sections = ["フォルダー", "コレクション", "即売会", "お役立ち情報", "生成", "モデル", "サイト", "お手入れ", "記録"];
        Assert.Equal(sections, sections.Reverse().OrderBy(App.Views.NavTiles.RainbowOrder));
        Assert.Equal(360, App.Views.NavTiles.RainbowOrder("設定")); // 灰色は最後
    }

    [Fact]
    public void EmptyLibrary_HomeWelcomes() => UiThread.Run(async () =>
    {
        var shell = Shell();
        shell.ShowHome();
        await shell.Home.Loading;

        Assert.True(shell.IsHomeWelcome);
        Assert.True(shell.HasNoRoots);
    });

    /// <summary>ホームの検索欄: 探す窓を「今のタブで開く」形で出し、画面・作者・タグ・作品を探せる。</summary>
    [Fact]
    public void Search_FindsPagesAndTags_InTheSameTab() => UiThread.Run(() =>
    {
        Library();
        _library.SetTagsForWorks([Work("架空の動画")], ["架空のタグ"], []);
        var shell = Shell();
        shell.ShowHome();
        shell.OpenHomeSearchCommand.Execute(null);
        Assert.Equal((true, true, ""), (shell.IsPaletteOpen, shell.PaletteInPlace, shell.PaletteText));

        shell.PaletteText = "架空のタグ";
        Assert.Equal(["タグ", "検索"], shell.PaletteRows.Where(r => r.Hint is "タグ" or "検索").Select(r => r.Hint));
        shell.RunPalette(other: false);
        Assert.True(shell.IsTagView);
        Assert.Equal(["架空の動画"], shell.Works.Select(w => w.Title));
        Assert.Single(shell.ScreenTabs);
        return Task.CompletedTask;
    });

    /// <summary>カードの文。読めない間は「…」、手当てが要るものだけ目立たせる。</summary>
    [Fact]
    public void Cards_SayWhatIsWaiting()
    {
        var now = new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Local);
        string[] Say(HomeNumbers n, string? running = null) =>
            [.. HomeViewModel.Describe(n, running, now.ToUniversalTime()).Select(c => $"{c.Title}／{c.Detail}{(c.NeedsAttention ? "！" : "")}")];
        BackupRun Run(DateTime at, string state = BackupRun.Done) => new(at.ToUniversalTime(), state);

        Assert.Equal(["…／新着を整理する", "…／ダウンロードを見る", "…／選んでいない生成結果", "…／バックアップ"], Say(HomeNumbers.Unknown));
        Assert.Equal(["1,024 件／新着を整理する", "保存中 3 件／取れなかったもの 2 件！", "18 枚／選んでいない生成結果", "今日 3:10／バックアップは済んでいます"],
            Say(new(1024, (3, 2), 18, [Run(now.Date.AddHours(3).AddMinutes(10)), Run(now.AddDays(-3))])));

        string Backup(params BackupRun?[] runs) => Say(new(0, (0, 0), 0, runs))[3];
        Assert.Equal("未設定／バックアップ先を決めてください！", Backup());
        Assert.Equal("まだです／バックアップをまだしていません！", Backup(null, null));
        Assert.Equal("昨日 12:00／1 組がまだです！", Backup(Run(now.AddDays(-1)), null));
        Assert.Equal("12/10 12:00／前回は途中までです！", Backup(Run(now.AddDays(-7), BackupRun.Partial)));
        Assert.Equal("11/17 12:00／30 日行っていません！", Backup(Run(now.AddDays(-30))));
        Assert.Equal("実行中 45%／バックアップしています", Say(HomeNumbers.Unknown, "45%")[3]);
        Assert.Equal("2025/12/17", HomeViewModel.DescribeTime(now.AddYears(-1), now));
    }

    /// <summary>ダウンロードの数は、保存待ち・処理中と、取れなかったもの（エラーと取得できない）に分けて数える。</summary>
    [Fact]
    public void DownloadCounts_SplitWaitingAndFailed()
    {
        var store = new MediaShelf.Collecting.Store(_temp.Combine("collect.db"));
        Assert.Equal((0, 0), store.CountDownloads());
        store.AddQueued("pixiv", "1", "https://example.com/1", "架空 1");
        store.AddQueued("pixiv", "2", "https://example.com/2", "架空 2");
        store.RecordQueuedFailure("pixiv", "3", "https://example.com/3", "架空 3", null, "エラー");
        store.RecordUnavailable("pixiv", "4", "架空 4", null, null, "削除されています");
        Assert.Equal((2, 2), store.CountDownloads());
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Fact]
    public void SettingsRoots_ShowPathAndWorkCount()
    {
        Library();
        var shell = Shell();

        var root = Assert.Single(shell.Roots);
        Assert.Equal((_rootPath, 5, "5 作品", ""), (root.Path, root.WorkCount, root.WorkCountText, root.StateLabel));
        Assert.False(shell.HasNoRoots);
    }

    [Fact]
    public void Sidebar_NoLongerListsRoots()
    {
        var xaml = ShellXaml.Read();
        var sidebar = xaml[..xaml.IndexOf("ItemsSource=\"{Binding NavView}\"", StringComparison.Ordinal)];

        Assert.DoesNotContain("{Binding Roots}", sidebar);
        Assert.DoesNotContain("{Binding Roots}", xaml); // v0.62.0: 設定の「登録したフォルダー」もなくした（足したフォルダーは裏で登録する）
    }


    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
