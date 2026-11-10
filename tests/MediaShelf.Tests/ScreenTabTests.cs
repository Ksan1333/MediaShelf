using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>v0.71.0: 画面のタブ（場所をタブごとに覚える・閉じる・再起動で開き直す）。ファイル名はすべて架空。</summary>
public sealed class ScreenTabTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public ScreenTabTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        var root = _temp.Combine("E", "Library");
        for (var i = 0; i < 6; i++)
        {
            var path = Path.Combine(root, $"架空の棚{i % 2}", $"架空の動画{i}.mp4");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [1, 2, 3]);
        }
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(ViewSettingsStore? settings = null)
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NullDialogs(), settings: settings);
        shell.Reload();
        shell.ColumnCount = 4;
        return shell;
    }

    private static NavItem Nav(ShellViewModel shell, string label) => shell.NavItems.First(n => n.Label == label);

    /// <summary>フォルダー画面でルートの中の「架空の棚1」へ入る。</summary>
    private static void OpenShelf(ShellViewModel shell)
    {
        shell.SelectedNav = Nav(shell, "フォルダー");
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single());
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空の棚1"));
    }

    [Fact]
    public void EachTab_RemembersItsOwnPlace()
    {
        var shell = Shell();
        Assert.Single(shell.ScreenTabs);
        Assert.False(shell.ActiveTab.CanClose); // 1 つだけなら閉じられない

        OpenShelf(shell);
        var folderTab = shell.ActiveTab;
        Assert.Equal("架空の棚1", folderTab.Title);
        Assert.Equal(3, shell.Items.Count);

        shell.NewTabCommand.Execute(null);
        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.NotSame(folderTab, shell.ActiveTab);
        Assert.True(shell.SelectedNav.IsHome); // 新しいタブはホーム
        Assert.Equal("ホーム", shell.ActiveTab.Title);
        Assert.All(shell.ScreenTabs, t => Assert.True(t.CanClose));

        shell.SelectedNav = Nav(shell, "すべて");
        shell.SearchText = "架空の動画5";
        Assert.Equal("すべて", shell.ActiveTab.Title);

        // 前のタブに戻ると、フォルダーの場所・検索の文字が戻る
        shell.ActiveTab = folderTab;
        Assert.True(shell.IsFolderMode);
        Assert.Equal("架空の棚1", shell.Breadcrumbs[^1].Label);
        Assert.Equal("", shell.SearchText);
        Assert.Equal(3, shell.Items.Count);
        Assert.True(shell.CanGoBack); // 戻るの履歴もタブごと

        shell.NextTabCommand.Execute(null);
        Assert.Equal("すべて", shell.SelectedNav.Label);
        Assert.Equal("架空の動画5", shell.SearchText);
        Assert.Equal(1, shell.Items.Cast<GroupCard>().Sum(c => c.Count)); // 「すべて」はメディアのカード。検索で 1 件に絞れている
    }

    [Fact]
    public void ClosingTheActiveTab_OpensTheNeighbour_AndTheLastTabStays()
    {
        var shell = Shell();
        var first = shell.ActiveTab;
        shell.OpenNavInNewTabCommand.Execute(Nav(shell, "新着の整理"));
        var inbox = shell.ActiveTab;
        Assert.Equal(1, shell.ScreenTabs.IndexOf(inbox));
        Assert.Equal("新着の整理", shell.SelectedNav.Label);

        shell.ActiveTab = first;
        shell.DuplicateTabCommand.Execute(first); // 右に同じ場所のタブ
        Assert.Equal(3, shell.ScreenTabs.Count);
        Assert.Equal(1, shell.ScreenTabs.IndexOf(shell.ActiveTab));

        shell.CloseTabCommand.Execute(null); // 今のタブを閉じる → 右の新着の整理
        Assert.Same(inbox, shell.ActiveTab);
        Assert.Equal("新着の整理", shell.SelectedNav.Label);

        shell.CloseOtherTabsCommand.Execute(inbox);
        Assert.Same(inbox, Assert.Single(shell.ScreenTabs));
        shell.CloseTabCommand.Execute(null); // 最後の 1 つは閉じない
        Assert.Single(shell.ScreenTabs);
        Assert.False(inbox.CanClose);
    }

    [Fact]
    public void FolderCard_OpensInANewTab()
    {
        var shell = Shell();
        shell.SelectedNav = Nav(shell, "フォルダー");
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single());
        var shelf = shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空の棚0");

        shell.OpenItemInNewTabCommand.Execute(shelf);

        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.Equal("架空の棚0", shell.ActiveTab.Title);
        Assert.Equal(shelf.Location, shell.CurrentLocation);
    }

    [Fact]
    public void Tabs_AreRestoredAfterRestart()
    {
        var path = _temp.Combine("data", "settings.json");
        var first = Shell(new ViewSettingsStore(path));
        OpenShelf(first);
        first.NewTabCommand.Execute(null);
        first.SelectedNav = Nav(first, "すべて");
        first.SearchText = "架空";
        first.PreviousTabCommand.Execute(null); // フォルダーのタブを開いたまま閉じる
        first.SaveTabsForExit();

        var second = Shell(new ViewSettingsStore(path));
        Assert.Single(second.ScreenTabs); // 読み込むまでは 1 つ（ホーム）
        second.SaveTabsForExit(); // 開き直す前に保存しても、前回のタブは消えない
        second.RestoreTabs();

        Assert.Equal(["架空の棚1", "すべて"], second.ScreenTabs.Select(t => t.Title));
        Assert.Same(second.ScreenTabs[0], second.ActiveTab);
        Assert.True(second.IsFolderMode);
        Assert.Equal("架空の棚1", second.Breadcrumbs[^1].Label);
        Assert.Equal(3, second.Items.Count);

        second.NextTabCommand.Execute(null);
        Assert.Equal("すべて", second.SelectedNav.Label);
        Assert.Equal("架空", second.SearchText);
    }

    /// <summary>
    /// 起動してから読み込み終えるまでの間に自分で画面を変えたら、前回のタブには切り替えない（2026-11-10 ユーザー指摘「起動直後に違う画面に行ったりする」）。
    /// 前回のタブは後ろに足す。何もしていなければ、これまでどおり前回のタブを開く。
    /// </summary>
    [Fact]
    public void Restore_KeepsThePageTheUserChoseWhileLoading()
    {
        var path = _temp.Combine("data", "settings.json");
        new ViewSettingsStore(path).Save(new ViewSettings(Tabs: [new ScreenTabState("すべて")], ActiveTab: 0));

        var moved = Shell(new ViewSettingsStore(path));
        moved.ShowHomeAtStartup();
        moved.SelectedNav = Nav(moved, "重複"); // 読み込みの間に押した
        moved.RestoreTabs();
        Assert.Equal("重複", moved.SelectedNav.Label);
        Assert.Equal(2, moved.ScreenTabs.Count);
        Assert.Same(moved.ScreenTabs[0], moved.ActiveTab);
        Assert.Equal("すべて", moved.ScreenTabs[1].Title);

        // 押してからホームに戻した場合も、前回のタブへは切り替えない
        new ViewSettingsStore(path).Save(new ViewSettings(Tabs: [new ScreenTabState("すべて")], ActiveTab: 0));
        var back = Shell(new ViewSettingsStore(path));
        back.ShowHomeAtStartup();
        back.SelectedNav = Nav(back, "重複");
        back.ShowHome();
        back.RestoreTabs();
        Assert.True(back.SelectedNav.IsHome);

        new ViewSettingsStore(path).Save(new ViewSettings(Tabs: [new ScreenTabState("すべて")], ActiveTab: 0));
        var still = Shell(new ViewSettingsStore(path));
        still.ShowHomeAtStartup();
        still.RestoreTabs();
        Assert.Equal("すべて", still.SelectedNav.Label);
        Assert.Single(still.ScreenTabs);
    }

    [Fact]
    public void RestoringATabWhosePlaceIsGone_FallsBackToHome()
    {
        var path = _temp.Combine("data", "settings.json");
        new ViewSettingsStore(path).Save(new ViewSettings(Tabs: [new ScreenTabState("消えたメディア"), new ScreenTabState("フォルダー", RootId: "no-such-root", Path: "架空")], ActiveTab: 5));

        var shell = Shell(new ViewSettingsStore(path));
        shell.RestoreTabs();

        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.Same(shell.ScreenTabs[1], shell.ActiveTab); // 番号が大きすぎたら最後のタブ
        Assert.True(shell.IsFolderMode);
        Assert.Null(shell.CurrentLocation.RootId); // ルートがなければ一番上

        shell.ActiveTab = shell.ScreenTabs[0];
        Assert.True(shell.SelectedNav.IsHome);
    }

    [Theory]
    [InlineData(1000, 3, 220)] // 入るうちは 220px
    [InlineData(600, 5, 120)] // 入らなければ同じ幅に縮める
    [InlineData(200, 10, 56)] // 56px より細くはしない
    [InlineData(double.PositiveInfinity, 2, 220)]
    public void TabStrip_ShrinksAllTabsEqually(double available, int count, double expected) =>
        Assert.Equal(expected, MediaShelf.App.Views.TabStripPanel.TabWidth(available, count, 56, 220));

    [Fact]
    public void OldSettingsWithoutTabs_KeepHome()
    {
        var path = _temp.WriteFile(@"data\old.json", """{ "CardSize": "Large" }""");
        var shell = Shell(new ViewSettingsStore(path));
        shell.ShowHome();
        shell.RestoreTabs();

        Assert.Single(shell.ScreenTabs);
        Assert.True(shell.SelectedNav.IsHome);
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
