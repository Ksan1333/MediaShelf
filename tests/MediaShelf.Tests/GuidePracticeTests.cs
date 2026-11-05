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
        Assert.Equal("受信箱から移す流れを試す", p.Heading);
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

    [Fact]
    public void PlanPractice_PlansByNumber_StopsTheConflict_AndMovesOnlyTheRest()
    {
        var p = new PlanPracticeViewModel();
        Assert.Equal("0 / 3", p.ProgressText);
        Assert.Equal(3, p.Inbox.Count);
        Assert.True(p.Steps[0].IsCurrent);

        // 番号で積む（選んでいる作品 → 次の作品へ進む）。ファイルはまだ動かない
        p.PlanCommand.Execute(1);
        Assert.Equal(@"20_anime\架空アニメ\架空アニメ - 03.mkv", Assert.Single(p.Planned).ToText);
        Assert.Contains("まだファイルは動いていません", p.Message);
        Assert.Empty(p.Moved);
        p.PlanCommand.Execute("2"); // ボタンの CommandParameter は文字
        p.PlanCommand.Execute(3);
        Assert.Empty(p.Inbox);
        Assert.True(p.Steps[0].IsDone);
        var conflict = p.Planned.Single(i => i.HasError);
        Assert.Equal(PlanPracticeViewModel.Conflict, conflict.Name);
        Assert.StartsWith("⚠", conflict.StateText);
        Assert.Contains("上書きしません", conflict.StateText);

        // 受信箱が空なら番号を押しても何も積まない
        p.PlanCommand.Execute(1);
        Assert.True(p.MessageIsError);

        // 止められた行を外す → 受信箱に戻る
        p.RemoveCommand.Execute(conflict);
        Assert.True(p.Steps[1].IsDone);
        Assert.Contains(conflict, p.Inbox);
        Assert.Null(conflict.Error);

        // 実行: 問題のない 2 件だけ移す
        p.ExecuteCommand.Execute(null);
        Assert.Equal(2, p.Moved.Count);
        Assert.All(p.Moved, i => Assert.Equal("✓ 移しました", i.StateText));
        Assert.True(p.IsComplete);
        Assert.Equal("3 / 3", p.ProgressText);

        p.ResetCommand.Execute(null);
        Assert.Equal("0 / 3", p.ProgressText);
        Assert.Equal(3, p.Inbox.Count);
    }

    [Fact]
    public void PlanPractice_ExecuteLeavesTheConflictInThePlan()
    {
        var p = new PlanPracticeViewModel();
        p.PlanCommand.Execute(1);
        p.PlanCommand.Execute(2);
        p.PlanCommand.Execute(3);

        p.ExecuteCommand.Execute(null);

        Assert.Equal(2, p.Moved.Count);
        Assert.Equal(PlanPracticeViewModel.Conflict, Assert.Single(p.Planned).Name); // 移さずに残す
        Assert.Contains("残しました", p.Message);
        Assert.False(p.IsComplete); // 外す段が済んでいない

        // 移せるものがない実行は止める
        var empty = new PlanPracticeViewModel();
        empty.ExecuteCommand.Execute(null);
        Assert.True(empty.MessageIsError);
    }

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
        Assert.Equal([("フォルダーと名前", "構成"), ("作品のまとめ方", "まとめ方"), ("一覧のグループ", "まとめ方"), ("開く", "開く"), ("受信箱", "受信箱"), ("整理の画面", "整理"), ("保管とバックアップ", "保管")], withPractice); // v0.57.1: 部ごとに並べ替えた
        Assert.Equal("画面で試す", Assert.Single(GuideDocument.Parse("# 章\n[試す]")).Blocks.Single().Text);

        using var temp = new TempDirectory();
        var database = new CatalogDatabase(temp.Combine("library.db"));
        database.Migrate();
        var dialogs = new PracticeDialogs();
        var shell = TestShell.Flat(new ShellViewModel(new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector())),
            new NullOpener(), dialogs));

        shell.OpenPracticeCommand.Execute(null);
        shell.OpenPracticeCommand.Execute("受信箱");
        shell.OpenPracticeCommand.Execute("構成");
        shell.OpenPracticeCommand.Execute("保管");
        shell.OpenPracticeCommand.Execute("整理");
        shell.OpenPracticeCommand.Execute("開く");

        Assert.Equal([PracticeTopic.Inbox, PracticeTopic.Inbox, PracticeTopic.Structure, PracticeTopic.Keep], dialogs.Shown.Select(s => s.Topic));
        Assert.Equal("0 / 3", Assert.Single(dialogs.PlanShown).ProgressText);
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

        public List<PlanPracticeViewModel> PlanShown { get; } = [];

        public void ShowPlanPractice(PlanPracticeViewModel practice) => PlanShown.Add(practice);

        public List<OpenPracticeViewModel> OpenShown { get; } = [];

        public void ShowOpenPractice(OpenPracticeViewModel practice) => OpenShown.Add(practice);
    }
}
