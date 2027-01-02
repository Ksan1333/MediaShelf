using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v1.12.0（2026-11-10 ユーザー指定「受信箱の名称を整理に変えてください。バックアップ画面と重複画面を消してホーム画面で操作できるようにして。
/// AI分析やバックアップ重複など各種操作をしている間はアプリの右下に進捗を表示して。ライブラリのアイコンの色は設定で選べるようにして」）。
/// </summary>
public sealed class HomeToolsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public HomeToolsTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        var root = _temp.Combine("E", "Library");
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "架空の動画.mp4"), [1, 2, 3]);
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs(), settings: settings);
        shell.Reload();
        return shell;
    }

    /// <summary>
    /// 左の一覧は「新着の整理」（前の「受信箱」）。バックアップと重複は見出し「ツール」の項目（2026-11-10 ホームのタブから戻した）。
    /// ガイドと設定は左の一覧ではなく下の段に出し、開いているときは左の一覧で何も選ばない。
    /// </summary>
    [Fact]
    public void BackupAndDuplicates_AreTools_AndGuideAndSettingsAreInTheFooter()
    {
        var shell = Shell();
        var sidebar = shell.NavView.Cast<NavItem>().ToList();
        Assert.Contains("新着の整理", sidebar.Select(n => n.Label));
        Assert.DoesNotContain("受信箱", sidebar.Select(n => n.Label));
        Assert.Equal(["お手入れ", "スマホから見る", "データの救出", "はじめの準備（試し）"], sidebar.Where(n => n.Section == "ツール").Select(n => n.Label)); // 2026-11-11。2026-11-30 スマホから見る。2026-12-15 コミケモード
        Assert.DoesNotContain(sidebar, n => n.Label is "ガイド" or "設定");
        Assert.Equal(["設定"], shell.FooterNavs.Select(n => n.Label)); // 2026-11-11 ガイドは削除

        shell.ShowHome();
        Assert.False(shell.HasPageTabs); // ホームにタブはない
        shell.SidebarNav = sidebar.Single(n => n.Label == "お手入れ");
        Assert.True(shell.IsCarePage);
        shell.OpenCareCommand.Execute(shell.CareCards[1]);
        Assert.True(shell.IsDuplicatesPage);
        Assert.Null(shell.FooterNav);
        shell.FooterNav = shell.FooterNavs.Single(n => n.Label == "設定");
        Assert.True(shell.SelectedNav.IsSettings);
        Assert.Null(shell.SidebarNav); // 左の一覧では何も選ばない
        Assert.Equal("設定", shell.PageTitleNav.Label);
    }

    /// <summary>進んでいる作業は右下のパネルに出す（割合・詳しい内容・中止）。終わると消える。</summary>
    [Fact]
    public void Activities_ShowPercentDetailAndCancel()
    {
        var shell = Shell();
        Assert.False(shell.HasActivities);
        var scan = shell.BeginActivity("「架空」を走査中…");
        var dup = shell.BeginActivity("重複を探しています", shell.CancelDuplicatesCommand);
        Assert.True(shell.HasActivities);
        Assert.True(scan.IsIndeterminate);
        Assert.False(scan.CanCancel);
        Assert.Equal("", scan.PercentText);

        dup.Percent = 45.9;
        dup.Detail = "1 / 2 件";
        Assert.Equal("45%", dup.PercentText);
        Assert.False(dup.IsIndeterminate);
        Assert.True(dup.CanCancel);
        Assert.True(dup.HasDetail);
        dup.Percent = 130;
        Assert.Equal("100%", dup.PercentText);

        shell.CancelDuplicatesCommand.Execute(null); // 探していなくても落ちない
        foreach (var activity in shell.Activities.ToList())
            shell.EndActivity(activity);
        Assert.False(shell.HasActivities);
        dup.Percent = 10; // 終わったあとに届いた進み具合は書かない
        Assert.Equal("100%", dup.PercentText);
    }

    /// <summary>
    /// 2027-01-02 ユーザー指定「R-18 だったらピンク、R-15 だったら黄色、全年齢だったら緑色」: メディアのアイコンは、中の作品でいちばん多い年齢区分の色。
    /// 区分の分かる作品がなければ、ライブラリの青。
    /// </summary>
    [Fact]
    public async Task MediaColors_FollowTheRatingsOfTheWorksInside()
    {
        foreach (var name in new[] { "架空の動画 2.mp4", "架空の動画 3.mp4" })
            File.WriteAllBytes(_temp.Combine("E", "Library", name), [1, 2, 3, 4]);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = Shell();
        NavItem Video() => shell.NavItems.Single(n => n.Media?.BuiltinKey == BuiltinMedia.Video);
        Assert.Equal(NavTiles.ColorOfScreen("メディア別"), NavTiles.ColorOf(Video()));

        async Task Rate(string title, string age)
        {
            shell.SelectedNav = Video();
            shell.SelectedWork = shell.Works.Single(w => w.Title == title);
            await shell.SetWorkAgeRatingCommand.ExecuteAsync(age);
        }
        await Rate("架空の動画", "general");
        Assert.Equal(AgeVisuals.TileColorOf(AgeRating.General), NavTiles.ColorOf(Video()));
        await Rate("架空の動画 2", "r18"); // 同じ数なら、年齢の高いほう
        Assert.Equal(AgeVisuals.TileColorOf(AgeRating.R18), NavTiles.ColorOf(Video()));
        await Rate("架空の動画 3", "general");
        Assert.Equal(AgeVisuals.TileColorOf(AgeRating.General), NavTiles.ColorOf(Video()));
        Assert.Equal(NavTiles.ColorOf(Video()), NavTiles.ColorOf(shell.MediaRows.Single(r => r.Media.BuiltinKey == BuiltinMedia.Video))); // 設定の一覧も同じ色
        Assert.Equal(NavTiles.ColorOfScreen("メディア別"), NavTiles.ColorOf(shell.MediaRows.Single(r => r.Media.BuiltinKey == BuiltinMedia.Audio)));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
