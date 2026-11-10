using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.43.0: ガイドの「画面で試す」（2026-10-30 ユーザー希望: エクスプローラーのような画面で、構成と保管の操作を架空のデータで実際に試せる。モーダル）。v0.45.0 から章ごとに別の練習。
/// 練習の木はメモリの中だけなので、ファイルは作らない。
/// </summary>
public sealed class GuidePracticeTests
{
    private static PracticeRow Row(GuidePracticeViewModel p, string name) => p.Items.First(i => i.Name == name);

    [Fact]
    public void InboxPractice_FourSteps_CanBeDoneLikeInTheExplorer()
    {
        var p = new GuidePracticeViewModel(PracticeTopic.Inbox);
        Assert.Equal("0 / 4", p.ProgressText);
        Assert.Equal("新着の整理から移す流れを試す", p.Heading);
        Assert.True(p.Missions[0].IsCurrent);

        // 1. 受信箱を開く
        p.OpenCommand.Execute(Row(p, GuidePractice.InboxName));
        Assert.Equal(GuidePractice.InboxName, p.CurrentPath);
        Assert.True(p.Missions[0].IsDone);

        // 2. 新作を作者のフォルダーへ（ドラッグと同じ MoveTo）
        var author = p.AllFolders.First(f => f.Node.Path == GuidePractice.AuthorFolder);
        p.MoveTo(Row(p, GuidePractice.NewManga), author);
        Assert.True(p.Missions[1].IsDone);
        Assert.Contains("できました", p.Message);

        // 4. 要らないファイルをごみ箱へ（順番どおりでなくても済む）
        p.SelectedItem = Row(p, GuidePractice.Junk);
        p.DeleteCommand.Execute(null);
        Assert.True(p.Missions[3].IsDone);
        Assert.DoesNotContain(p.Items, i => i.Name == GuidePractice.Junk);

        // 3. 名前を規則どおりに（F2 → 入力 → 決定）
        p.OpenCommand.Execute(author);
        p.SelectedItem = Row(p, GuidePractice.NewManga);
        p.StartRenameCommand.Execute(null);
        Assert.True(p.IsRenaming);
        Assert.Equal(GuidePractice.NewManga, p.RenameText);
        p.RenameText = GuidePractice.NewMangaRenamed;
        p.CommitRenameCommand.Execute(null);
        Assert.False(p.IsRenaming);
        Assert.True(p.Missions[2].IsDone);
        Assert.True(p.IsComplete);
        Assert.Equal("4 / 4", p.ProgressText);

        // 最初からやり直す
        p.ResetCommand.Execute(null);
        Assert.Equal("0 / 4", p.ProgressText);
        Assert.Equal("", p.CurrentPath);
        Assert.False(p.CanGoBack);
    }

    [Fact]
    public void StructurePractice_GoesDownByMediaAndAuthor_ThenBackUp()
    {
        var p = new GuidePracticeViewModel(PracticeTopic.Structure);
        Assert.Equal("0 / 3", p.ProgressText);
        Assert.Equal("フォルダー構成を試す", p.Heading);

        p.OpenCommand.Execute(Row(p, "30_manga"));
        p.OpenCommand.Execute(Row(p, "架空作者 (架空サークル)"));
        Assert.Equal("2 / 3", p.ProgressText);
        p.UpCommand.Execute(null);
        Assert.False(p.Missions[2].IsDone); // 一番上まで戻るまでは済まない
        p.UpCommand.Execute(null);

        Assert.True(p.IsComplete);
        Assert.Equal("3 / 3", p.ProgressText);
    }

    [Fact]
    public void KeepPractice_BlocksChangesInside_ButAllowsPuttingIn()
    {
        var p = new GuidePracticeViewModel(PracticeTopic.Keep);
        Assert.Equal("0 / 3", p.ProgressText);
        Assert.Equal("保管を試す", p.Heading);

        // 1. 30_manga を保管に（中は「保管（親から）」になる）
        p.SelectedItem = Row(p, "30_manga");
        p.SetHandlingCommand.Execute("keep");
        Assert.True(p.Missions[0].IsDone);
        Assert.Equal("保管", Row(p, "30_manga").HandlingText);
        p.OpenCommand.Execute(Row(p, "30_manga"));
        Assert.Equal("保管（親から）", Row(p, "架空作者 (架空サークル)").HandlingText);

        // 2. 保管の中で名前を変えようとすると止められる（名前はそのまま）
        p.OpenCommand.Execute(Row(p, "架空作者 (架空サークル)"));
        p.SelectedItem = Row(p, "202401 架空のまんが 第1巻.zip");
        p.StartRenameCommand.Execute(null);
        p.RenameText = "変えた名前.zip";
        p.CommitRenameCommand.Execute(null);
        Assert.Contains(p.Items, i => i.Name == "202401 架空のまんが 第1巻.zip");
        Assert.Contains("保管なので", p.Message);
        Assert.False(p.MessageIsError); // 止められるのが正しい動き
        Assert.True(p.Missions[1].IsDone);

        // 3. 受信箱の新作を、保管の作者のフォルダーへ入れる（入れるのはよい）
        var author = p.AllFolders.First(f => f.Node.Path == GuidePractice.AuthorFolder);
        p.UpCommand.Execute(null);
        p.UpCommand.Execute(null);
        p.OpenCommand.Execute(Row(p, GuidePractice.InboxName));
        p.MoveTo(Row(p, GuidePractice.NewManga), author);
        Assert.True(p.IsComplete);
        Assert.Equal("3 / 3", p.ProgressText);
    }


    /// <summary>v1.0.1: 入れる先の練習は受信箱の帯（v0.81.0）と同じく、メディアの ▾・最近使った先・探す で移す。</summary>
    [Fact]
    public void DestinationPractice_MenuRecentSearch_StopsTheConflict_AndTrashesIt()
    {
        var p = new DestinationPracticeViewModel();
        Assert.Equal("0 / 4", p.ProgressText);
        Assert.Equal(4, p.Inbox.Count);
        Assert.True(p.Steps[0].IsCurrent);
        Assert.Equal(["動画 ▾", "ドキュメント ▾"], p.Groups.Select(g => g.Header));
        var video = p.Groups[0];
        Assert.Equal(["20_anime", "70_youtube"], video.Tops.Select(t => t.Leaf));
        Assert.Equal(["動画: 20_anime › 架空の監督"], video.ChildrenOf(video.Tops.First()).Select(c => c.Label));
        Assert.Empty(p.Recents);

        // ▾ のメニューで押すとすぐ移り、最近使った先に出る
        p.MoveCommand.Execute(video.Tops.First());
        Assert.Equal(@"20_anime\架空アニメ - 03.mkv", Assert.Single(p.Moved).ToText);
        Assert.Equal("✓ 移しました", p.Moved[0].StateText);
        Assert.Equal("動画: 20_anime", Assert.Single(p.Recents).Label);
        Assert.True(p.Steps[0].IsDone);
        Assert.False(p.Steps[1].IsDone);

        // 最近使った先で 1 回で移す
        p.MoveRecentCommand.Execute(p.Recents[0]);
        Assert.Equal(@"20_anime\架空アニメ - 04.mkv", p.Moved[1].ToText);
        Assert.Single(p.Recents); // 同じ先は 1 つ
        Assert.True(p.Steps[1].IsDone);

        // 探す: 言葉をすべて含む先。見つからなければ「見つかりません」。Enter でいちばん上へ移して欄を消す
        p.Query = "存在しない";
        Assert.True(p.ShowNoResults);
        p.Query = "ドキュメント 架空作者";
        Assert.Equal("ドキュメント: 30_manga › 架空作者 (架空サークル)", Assert.Single(p.Results).Label);
        p.MoveToFirstResultCommand.Execute(null);
        Assert.Equal(@"30_manga\架空作者 (架空サークル)\架空のまんが 第3巻.zip", p.Moved[2].ToText);
        Assert.Equal("", p.Query);
        Assert.Empty(p.Results);
        Assert.Equal("ドキュメント: 30_manga › 架空作者 (架空サークル)", p.Recents[0].Label); // 新しい順
        Assert.True(p.Steps[2].IsDone);

        // 同じ名前があると止まって受信箱に残る（上書きしない）
        p.MoveCommand.Execute(p.Presets[0]);
        Assert.Equal(DestinationPracticeViewModel.Conflict, Assert.Single(p.Inbox).Name);
        Assert.Contains("上書きしません", p.Message);
        Assert.True(p.MessageIsError);
        Assert.False(p.Steps[3].IsDone);

        // ごみ箱へ（確認なし）
        p.DeleteCommand.Execute(null);
        Assert.Empty(p.Inbox);
        Assert.True(p.IsComplete);
        Assert.Equal("4 / 4", p.ProgressText);

        // 受信箱が空なら押しても何もしない
        p.MoveCommand.Execute(p.Presets[0]);
        Assert.True(p.MessageIsError);

        p.ResetCommand.Execute(null);
        Assert.Equal("0 / 4", p.ProgressText);
        Assert.Equal(4, p.Inbox.Count);
        Assert.Empty(p.Recents);
    }

    /// <summary>v1.0.1: 練習の「動画 ▾」のメニューは フォルダー ›（ここに入れる・中のフォルダー）で、押すと移す。</summary>
    [Fact]
    public void DestinationPracticeWindow_GroupMenu_ListsFoldersAndMoves() => UiThread.Run(() =>
    {
        var p = new DestinationPracticeViewModel();
        var window = new MediaShelf.App.Views.DestinationPracticeWindow(p);
        var menu = window.BuildMenu(p.Groups[0]);
        var tops = menu.Items.Cast<System.Windows.Controls.MenuItem>().ToList();
        Assert.Equal(["20__anime", "70__youtube"], tops.Select(t => (string)t.Header));
        var anime = tops[0].Items.Cast<System.Windows.Controls.MenuItem>().ToList();
        Assert.Equal(["ここに入れる", "架空の監督"], anime.Select(i => (string)i.Header));
        anime[1].Command.Execute(anime[1].CommandParameter);
        Assert.Equal(@"20_anime\架空の監督\架空アニメ - 03.mkv", Assert.Single(p.Moved).ToText);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public void Practice_FollowsTheAppRules()
    {
        var practice = GuidePractice.CreateSample();
        var inbox = practice.Find(GuidePractice.InboxName)!;
        var manga = practice.Find(@"30_manga")!;
        var author = practice.Find(GuidePractice.AuthorFolder)!;
        var first = author.Children.First();

        // 同じ名前は上書きしない・使えない文字・空・最後の「.」
        Assert.Contains("上書きしません", practice.Rename(first, "202402 架空のまんが 第2巻.zip"));
        Assert.NotNull(practice.Rename(first, "a:b.zip"));
        Assert.NotNull(practice.Rename(first, " "));
        Assert.NotNull(practice.Rename(first, "名前."));
        // 自分の中へは移さない・同じ場所・移動先に同じ名前
        Assert.NotNull(practice.Move(manga, author));
        Assert.NotNull(practice.Move(first, author));
        Assert.Null(practice.Move(practice.Find(@"@inbox\" + GuidePractice.NewManga)!, author));
        Assert.Equal(FolderHandling.Inbox, practice.HandlingOf(inbox));
        Assert.Equal(FolderHandling.Organize, practice.HandlingOf(author));

        // 保管: 中の名前の変更・移動・削除を止める。保管へ入れるのはよい。扱いは付け直せる
        Assert.False(practice.WasBlockedByKeep);
        Assert.Null(practice.SetHandling(manga, FolderHandling.Keep));
        Assert.Equal(FolderHandling.Keep, practice.HandlingOf(first));
        Assert.Equal(manga, practice.HandlingFrom(first));
        Assert.NotNull(practice.Rename(first, "x.zip"));
        Assert.NotNull(practice.Move(first, inbox));
        Assert.NotNull(practice.Delete(first));
        Assert.True(practice.WasBlockedByKeep);
        Assert.Contains(first, author.Children);
        Assert.Null(practice.Move(practice.Find(@"@inbox\20240301 - 架空の旅行記 [abcDEF12345].mp4")!, author));
        Assert.Null(practice.SetHandling(manga, null));
        Assert.Null(practice.Rename(first, "x.zip"));

        // ごみ箱へ: 木から外れ、元の場所を覚える。一番上は消せない
        Assert.Null(practice.Delete(practice.Find(@"@inbox\" + GuidePractice.Junk)!));
        Assert.Equal([@"@inbox\" + GuidePractice.Junk], practice.Trash);
        Assert.NotNull(practice.Delete(practice.Root));
    }

    [Fact]
    public void TreeRightClick_TargetsThatFolder_WithoutOpeningIt()
    {
        var p = new GuidePracticeViewModel();
        var manga = p.AllFolders.First(f => f.Node.Path == "30_manga");

        p.ContextTarget = manga;
        p.SetHandlingCommand.Execute("keep");

        Assert.Equal("", p.CurrentPath); // 開いていない
        Assert.Equal("保管", Row(p, "30_manga").HandlingText);
        Assert.Null(p.ContextTarget); // 一度使ったら外れる
    }

    [Fact]
    public void Guide_HasPracticeButtons_AndOpensThePracticeAsAModal()
    {
        var chapters = GuideDocument.Load(null);
        // v0.45.0: 章ごとに別の練習（同じ練習を何度も開かない）
        var withPractice = chapters.SelectMany(c => c.Blocks.Where(b => b.Kind == GuideBlockKind.Practice).Select(b => (c.Title, b.Target))).ToList();
        Assert.Equal([("フォルダーと名前", "構成"), ("作品のまとめ方とグループ", "まとめ方"), ("開く", "開く"), ("新着の整理", "新着の整理"), ("新着の整理", "入れる先"), ("保管とバックアップ", "保管")], withPractice); // v0.57.1: 部ごとに並べ替えた
        Assert.Equal("画面で試す", Assert.Single(GuideDocument.Parse("# 章\n[試す]")).Blocks.Single().Text);

        using var temp = new TempDirectory();
        var database = new CatalogDatabase(temp.Combine("library.db"));
        database.Migrate();
        var dialogs = new PracticeDialogs();
        var shell = TestShell.Flat(new ShellViewModel(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())),
            new NullOpener(), dialogs));

        shell.OpenPracticeCommand.Execute(null);
        shell.OpenPracticeCommand.Execute("新着の整理");
        shell.OpenPracticeCommand.Execute("構成");
        shell.OpenPracticeCommand.Execute("保管");
        shell.OpenPracticeCommand.Execute("入れる先");
        shell.OpenPracticeCommand.Execute("開く");

        Assert.Equal([PracticeTopic.Inbox, PracticeTopic.Inbox, PracticeTopic.Structure, PracticeTopic.Keep], dialogs.Shown.Select(s => s.Topic));
        Assert.Equal("0 / 4", Assert.Single(dialogs.PlanShown).ProgressText);
        Assert.Equal("0 / 5", Assert.Single(dialogs.OpenShown).ProgressText); // v0.49.0: 7 章の練習
        Assert.NotSame(dialogs.Shown[0], dialogs.Shown[1]); // 毎回最初の状態から
        Assert.Equal("1 / 4", dialogs.Shown[0].ProgressText); // 前の練習の進み具合は次の練習に持ち越さない（ShowPractice の中で 0 から始まるのを確かめた）
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class PracticeDialogs : IDialogService
    {
        public List<GuidePracticeViewModel> Shown { get; } = [];

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;

        public void ShowPractice(GuidePracticeViewModel practice)
        {
            // 開いた直後は 0 段。そのあと 1 段だけ進めておく
            Assert.StartsWith("0 / ", practice.ProgressText);
            Shown.Add(practice);
            practice.OpenCommand.Execute(practice.Items.First(i => i.Name == GuidePractice.InboxName));
        }

        public List<DestinationPracticeViewModel> PlanShown { get; } = [];

        public void ShowDestinationPractice(DestinationPracticeViewModel practice) => PlanShown.Add(practice);

        public List<OpenPracticeViewModel> OpenShown { get; } = [];

        public void ShowOpenPractice(OpenPracticeViewModel practice) => OpenShown.Add(practice);
    }
}
