using System.IO;
using System.IO.Compression;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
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

    private static IReadOnlyList<string> Titles(ShellViewModel shell, string section) =>
        shell.HomeSections.Single(s => s.Title == section).Works.Select(w => w.Title).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Activity_CombinesResumePositionsAndPlayTime()
    {
        Library();
        var video = Work("架空の動画");
        var game = Work("架空のゲーム");
        _library.SaveProgress(video, 0, 60_000);
        _library.AddPlayTime(game, TimeSpan.FromMinutes(5));

        var activity = _library.ListActivity();

        Assert.Equal(new[] { game.Id, video.Id }.Order(StringComparer.Ordinal), activity.Select(a => a.WorkId).Order(StringComparer.Ordinal));
        Assert.True(activity.Single(a => a.WorkId == video.Id).IsInProgress);
        Assert.False(activity.Single(a => a.WorkId == game.Id).IsInProgress); // ゲームは位置がない
        Assert.Equal(2, _library.ListActivity(limit: 2).Count);
        Assert.Single(_library.ListActivity(limit: 1));
    }

    [Fact]
    public void Home_ShowsResumeRecentFavoritesAndRecentlyUsed() => UiThread.Run(async () =>
    {
        Library();
        _library.SaveProgress(Work("架空の動画"), 0, 754_000);
        _library.SaveProgress(Work("架空のまんが"), 12, null);
        _library.AddPlayTime(Work("架空のゲーム"), TimeSpan.FromMinutes(3));
        _library.SaveProgress(Work("架空の見ていない動画"), 0, 0); // 開いただけ（最初の位置）
        _library.SetFavorite([Work("架空のまんが")], true);
        var shell = Shell();
        shell.SetMediaShown(BuiltinMedia.Game, true); // ゲームは初期で隠すメディア

        shell.ShowHome();
        await shell.WhenHomeLoaded();

        Assert.True(shell.IsHomePage);
        Assert.False(shell.IsPlaceholderPage);
        Assert.Equal(["お気に入り", "続きから", "最近使った"], shell.HomeSections.Select(s => s.Title)); // v0.58.0: お気に入りが一番上、最近追加なし
        Assert.Equal(["架空のまんが", "架空の動画"], Titles(shell, "続きから"));
        Assert.Equal(["架空のゲーム", "架空の見ていない動画"], Titles(shell, "最近使った")); // 続きからに出したものは重ねない
        Assert.Equal(["架空のまんが"], Titles(shell, "お気に入り"));
        Assert.DoesNotContain(shell.HomeSections.SelectMany(s => s.Works), w => w.Title == "架空の絵");
        // v0.78.0: 作品の数は「すべて」と同じ（隠した画像の 1 件は数えない。前は 5）
        Assert.Equal([("作品", 4), ("新着の整理", 0), ("要確認", 0), ("お気に入り", 1)], shell.HomeStats.Select(s => (s.Label, s.Count)));

        // カードは一覧と同じ: 右クリックで選び、その作品に操作できる
        var manga = shell.HomeSections[0].Works.Single(w => w.Title == "架空のまんが");
        Assert.Contains(manga, shell.Works);
        shell.ContextSelectCommand.Execute(manga);
        Assert.Equal([manga], shell.SelectedWorks);
    });

    /// <summary>v0.60.0: 続きからのカードに、どこまで進んだかを出す。ホームを離れたら消す（ほかの一覧には出さない）。</summary>
    [Fact]
    public void Home_ResumeCards_ShowHowFarYouGot_OnlyOnTheHomePage() => UiThread.Run(async () =>
    {
        Library();
        _library.SaveProgress(Work("架空の動画"), 0, 754_000);
        _library.SaveProgress(Work("架空のまんが"), 12, null);
        var shell = Shell();

        shell.ShowHome();
        await shell.WhenHomeLoaded();

        var resume = shell.HomeSections.Single(s => s.Title == "続きから").Works;
        Assert.Equal("12:34 から", resume.Single(w => w.Title == "架空の動画").ResumeText);
        Assert.Equal("13 ページ目 から", resume.Single(w => w.Title == "架空のまんが").ResumeText);

        shell.SelectedNav = shell.NavItems.First(n => n.Label == "すべて");
        Assert.All(resume, w => Assert.Equal("", w.ResumeText));
    });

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
        Assert.Equal(["ホーム", "フォルダー", "新着の整理"], shown.Where(n => n.Section == "").Select(n => n.Label));
        Assert.Equal("すべて", shown.First(n => n.Section == "ライブラリ").Label);
        // 2026-11-10 ユーザー指定「バックアップ・重複はサイドバーに出そう。サイドバーがごちゃついてるので直して」: 見出し「ツール」、ガイドと設定は下の段
        Assert.Equal(["作者", "タグ", "バックアップ", "重複"], shown.Where(n => n.Section == "ツール").Select(n => n.Label)); // 2026-11-10 ユーザー指定「タグもツールに移してほしい」
        Assert.Equal(["ガイド", "設定"], shell.FooterNavs.Select(n => n.Label));
        Assert.Equal(["", "ライブラリ", "ツール"], shown.Select(n => n.Section).Distinct());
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
        Assert.Same(Nav("バックアップ"), shell.SidebarNav);

        shell.SidebarNav = Nav("すべて");
        Assert.False(shell.HasPageTabs);
        Assert.Empty(shell.PageTabs);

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

    [Fact]
    public void Home_ShowsHiddenMediaWorks_OnceTheMediaIsShown() => UiThread.Run(async () =>
    {
        Library();
        _library.SetFavorite([Work("架空の絵")], true);
        var shell = Shell();
        shell.ShowHome();
        await shell.WhenHomeLoaded();
        Assert.DoesNotContain("架空の絵", Titles(shell, "お気に入り")); // 画像は初期で隠すメディア

        shell.SetMediaShown(BuiltinMedia.Image, true);
        await shell.WhenHomeLoaded();

        Assert.Contains("架空の絵", Titles(shell, "お気に入り"));
    });

    [Fact]
    public void Startup_OpensHomeBeforeLoading_AndDoesNotBuildAllWorks() => UiThread.Run(async () =>
    {
        // v0.58.0: 起動では読み込む前にホームへ切り替え、重い「すべて」の一覧を作らない
        Library();
        _library.SetFavorite([Work("架空の動画")], true);
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.ShowHome();
        await shell.ReloadAsync();
        await shell.WhenHomeLoaded();

        Assert.True(shell.IsHomePage);
        Assert.Equal(["架空の動画"], shell.Works.Select(w => w.Title)); // 一覧はホームに出した作品だけ
        Assert.Equal(["架空の動画"], Titles(shell, "お気に入り"));
    });

    [Fact]
    public void HomeXaml_HasGuideButton()
    {
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        var home = xaml[xaml.IndexOf("x:Name=\"Home\"", StringComparison.Ordinal)..];
        var button = home[home.IndexOf("x:Name=\"HomeGuide\"", StringComparison.Ordinal)..];
        Assert.Contains("CommandParameter=\"ガイド\"", button[..400]);
        Assert.Contains("ガイドを見る", button[..1200]);
    }

    [Fact]
    public void HomeLinks_OpenThePage_FavoritesOpenAllWorksFilteredToFavorites() => UiThread.Run(async () =>
    {
        Library();
        _library.SetFavorite([Work("架空の動画")], true);
        var shell = Shell();
        shell.ShowHome();
        await shell.WhenHomeLoaded();

        shell.OpenHomeLinkCommand.Execute("favorites");
        Assert.Equal("すべて", shell.SelectedNav.Label);
        Assert.True(shell.FavoritesOnly);
        Assert.Equal(["架空の動画"], shell.Works.Select(w => w.Title));

        shell.OpenHomeLinkCommand.Execute("要確認");
        Assert.Equal("要確認", shell.SelectedNav.Label);

        shell.OpenHomeLinkCommand.Execute("ガイド"); // v0.58.0: ホームの「ガイドを見る」
        Assert.True(shell.IsGuidePage);
    });

    [Fact]
    public void EmptyLibrary_HomeWelcomes() => UiThread.Run(async () =>
    {
        var shell = Shell();
        shell.ShowHome();
        await shell.WhenHomeLoaded();

        Assert.True(shell.IsHomeWelcome);
        Assert.All(shell.HomeSections, s => Assert.True(s.IsEmpty));
        Assert.True(shell.HasNoRoots);
    });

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
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        var sidebar = xaml[..xaml.IndexOf("<ListBox ItemsSource=\"{Binding NavView}\"", StringComparison.Ordinal)];

        Assert.DoesNotContain("{Binding Roots}", sidebar);
        Assert.DoesNotContain("{Binding Roots}", xaml); // v0.62.0: 設定の「登録したフォルダー」もなくした（足したフォルダーは裏で登録する）
    }

    [Fact]
    public void GuideSections_GroupTheChapters()
    {
        // v0.57.1: 「[部] 名前」から次の部までの章をまとめる。部の前の章・部のない文面は空
        var chapters = GuideDocument.Parse("""
            # 前
            本文
            [部] 一の部
            部の直後の本文は読まない
            # 一
            本文
            # 二
            本文
            [部] 二の部
            # 三
            本文
            """);

        Assert.Equal([("前", ""), ("一", "一の部"), ("二", "一の部"), ("三", "二の部")], chapters.Select(c => (c.Title, c.Section)));
        Assert.Equal(["本文"], chapters[0].Blocks.Select(b => b.Text)); // 部の見出しで前の章を閉じる
        Assert.All(GuideDocument.Parse("# 一\n本文"), c => Assert.Equal("", c.Section));

        var guide = GuideDocument.Load(null);
        Assert.Equal(["はじめる", "見る", "整理する", "守る"], guide.Select(c => c.Section).Distinct());
        Assert.All(guide, c => Assert.NotEqual("", c.Section));
        Assert.Equal(["新着の整理"], guide.Where(c => c.Section == "整理する").Select(c => c.Title));
        // 部ごとに続けて並ぶ（見出しが 2 回出ない）
        Assert.Equal(guide.Select(c => c.Section).Distinct().Count(), guide.Select((c, i) => i == 0 || guide[i - 1].Section != c.Section).Count(b => b));
    }

    [Fact]
    public void GuideChapterList_IsGroupedBySection() => UiThread.Run(() =>
    {
        var shell = Shell();
        var groups = shell.GuideChapterView.Groups!.Cast<System.Windows.Data.CollectionViewGroup>().ToList();

        Assert.Equal(["はじめる", "見る", "整理する", "守る"], groups.Select(g => (string)g.Name));
        Assert.Equal(shell.GuideChapters.Count, groups.Sum(g => g.ItemCount));
        shell.OpenGuide(4); // v0.74.0: 8 章に絞った（v0.76.0 で 7 章）
        Assert.Equal(("新着の整理", "整理する"), (shell.SelectedGuideChapter!.Title, shell.SelectedGuideChapter.Section));
        return Task.CompletedTask;
    });


    /// <summary>v0.74.0（2026-11-05 ユーザー希望「ガイドがまだ煩雑」「初期設定の手伝いは消して」）: 8 章・1 章に図 1〜2 つ＋一言（v0.76.0 で 7 章。v1.12.0 で保管とバックアップと重複を分けて 7 章）。</summary>
    [Fact]
    public void Guide_IsShort_AndCoversEachPage()
    {
        var chapters = GuideDocument.Load(null);
        var titles = chapters.Select(c => c.Title).ToList();

        Assert.Equal(["はじめに", "フォルダーと名前", "作品のまとめ方とグループ", "開く", "新着の整理", "保管", "バックアップと重複"], titles);
        Assert.DoesNotContain(chapters.SelectMany(c => c.Blocks), b => b.Text.Contains("初期設定", StringComparison.Ordinal));
        Assert.DoesNotContain(chapters.SelectMany(c => c.Blocks), b => b.Text.Contains("一括命名", StringComparison.Ordinal)
            || b.Text.Contains("サイドバーの項目", StringComparison.Ordinal) || b.Text.Contains("見出しを畳んで", StringComparison.Ordinal));
        Assert.All(chapters, c =>
        {
            var figures = c.Blocks.Count(b => b.Rows.Count > 0 || b.Panels.Count > 0);
            Assert.InRange(figures, 1, 4);
            Assert.True(c.Blocks.Count(b => b.Kind is GuideBlockKind.Paragraph or GuideBlockKind.Bullet) <= 2, c.Title); // 文は一言
        });
        string Text(string title) => string.Join("\n", chapters.Single(c => c.Title == title).Blocks
            .SelectMany(b => b.Rows.SelectMany(r => r.Cells.Select(x => x.Text).Append(r.Text)).Append(b.Text)));
        Assert.Contains("＋ フォルダーを足す…", Text("はじめに")); // 初期設定の手伝いの代わりに、フォルダーの足し方
        Assert.Contains("いちばん上のフォルダー", Text("作品のまとめ方とグループ"));
        Assert.Contains("ファンサイト（投稿ごと）", Text("作品のまとめ方とグループ"));
        Assert.Contains("要確認", Text("新着の整理"));
        // v1.12.0（2026-11-10 ユーザー希望「ガイドを今一度整理してほしい」）: 左の一覧の並び（ツール・左下）と、重複の探し方
        Assert.Contains("ツール", Text("はじめに"));
        Assert.Contains("左下の「設定」→「メディア」", Text("はじめに"));
        Assert.Contains("重複を探す", Text("バックアップと重複"));
        Assert.DoesNotContain(chapters.SelectMany(c => c.Blocks), b => b.Text.Contains("のタブで", StringComparison.Ordinal) && b.Text.Contains("重複", StringComparison.Ordinal));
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
