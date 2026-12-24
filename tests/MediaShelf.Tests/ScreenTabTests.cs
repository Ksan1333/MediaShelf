using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>v0.71.0: 画面のタブ（場所をタブごとに覚える・閉じる・再起動で開き直す）。ファイル名はすべて架空。</summary>
[Collection(ViewCollection.Name)]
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
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()),
            journal: new MediaShelf.Organizing.OperationJournal(_temp.Combine("data", "journal.jsonl")));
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
    private async Task OpenShelf(ShellViewModel shell)
    {
        // 2026-11-13: フォルダー画面は PC のフォルダー（登録したフォルダーを開いてから、中の「架空の棚1」へ入る）
        shell.SelectedNav = Nav(shell, "フォルダー");
        shell.NavigateTo(FolderLocation.OnDisk(_library.GetRoots().Single().CurrentPath!));
        await shell.FolderLoading;
        shell.OpenItemCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空の棚1"));
        await shell.FolderLoading;
    }

    /// <summary>2026-11-12: タブをドラッグで並べ替える（今のタブは変わらない。範囲の外は端へ）。</summary>
    [Fact]
    public void MoveTab_ReordersWithoutChangingTheActiveTab()
    {
        var shell = Shell();
        var first = shell.ActiveTab;
        shell.NewTabCommand.Execute(null);
        shell.NewTabCommand.Execute(null);
        var active = shell.ActiveTab;
        Assert.Equal(3, shell.ScreenTabs.Count);

        shell.MoveTab(first, 2);
        Assert.Same(first, shell.ScreenTabs[2]);
        Assert.Same(active, shell.ActiveTab);

        shell.MoveTab(first, -5);
        Assert.Same(first, shell.ScreenTabs[0]);
        shell.MoveTab(first, 99);
        Assert.Same(first, shell.ScreenTabs[2]);
    }

    [Fact]
    public async Task EachTab_RemembersItsOwnPlace()
    {
        var shell = Shell();
        Assert.Single(shell.ScreenTabs);
        Assert.False(shell.ActiveTab.CanClose); // 1 つだけなら閉じられない

        await OpenShelf(shell);
        var folderTab = shell.ActiveTab;
        Assert.Equal("架空の棚1", folderTab.Title);
        Assert.Equal(3, shell.Items.Count);

        shell.NewTabCommand.Execute(null);
        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.NotSame(folderTab, shell.ActiveTab);
        Assert.True(shell.SelectedNav.IsHome); // 新しいタブはホーム
        Assert.Equal("ホーム", shell.ActiveTab.Title);
        Assert.All(shell.ScreenTabs, t => Assert.True(t.CanClose));

        shell.SelectedNav = Nav(shell, "メディア別");
        shell.SearchText = "架空の動画5";
        Assert.Equal("メディア別", shell.ActiveTab.Title);

        // 前のタブに戻ると、フォルダーの場所・検索の文字が戻る
        shell.ActiveTab = folderTab;
        await shell.FolderLoading;
        Assert.True(shell.IsFolderMode);
        Assert.Equal("架空の棚1", shell.Breadcrumbs[^1].Label);
        Assert.Equal("", shell.SearchText);
        Assert.Equal(3, shell.Items.Count);
        Assert.True(shell.CanGoBack); // 戻るの履歴もタブごと

        shell.NextTabCommand.Execute(null);
        Assert.Equal("メディア別", shell.SelectedNav.Label);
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
    public async Task FolderCard_OpensInANewTab()
    {
        var shell = Shell();
        shell.SelectedNav = Nav(shell, "フォルダー");
        shell.NavigateTo(FolderLocation.OnDisk(_library.GetRoots().Single().CurrentPath!));
        await shell.FolderLoading;
        var shelf = shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空の棚0");

        shell.OpenItemInNewTabCommand.Execute(shelf);

        Assert.Equal(2, shell.ScreenTabs.Count);
        Assert.Equal("架空の棚0", shell.ActiveTab.Title);
        Assert.Equal(shelf.Location, shell.CurrentLocation);
    }

    /// <summary>
    /// 起動したときはホームのタブ 1 つだけ。前回のタブは開き直さず、保存もしない
    /// （2026-11-10 ユーザー指定「アプリを開くと勝手に複数タブ開く。これやめてほしい」。v0.71.0 の復元はやめた）。
    /// </summary>
    [Fact]
    public void Startup_OpensOnlyHome_AndTabsAreNotSaved()
    {
        var path = _temp.Combine("data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, """{"Tabs":[{"Nav":"メディア別"},{"Nav":"重複"}],"ActiveTab":1}"""); // 前の版が書いたタブ

        var shell = Shell(new ViewSettingsStore(path));
        shell.ShowHome();
        Assert.Single(shell.ScreenTabs);
        Assert.True(shell.SelectedNav.IsHome);

        shell.NewTabCommand.Execute(null);
        shell.SelectedNav = Nav(shell, "メディア別");
        Assert.Equal(2, shell.ScreenTabs.Count);
        ViewSettingsStore.Flush();
        Assert.DoesNotContain("\"Tabs\"", File.ReadAllText(path)); // 開いたタブは書かない（前回の分も消える）

        var next = Shell(new ViewSettingsStore(path));
        next.ShowHome();
        Assert.Single(next.ScreenTabs);
        Assert.True(next.SelectedNav.IsHome);
    }

    /// <summary>名前を変えたフォルダーを開いていたタブ・戻るの場所は、新しい場所になる（残すと「見つかりません」になる）。</summary>
    [Fact]
    public async Task ARenamedFolder_IsFollowedByOpenTabs()
    {
        var shell = new ShellViewModel(_library, new NullOpener(), new NewNameDialogs("架空の新しい棚"));
        shell.Reload();
        await OpenShelf(shell);
        var tab = shell.ActiveTab;
        shell.DuplicateTabCommand.Execute(null);
        await shell.FolderLoading;
        shell.GoUpCommand.Execute(null);
        await shell.FolderLoading;

        shell.PrepareCardMenu(shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空の棚1"));
        await shell.CardActionCommand.ExecuteAsync("rename-folder");
        await shell.FolderLoading;
        Assert.Equal("フォルダーの名前を「架空の新しい棚」に変更しました", shell.StatusText);
        Assert.Equal("架空の新しい棚", tab.Title);
        Assert.EndsWith("架空の新しい棚", tab.Path);

        shell.GoBackCommand.Execute(null); // 戻るの場所も
        await shell.FolderLoading;
        Assert.Equal(3, shell.Items.Count);
        shell.ActiveTab = tab;
        await shell.FolderLoading;
        Assert.Equal("架空の新しい棚", shell.Breadcrumbs[^1].Label);
        Assert.Equal(3, shell.Items.Count);
    }

    private sealed class NewNameDialogs(string name) : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => name;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;
    }

    // ---- 2026-11-18: タブを別の窓に分ける（ユーザー希望「Google みたいに完全にタブで分離」「分離したタブにはサイドバーは表示しない」） ----

    [Fact]
    public async Task DetachedTab_KeepsItsPlace_AndCanComeBack()
    {
        var main = Shell();
        var group = new ShellWindowGroup(main);
        Assert.False(main.CanDetachTab(main.ActiveTab)); // タブが 1 つだけなら分けない

        await OpenShelf(main);
        var folderTab = main.ActiveTab;
        main.NewTabCommand.Execute(null);
        var homeTab = main.ActiveTab;
        main.ActiveTab = folderTab;
        await main.FolderLoading;
        Assert.True(main.CanDetachTab(folderTab));

        // 今のタブを分ける: 元の窓はとなりのタブを開き、分けた窓はその場所のまま開く
        var transfer = main.TakeTab(folderTab)!;
        Assert.Same(homeTab, main.ActiveTab);
        Assert.Single(main.ScreenTabs);
        var detached = group.CreateDetached();
        detached.AttachTab(transfer, replaceStart: true);
        await detached.FolderLoading;
        Assert.True(detached.IsDetachedWindow);
        Assert.False(main.IsDetachedWindow);
        Assert.Same(folderTab, Assert.Single(detached.ScreenTabs));
        Assert.Same(folderTab, detached.ActiveTab);
        Assert.True(detached.IsFolderMode);
        Assert.Equal("架空の棚1", detached.Breadcrumbs[^1].Label);
        Assert.Equal(3, detached.Items.Count);
        Assert.True(detached.CanGoBack); // 戻るの履歴も持っていく
        Assert.False(detached.CanDetachTab(folderTab)); // 1 つだけのタブは、窓ごと動かす

        // 分けた窓の最後のタブを元の窓の左端へ戻す
        var back = detached.TakeTab(folderTab, allowLast: true)!;
        detached.ReleaseWindow();
        main.AttachTab(back, 0);
        await main.FolderLoading;
        Assert.Equal([folderTab, homeTab], main.ScreenTabs);
        Assert.Same(folderTab, main.ActiveTab);
        Assert.Equal("架空の棚1", main.Breadcrumbs[^1].Label);
        Assert.Single(group.Shells);
    }

    [Fact]
    public async Task DetachedWindow_SharesTheLibrary_BothWays()
    {
        var main = Shell();
        var group = new ShellWindowGroup(main);
        main.NewTabCommand.Execute(null);
        var videos = main.NavItems.First(n => n.IsMedia && (main.SelectedNav = n) is not null && main.Works.Count == 6).Label; // 架空の動画が入るメディア
        var detached = group.CreateDetached();
        detached.AttachTab(main.TakeTab(main.ActiveTab)!, replaceStart: true);
        Assert.Equal(6, detached.Works.Count); // 一覧は読み直さずに元の窓のものを使う

        // 分けた窓でお気に入りにすると、元の窓の一覧にも出る
        var row = detached.Works.First();
        await detached.ToggleFavoriteCommand.ExecuteAsync(row);
        main.SelectedNav = Nav(main, videos);
        Assert.True(main.Works.Single(w => w.Work.Id == row.Work.Id).Work.IsFavorite);

        // 元の窓で読み直す（再走査など）と、分けた窓も受け取り直す
        File.WriteAllBytes(Path.Combine(_temp.Combine("E", "Library"), "架空の棚0", "架空の動画9.mp4"), [1, 2, 3]);
        _library.ScanRoot(_library.GetRoots().Single());
        await main.ReloadAsync();
        Assert.Equal(7, detached.Works.Count);

        detached.ReleaseWindow();
        await main.ReloadAsync(); // 閉じた窓には知らせない
        Assert.Single(group.Shells);
    }

    [Fact]
    public void DetachedWindow_OpensMainOnlyPagesInTheMainWindow_AndDoesNotWriteSettings()
    {
        var path = _temp.Combine("data", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var main = Shell(new ViewSettingsStore(path));
        var group = new ShellWindowGroup(main);
        main.NewTabCommand.Execute(null);
        main.SelectedNav = Nav(main, "設定");
        Assert.False(main.CanDetachTab(main.ActiveTab)); // 設定のタブは分けない（メインの窓だけ）
        main.SelectedNav = main.NavItems.Single(n => n.IsComike);
        Assert.False(main.CanDetachTab(main.ActiveTab)); // コミケモードも（画面は 1 つだけ。2026-12-15）
        main.SelectedNav = main.NavItems.Single(n => n.IsSettings);
        main.SelectedNav = Nav(main, "メディア別");
        var detached = group.CreateDetached();
        detached.AttachTab(main.TakeTab(main.ActiveTab)!, replaceStart: true);
        var mainTabs = main.ScreenTabs.Count;

        // 分けた窓で設定を開こうとすると、メインの窓の新しいタブで開き、分けた窓は前の画面のまま
        detached.SelectedNav = Nav(detached, "設定");
        Assert.Equal("メディア別", detached.SelectedNav.Label);
        Assert.Equal(mainTabs + 1, main.ScreenTabs.Count);
        Assert.True(main.SelectedNav.IsSettings);

        // 分けた窓は設定ファイルに書かない（メインの窓の設定を古い値で上書きしない）
        ViewSettingsStore.Flush();
        var before = File.Exists(path) ? File.ReadAllText(path) : "";
        detached.CardSize = detached.CardSize == CardSize.Large ? CardSize.Small : CardSize.Large;
        ViewSettingsStore.Flush();
        Assert.Equal(before, File.Exists(path) ? File.ReadAllText(path) : "");
    }

    [Fact]
    public void CollectTabs_CanBeDetached_AndOpeningThemElsewhereBringsTheirWindowForward()
    {
        // 2026-11-25 ユーザー指摘「サイト、ダウンロードだとタブを分離できない」: サイト・ダウンロードのタブも分けられる
        var main = Shell();
        var group = new ShellWindowGroup(main);
        ShellViewModel? activated = null;
        group.ActivateRequested += shell => activated = shell;
        main.NewTabCommand.Execute(null);
        main.SelectedNav = Nav(main, "サイト");
        Assert.True(main.CanDetachTab(main.ActiveTab));
        var detached = group.CreateDetached();
        detached.AttachTab(main.TakeTab(main.ActiveTab)!, replaceStart: true);
        Assert.Equal("サイト", detached.SelectedNav.Label);
        group.CollectHolder = detached; // 画面（ShellView）がサイトの画面をこの窓へ移した

        // 画面は 1 つだけ: メインの窓でAIのサイトを選ぶと、分けた窓をAIのサイトにして前に出し、メインの窓は前の画面のまま
        var before = main.SelectedNav.Label;
        main.SelectedNav = Nav(main, "AIのサイト");
        UiThread.Run(() => Task.CompletedTask); // 後回しにした切り替えを済ませる
        Assert.Equal(before, main.SelectedNav.Label);
        Assert.Equal("AIのサイト", detached.SelectedNav.Label);
        Assert.Same(detached, activated);

        // 分けた窓がほかの画面なら、メインの窓でそのまま開く（画面はメインの窓へ移る）
        detached.SelectedNav = Nav(detached, "メディア別");
        main.SelectedNav = Nav(main, "サイト");
        UiThread.Run(() => Task.CompletedTask);
        Assert.Equal("サイト", main.SelectedNav.Label);
    }

    // ---- 2026-12-19 ユーザー希望「マウスの戻るボタンで画面が戻らないので、戻るようにしたい」 ----

    /// <summary>戻るは、フォルダーの中 → 前に見た画面の順。進むで同じ所へ帰り、検索の文字とフォルダーの場所も戻る。</summary>
    [Fact]
    public async Task Back_ReturnsToTheScreensSeenBefore_AndForwardComesBack()
    {
        var shell = Shell();
        shell.ShowHome();
        shell.ForgetPages();
        Assert.Equal((false, false), (shell.CanPageBack, shell.CanPageForward)); // 起動したときの用意は、戻る先にしない
        shell.SelectedNav = Nav(shell, "メディア別");
        shell.SearchText = "架空の動画5";
        shell.SelectedNav = Nav(shell, "フォルダー");
        shell.SearchText = "";
        await OpenShelf(shell);
        shell.SelectedNav = Nav(shell, "新着の整理");

        shell.PageBackCommand.Execute(null);
        await shell.FolderLoading;
        Assert.True(shell.IsFolderMode);
        Assert.Equal("架空の棚1", shell.Breadcrumbs[^1].Label);
        while (shell.CanGoBack)
            shell.PageBackCommand.Execute(null); // フォルダーの履歴を先にたどる
        Assert.True(shell.IsFolderMode);
        shell.PageBackCommand.Execute(null);
        Assert.Equal(("メディア別", "架空の動画5"), (shell.SelectedNav.Label, shell.SearchText));
        shell.PageBackCommand.Execute(null);
        Assert.True(shell.SelectedNav.IsHome);
        Assert.Equal((false, true), (shell.CanPageBack, shell.CanPageForward));

        shell.PageForwardCommand.Execute(null);
        Assert.Equal(("メディア別", "架空の動画5"), (shell.SelectedNav.Label, shell.SearchText));
        shell.SelectedNav = Nav(shell, "設定"); // 別の画面へ移ったら、進む先は消える
        Assert.False(shell.CanPageForward);
    }

    /// <summary>画面の中で入ったカードは先に 1 段戻る。ほかのタブで見た画面へは戻らない。</summary>
    [Fact]
    public void Back_LeavesTheCardFirst_AndIsKeptPerTab()
    {
        var shell = Shell();
        shell.ShowHome();
        shell.SelectedNav = Nav(shell, "メディア別");
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().First());
        Assert.True(shell.IsInGroup);
        var first = shell.ActiveTab;
        shell.NewTabCommand.Execute(null);
        Assert.False(shell.CanPageBack);
        shell.ActiveTab = first;

        shell.PageBackCommand.Execute(null);
        Assert.Equal((false, "メディア別"), (shell.IsInGroup, shell.SelectedNav.Label));
        shell.PageBackCommand.Execute(null);
        Assert.True(shell.SelectedNav.IsHome);
    }

    /// <summary>サイドバーのフォルダーから入ったら、戻るは前に見ていたフォルダーではなく、来る前の画面へ。</summary>
    [Fact]
    public async Task Back_FromAFolder_GoesToTheScreenItWasOpenedFrom()
    {
        var shell = Shell();
        await OpenShelf(shell);
        shell.ShowHome();
        shell.SelectedNav = Nav(shell, "フォルダー");
        shell.PageBackCommand.Execute(null);
        Assert.True(shell.SelectedNav.IsHome);
        shell.PageBackCommand.Execute(null);
        await shell.FolderLoading;
        Assert.Equal((true, "架空の棚1", true), (shell.IsFolderMode, shell.Breadcrumbs[^1].Label, shell.CanGoBack));
    }

    /// <summary>マウスの戻る・進むボタンが、フォルダー画面でなくても効く。</summary>
    [Fact]
    public void MouseButtons_GoBackAndForward_OnAnyScreen() => StaRunner.Run(() =>
    {
        var shell = Shell();
        shell.ShowHome();
        shell.SelectedNav = Nav(shell, "設定");
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        Press(System.Windows.Input.MouseButton.XButton1);
        Assert.True(shell.SelectedNav.IsHome);
        Press(System.Windows.Input.MouseButton.XButton2);
        Assert.True(shell.SelectedNav.IsSettings);
        return 0;

        void Press(System.Windows.Input.MouseButton button) =>
            view.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, button) { RoutedEvent = System.Windows.UIElement.PreviewMouseDownEvent });
    });

    [Theory]
    [InlineData(1000, 3, 220)] // 入るうちは 220px
    [InlineData(600, 5, 120)] // 入らなければ同じ幅に縮める
    [InlineData(200, 10, 56)] // 56px より細くはしない
    [InlineData(double.PositiveInfinity, 2, 220)]
    public void TabStrip_ShrinksAllTabsEqually(double available, int count, double expected) =>
        Assert.Equal(expected, MediaShelf.App.Views.TabStripPanel.TabWidth(available, count, 56, 220));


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
