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
        Assert.Equal([("作品", 5), ("受信箱", 0), ("要確認", 0), ("お気に入り", 1)], shell.HomeStats.Select(s => (s.Label, s.Count)));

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
        // v0.66.0: 左の一覧の仕分けは 受信箱 と 整理 の 2 つ（要確認はその中のタブ）。v0.69.0: 一括命名はなくし、フォルダーはホームの下（見出しなし）
        var shell = Shell();
        Assert.Equal(["受信箱", "整理"], shell.NavView.Cast<NavItem>().Where(n => n.Section == "仕分け").Select(n => n.Label));
        Assert.Equal(["ホーム", "フォルダー"], shell.NavView.Cast<NavItem>().Where(n => n.Section == "").Select(n => n.Label));
        Assert.Equal("すべて", shell.NavView.Cast<NavItem>().First(n => n.Section == "ライブラリ").Label);
        Assert.Equal(["受信箱", "要確認", "整理"], items.Where(n => n.Section == "仕分け").Select(n => n.Label));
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

        shell.SelectedNav = Nav("受信箱");
        Assert.True(shell.HasPageTabs);
        Assert.Equal(["新しく入った作品", "要確認"], shell.PageTabs.Select(t => t.Text));
        Assert.Same(Nav("受信箱"), shell.SelectedPageTab!.Nav);

        shell.SelectedPageTab = shell.PageTabs[1];
        Assert.Equal("要確認", shell.SelectedNav.Label);
        Assert.Same(Nav("受信箱"), shell.SidebarNav);
        shell.SidebarNav = Nav("受信箱"); // 同じ持ち主: タブはそのまま
        Assert.Equal("要確認", shell.SelectedNav.Label);

        shell.SidebarNav = Nav("整理");
        Assert.True(shell.IsPlanPage);
        Assert.False(shell.HasPageTabs); // v0.69.0: 一括命名をなくしたので、整理にはタブがない
        Assert.Same(Nav("整理"), shell.SidebarNav);

        shell.SidebarNav = Nav("すべて");
        Assert.False(shell.HasPageTabs);
        Assert.Empty(shell.PageTabs);

        shell.OpenHomeLinkCommand.Execute("要確認");
        Assert.Equal("要確認", shell.SelectedNav.Label);
        Assert.Same(Nav("受信箱"), shell.SidebarNav);
        return Task.CompletedTask;
    });

    /// <summary>v0.66.0: 受信箱・要確認のタブには件数を出す（作品があるとき）。</summary>
    [Fact]
    public void InboxTabs_ShowCounts() => UiThread.Run(() =>
    {
        Library();
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "受信箱");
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
        Assert.Equal(["はじめる", "見る・分ける", "整理する", "守る", "準備する"], guide.Select(c => c.Section).Distinct());
        Assert.All(guide, c => Assert.NotEqual("", c.Section));
        Assert.Equal(["受信箱で仕分ける", "要確認", "フォルダー画面", "整理の画面"], guide.Where(c => c.Section == "整理する").Select(c => c.Title));
        // 部ごとに続けて並ぶ（見出しが 2 回出ない）
        Assert.Equal(guide.Select(c => c.Section).Distinct().Count(), guide.Select((c, i) => i == 0 || guide[i - 1].Section != c.Section).Count(b => b));
    }

    [Fact]
    public void GuideChapterList_IsGroupedBySection() => UiThread.Run(() =>
    {
        var shell = Shell();
        var groups = shell.GuideChapterView.Groups!.Cast<System.Windows.Data.CollectionViewGroup>().ToList();

        Assert.Equal(["はじめる", "見る・分ける", "整理する", "守る", "準備する"], groups.Select(g => (string)g.Name));
        Assert.Equal(shell.GuideChapters.Count, groups.Sum(g => g.ItemCount));
        shell.OpenGuide(9); // v0.73.0: 章が増えた
        Assert.Equal(("受信箱で仕分ける", "整理する"), (shell.SelectedGuideChapter!.Title, shell.SelectedGuideChapter.Section));
        return Task.CompletedTask;
    });

    [Fact]
    public void Guide_ExplainsMediaAndEveryOrganizingPage()
    {
        var chapters = GuideDocument.Load(null);
        var titles = chapters.Select(c => c.Title).ToList();

        foreach (var title in new[] { "メディアで分ける", "受信箱で仕分ける", "要確認", "フォルダー画面", "整理の画面" })
            Assert.Contains(title, titles);
        Assert.DoesNotContain("一括命名", titles); // v0.69.0: 一括命名はなくした
        Assert.Equal("初期設定", titles[^1]); // 最後は初期設定の手伝い
        var media = chapters.Single(c => c.Title == "メディアで分ける");
        var text = string.Join("\n", media.Blocks.SelectMany(b => b.Rows.SelectMany(r => r.Cells.Select(c => c.Text)).Append(b.Text)));
        Assert.Contains("＋ メディアを足す…", text);
        Assert.Contains("左の一覧から隠す", text);
        // v0.55.1 でやめた「サイドバーの項目」は案内しない
        Assert.DoesNotContain(chapters.SelectMany(c => c.Blocks), b => b.Text.Contains("サイドバーの項目", StringComparison.Ordinal)
            || b.Rows.Any(r => r.Text.Contains("サイドバーの項目", StringComparison.Ordinal)));
    }

    [Fact]
    public void Guide_ExplainsEachTopicInOnePlace()
    {
        // v0.58.0: 同じ説明を 2 か所に書かない（ほかの章は「→ 章」で指す）
        var chapters = GuideDocument.Load(null);
        string Text(string title)
        {
            var chapter = chapters.Single(c => c.Title == title);
            return string.Join("\n", chapter.Blocks.SelectMany(b => b.Rows.SelectMany(r => r.Cells.Select(c => c.Text)).Append(b.Text)));
        }
        string[] Headings(string title) => [.. chapters.Single(c => c.Title == title).Blocks.Where(b => b.Kind == GuideBlockKind.Heading).Select(b => b.Text)];

        Assert.DoesNotContain("消すとき・バックアップ", Headings("整理の考え方"));
        Assert.DoesNotContain("ごみ箱", Text("整理の考え方"));
        Assert.Contains("ごみ箱", Text("バックアップと削除"));
        Assert.DoesNotContain(Headings("保管とぼかし"), h => h.Contains("形式", StringComparison.Ordinal));
        Assert.Contains(Headings("作品のまとめ方"), h => h.Contains("形式", StringComparison.Ordinal)); // v0.73.0: まとめ方は自分の章
        Assert.DoesNotContain("フォルダーを追加", Text("フォルダー画面"));
        Assert.Contains("→「保管とぼかし」の章", Text("フォルダー画面"));
        // グループの見せ方と少しずつの表示（v0.73.0: 「一覧のグループ」の章。「見出しを畳んで並べる」は v0.70.0 でなくした）
        var media = Text("一覧のグループ");
        Assert.DoesNotContain("見出しを畳んで並べる", media);
        foreach (var display in new[] { "見出しで分ける", "フォルダーにまとめる", "さらに表示" })
            Assert.Contains(display, media);
        Assert.DoesNotContain("最近追加", Text("はじめに"));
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
