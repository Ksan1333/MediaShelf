using System.IO;
using System.Windows.Media;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v1.12.0（2026-11-10 ユーザー指定「受信箱の名称を整理に変えてください。バックアップ画面と重複画面を消してホーム画面で操作できるようにして。
/// AI分析やバックアップ重複など各種操作をしている間はアプリの右下に進捗を表示して。ライブラリのアイコンの色は設定で選べるようにして」）。
/// </summary>
[Collection(TileColorsCollection.Name)] // アイコンの色の表はアプリ全体で 1 つなので、ほかのテストと同時に走らせない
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
        Assert.Equal(["タグ", "バックアップ", "重複"], sidebar.Where(n => n.Section == "ツール").Select(n => n.Label));
        Assert.DoesNotContain(sidebar, n => n.Label is "ガイド" or "設定");
        Assert.Equal(["ガイド", "設定"], shell.FooterNavs.Select(n => n.Label));

        shell.ShowHome();
        Assert.False(shell.HasPageTabs); // ホームにタブはない
        shell.SidebarNav = sidebar.Single(n => n.Label == "重複");
        Assert.True(shell.IsDuplicatesPage);
        Assert.Null(shell.FooterNav);
        shell.FooterNav = shell.FooterNavs.Single(n => n.Label == "設定");
        Assert.True(shell.SelectedNav.IsSettings);
        Assert.Null(shell.SidebarNav); // 左の一覧では何も選ばない
        Assert.Equal("設定", shell.PageTitleNav.Label);
    }

    /// <summary>前の版で「受信箱」を開いたまま閉じたタブは、「新着の整理」として開き直す。</summary>
    [Fact]
    public void ATabSavedAsInbox_OpensOrganize()
    {
        var path = _temp.Combine("data", "settings.json");
        new ViewSettingsStore(path).Save(new ViewSettings(Tabs: [new ScreenTabState("受信箱")], ActiveTab: 0));
        var shell = Shell(new ViewSettingsStore(path));
        shell.RestoreTabs();
        Assert.Equal("新着の整理", shell.SelectedNav.Label);
        Assert.True(shell.IsInboxPage);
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
    /// アイコンの色: メディアと「すべて」の色を選べる。設定に覚えて次の起動でも同じ色。「既定の色」で元に戻す。
    /// </summary>
    [Fact]
    public void TileColors_CanBeChosen_AreSaved_AndCanBeReset()
    {
        var path = _temp.Combine("data", "settings.json");
        var shell = Shell(new ViewSettingsStore(path));
        var video = shell.MediaRows.First(r => r.Name == "動画");
        var all = shell.NavItems.First(n => n.Label == "すべて");
        var defaultVideo = NavTiles.DefaultColorOfMedia(video.Media);
        Assert.Equal(defaultVideo, NavTiles.ColorOf(video.Media));
        Assert.Equal(13, video.ColorChoices.Count); // 既定＋12 色
        Assert.True(video.ColorChoices[0].IsSelected);

        var green = video.ColorChoices.Single(c => c.Name == "緑");
        shell.SetTileColorCommand.Execute(green);
        Assert.Equal(Color.FromRgb(0x30, 0xB8, 0x58), NavTiles.ColorOf(video.Media));
        Assert.Equal("「動画」のアイコンを緑にしました", shell.StatusText);
        shell.SetTileColorCommand.Execute(shell.AllColorChoices.Single(c => c.Name == "紫"));
        Assert.Equal(Color.FromRgb(0xAF, 0x52, 0xDE), NavTiles.ColorOf(all));

        // 次の起動
        var again = Shell(new ViewSettingsStore(path));
        Assert.Equal("#30B858", again.TileColorOf(video.Media.Id));
        Assert.Equal("#AF52DE", again.TileColorOf(ShellViewModel.AllTileKey));
        Assert.True(again.MediaRows.First(r => r.Name == "動画").ColorChoices.Single(c => c.Name == "緑").IsSelected);

        again.SetTileColorCommand.Execute(again.MediaRows.First(r => r.Name == "動画").ColorChoices[0]);
        again.SetTileColorCommand.Execute(again.AllColorChoices[0]);
        Assert.Equal(defaultVideo, NavTiles.ColorOf(video.Media));
        Assert.Equal(NavTiles.DefaultColorOfScreen("すべて"), NavTiles.ColorOf(all));
        Assert.Null(new ViewSettingsStore(path).Load().TileColors);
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

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TileColorsCollection
{
    public const string Name = "アイコンの色";
}
