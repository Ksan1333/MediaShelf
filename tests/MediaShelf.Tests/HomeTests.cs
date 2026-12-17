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

    /// <summary>
    /// 2026-11-24 ユーザー希望「ホーム画面がどうしても重いのでキャッシュしたものを出すようにして、裏で更新する」: 前回のホームの段と上の数を覚え、
    /// 次に開いたときは使った記録を DB から読む前にそれを出す（数も「…」にしない）。裏で読み直したら今の記録で作り直す。
    /// </summary>
    [Fact]
    public async Task Home_ShowsTheCachedSectionsFirst_ThenRefreshes()
    {
        Library();
        _library.SaveProgress(Work("架空の動画"), 0, 754_000);
        _library.SetFavorite([Work("架空のまんが")], true);
        var data = _temp.Combine("data");
        var first = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: data));
        first.Reload();
        first.ShowHome();
        await first.WhenHomeLoaded();
        var cache = Path.Combine(data, ShellViewModel.HomeCacheFileName);
        for (var i = 0; i < 50 && !File.Exists(cache); i++)
            await Task.Delay(20);
        Assert.True(File.Exists(cache));
        await Task.Delay(100); // 数を書き足す分
        Assert.True(File.ReadAllText(cache).Contains("754000", StringComparison.Ordinal), File.ReadAllText(cache));

        // 記録を変えても、次のホームはまず前回の段を出す
        _library.SaveProgress(Work("架空の見ていない動画"), 0, 5_000);
        var second = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: data));
        second.Reload();
        second.ShowHome();
        for (var i = 0; i < 100 && second.HomeSections.Count == 0; i++)
            await Task.Delay(10);
        await second.WhenHomeLoaded();
        Assert.Equal(["架空のまんが"], Titles(second, "お気に入り"));
        Assert.Equal(["架空の動画", "架空の見ていない動画"], Titles(second, "続きから")); // 読み直したら今の記録
        Assert.All(second.HomeStats, s => Assert.NotNull(s.Count));
    }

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
        Assert.Equal([("作品", 4), ("新着の整理", 0), ("要確認", 0), ("お気に入り", 1)], shell.HomeStats.Select(s => (s.Label, s.Count ?? -1)));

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

        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        Assert.All(resume, w => Assert.Equal("", w.ResumeText));
    });

    /// <summary>
    /// 2026-11-17 ユーザー指摘「MediaShelf が重い。特にホーム」: 中身が変わっていなければ、ホームの段（カード）を作り直さない。
    /// ほかの画面から戻ったとき・使った記録を読み直したときも同じ段のまま。続きからの位置は戻ったときにまた出す。中身が変われば作り直す。
    /// </summary>
    [Fact]
    public void Home_KeepsItsCards_WhenNothingChanged() => UiThread.Run(async () =>
    {
        Library();
        _library.SaveProgress(Work("架空の動画"), 0, 754_000);
        _library.SetFavorite([Work("架空のまんが")], true);
        var shell = Shell();
        shell.ShowHome();
        await shell.WhenHomeLoaded();
        var sections = shell.HomeSections;
        var video = sections.Single(s => s.Title == "続きから").Works.Single();

        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        Assert.Equal("", video.ResumeText);
        shell.ShowHome();
        await shell.WhenHomeLoaded();

        Assert.Same(sections, shell.HomeSections);
        Assert.Equal("12:34 から", video.ResumeText);
        Assert.Contains(video, shell.Works); // 一覧（選ぶ・右クリック）もホームの作品
        Assert.Contains(video, shell.Items);

        // 全体を読み直すと作品の行は新しくなる（段も新しく）。続く使った記録の読み直しでは、もう作り直さない
        await shell.ReloadAsync();
        await shell.WhenHomeLoaded(); // 2026-11-23: 段は裏で選んでから作る
        var reloaded = shell.HomeSections;
        Assert.NotSame(sections, reloaded);
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        shell.ShowHome();
        await shell.WhenHomeLoaded();
        Assert.Same(reloaded, shell.HomeSections);

        // 中身が変われば作り直す
        _library.SetFavorite([Work("架空の動画")], true);
        await shell.ReloadAsync();
        await shell.WhenHomeLoaded();
        Assert.Equal(["架空のまんが", "架空の動画"], Titles(shell, "お気に入り"));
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
        // 2026-11-11 ユーザー指定「ライブラリセクションをすべて、メディア別、作者別、タグ別としてまとめて。ツールはバックアップと重複と新着の整理」
        // 「全ては消してフォルダを持ってこよう」: メディアは左の一覧に出さない
        Assert.Equal(["ホーム"], shown.Where(n => n.Section == "").Select(n => n.Label));
        // 2026-12-16 ユーザー「タグ別の画面がいらないかもしれん。使ったことないから」: タグの一覧は、設定の「タグ」から開く
        Assert.Equal(["フォルダー", "メディア別", "作者別"], shown.Where(n => n.Section == "ライブラリ").Select(n => n.Label));
        // 2026-11-30 ユーザー「スマホから見るはツールに組み込んで」: 重複の上に「スマホから見る」。2026-12-15 ユーザー「できればコミケモードが欲しいんだ。ツールあたりに」
        Assert.Equal(["お手入れ", "スマホから見る", "コミケモード"], shown.Where(n => n.Section == "ツール").Select(n => n.Label));
        Assert.DoesNotContain(shown, n => n.IsMedia);
        // MediaPick の統合の段階3: 「集める」の欄（サイト、ダウンロード）
        Assert.Equal(["サイト", "ダウンロード", "新着の整理"], shown.Where(n => n.Section == "集める").Select(n => n.Label)); // 2026-12-17 ユーザー指定「新着の整理は集めるの３つ目に」
        Assert.All(shown.Where(n => n.Section == "集める"), n => Assert.Equal(n.Label != "新着の整理", n.IsCollect)); // 新着の整理は、ライブラリの一覧の画面のまま
        Assert.Equal(["設定"], shell.FooterNavs.Select(n => n.Label)); // 2026-11-11 ガイドは削除
        // 2026-12-16: Kiln を統合した「作る」の欄。GPU の温度・生成のコツは、生成の画面から開く
        Assert.Equal(["生成", "生成結果", "プロンプト", "モデル"], shown.Where(n => n.Section == "作る").Select(n => n.Label));
        Assert.Equal(["", "ライブラリ", "集める", "作る", "ツール"], shown.Select(n => n.Section).Distinct());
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
    public void HomeLinks_OpenThePage_FavoritesOpenAllWorksFilteredToFavorites() => UiThread.Run(async () =>
    {
        Library();
        _library.SetFavorite([Work("架空の動画")], true);
        var shell = Shell();
        shell.ShowHome();
        await shell.WhenHomeLoaded();

        shell.OpenHomeLinkCommand.Execute("favorites");
        Assert.Equal("メディア別", shell.SelectedNav.Label);
        Assert.True(shell.FavoritesOnly);
        Assert.Equal(["架空の動画"], shell.Works.Select(w => w.Title));

        shell.OpenHomeLinkCommand.Execute("要確認");
        Assert.Equal("要確認", shell.SelectedNav.Label);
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
