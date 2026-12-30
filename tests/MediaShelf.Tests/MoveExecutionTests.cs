using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 移動の計画の実行（§5.11 ③〜⑥。P4-1）。架空ライブラリを一時フォルダーに作って実際に移す。
/// 別ドライブは、同じドライブのまま「別のボリューム」とみなす部品で、コピー → 照合 → 確定 → 元を消す の手順を通す。
/// 障害（容量不足・使用中・取り消し・照合の失敗・実行直前の衝突・DB の失敗・再生中）と、中断した操作の復旧も再現する。
/// </summary>
public sealed class MoveExecutionTests : IDisposable
{
    private const string VideoPath = @"10_video\星見サークル; 夜明けの記録.mp4";
    private const string SubtitlePath = @"10_video\星見サークル; 夜明けの記録.ja.srt";
    private const string AudioFolder = @"40_voice\[RJ00000001] 架空の音声作品";

    private readonly TempDirectory _temp = new();
    private readonly FakeMoveEnvironment _environment = new();
    private readonly OperationJournal _journal;
    private readonly CatalogDatabase _database;
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly string _rootId;
    private readonly string _rootPath;
    private LibraryService _library;

    public MoveExecutionTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = CreateLibrary();
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _rootId = _library.AddRoot(_rootPath).Root!.Id;
        Rescan();
    }

    public void Dispose() => _temp.Dispose();

    private LibraryService CreateLibrary(Action<string>? afterFileCopied = null) =>
        new(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), _journal)
        {
            MoveEnvironment = _environment,
            AfterFileCopied = afterFileCopied,
        };

    private void Rescan() => _library.ScanRoot(_library.GetRoots().Single());

    private string Full(string relative) => Path.Combine(_rootPath, relative);

    private WorkSummary Work(string sourcePath) => _library.ListWorks().Single(w => w.SourcePath == sourcePath);

    private (string Folder, string? NewFolder) _target = ("", null);

    /// <summary>移す作品と入れる先を決める（v0.81.0 から計画はないので、次の Execute で使う入れる先を覚えるだけ）。</summary>
    private (WorkSummary Work, string Folder) Plan(string sourcePath, string folder, string? newFolder = null)
    {
        _target = (folder, newFolder);
        return (Work(sourcePath), folder);
    }

    private MoveResult Execute(WorkSummary work, bool busy = false, CancellationToken cancellationToken = default) =>
        _library.MoveWorkTo(work, _rootId, _target.Folder, _library.GetRoots(), busy, null, cancellationToken, _target.NewFolder);

    private string[] PartialFiles() =>
        Directory.GetFileSystemEntries(_rootPath, "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories);

    private string[] States(string operation) => [.. _journal.ReadAll().Where(e => e.Operation == operation).Select(e => e.State)];

    /// <summary>メディア「アニメ」に 20_anime を登録して、受信箱（10_video）の画面を出す。</summary>
    private ShellViewModel InboxShell(Dialogs dialogs, ViewSettingsStore? settings = null)
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        if (!_library.GetMediaDefinitions().Any(m => m.Name == "アニメ"))
            _library.AddMediaDefinition("アニメ", "tv", MediaKind.Video, ["mp4", "mkv"], [new MediaFolder(_rootId, "20_anime")], null);
        var shell = TestShell.Unhurried(TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs, settings: settings)));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        return shell;
    }

    private static MoveDestination Anime(ShellViewModel shell) => shell.Destinations.Single(d => d.Header == "アニメ: 20_anime");

    /// <summary>
    /// 2026-11-22 ユーザー指摘「整理で移動したとき、フォルダごと移動してる節がある。中身のファイルだけを移動してほしい」・回答「新着の整理の移動だけ・本はそのまま」:
    /// 新着の整理のフォルダーの作品は、中身だけを入れる先へ移し、空になった元のフォルダーは消す。入れる先を走査して中身を作品にする。
    /// </summary>
    [Fact]
    public async Task InboxFolderWork_MovesOnlyItsContents()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "40_voice", FolderHandling.Inbox, null));
        var shell = InboxShell(new Dialogs());
        var folder = shell.Works.Single(w => w.Work.SourcePath == AudioFolder);
        Assert.True(LibraryService.MovesContents(folder.Work, _library.GetRoots()));
        shell.SelectedItem = folder;

        await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.False(Directory.Exists(Full(AudioFolder))); // 空になった元のフォルダーは消す
        Assert.True(File.Exists(Full(@"20_anime\cover.jpg")));
        Assert.True(File.Exists(Full(@"20_anime\mp3\01 はじまり.mp3")));
        Assert.False(Directory.Exists(Full(@"20_anime\[RJ00000001] 架空の音声作品"))); // フォルダーごとは移さない
        Assert.DoesNotContain(_library.ListWorks(), w => w.Id == folder.Work.Id);
        Assert.Contains(_library.ListWorks(), w => w.SourcePath.StartsWith(@"20_anime\mp3", StringComparison.OrdinalIgnoreCase)
            || w.SourcePath.Equals(@"20_anime\mp3", StringComparison.OrdinalIgnoreCase)); // 入れる先を走査して作品にした
        Assert.Contains("へ移しました", shell.StatusText);
    }

    /// <summary>
    /// 2026-12-01 ユーザー指摘「その他へ移したのに、Chichichichi を移したことになった」: 前に右クリックしたカードの作品（メニューの相手）が
    /// 忘れられずに残っていても、作品の右クリックのメニューを開いたら忘れ、「入れる先」は選んだ作品を移す。
    /// </summary>
    [Fact]
    public async Task WorkMenu_IgnoresLeftoverCardMenuTargets()
    {
        var shell = InboxShell(new Dialogs());
        var decoy = shell.Works.Single(w => w.Work.SourcePath == @"10_video\ABC-123 架空の品番作品 (1).mp4");
        var chosen = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        decoy.GroupLabel = "架空のまとまり";
        shell.PrepareCardMenu(new GroupHeaderRow("架空のまとまり", 1, IsCollapsed: false, Kind: null)); // 閉じても忘れなかったカードのメニュー

        shell.SelectedItem = chosen;
        shell.ForgetCardMenu(); // 作品の右クリックのメニューを開いた
        await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"10_video\ABC-123 架空の品番作品 (1).mp4"))); // カードの作品は移さない

        // 2026-12-01 ユーザー指摘「Ctrl+Z を押しても戻せなかった」: 入れる先へ移した作品も Ctrl+Z で元の場所へ戻せる（作品 ID は同じまま）
        Assert.Contains("Ctrl+Z", shell.StatusText);
        await shell.UndoCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(VideoPath, _library.ListWorks().Single(w => w.Id == chosen.Work.Id).SourcePath);
    }

    /// <summary>
    /// 2026-12-01 ユーザー指摘「F4U の作者別で性処理メイドさんを移そうとすると、今日はダメって言いましたよねが移されそうになる」:
    /// 作者別の欄の作品の右クリックの「入れる先」は、一覧で選んでいる作品ではなく、右クリックした作品を移す。
    /// </summary>
    [Fact]
    public async Task AuthorPageWorkMenu_MovesTheClickedWork_NotTheListSelection()
    {
        var shell = InboxShell(new Dialogs());
        var selectedInList = shell.Works.Single(w => w.Work.SourcePath == @"10_video\ABC-123 架空の品番作品 (1).mp4");
        var clicked = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = selectedInList;

        shell.PrepareWorkMenu(clicked); // 作者別の欄の作品のメニューを開いた
        await shell.MoveToCommand.ExecuteAsync(Anime(shell));
        shell.EndCardMenu(clicked);

        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"10_video\ABC-123 架空の品番作品 (1).mp4"))); // 一覧で選んでいた作品は移さない
    }

    /// <summary>画像だけのフォルダー（1 冊の本）は、新着の整理でもフォルダーのまま移す。新着の整理でなければ今までどおりフォルダーごと。</summary>
    [Fact]
    public void MovesContents_KeepsImageBooksAndNonInboxFoldersWhole()
    {
        var book = _temp.Combine("本");
        Directory.CreateDirectory(book);
        File.WriteAllBytes(Path.Combine(book, "001.png"), [1]);
        File.WriteAllBytes(Path.Combine(book, "002.jpg"), [1]);
        File.WriteAllText(Path.Combine(book, "readme.txt"), "説明");
        Assert.True(MovePlanner.IsImageBook(book));
        File.WriteAllBytes(Path.Combine(book, "おまけ.mp4"), [1]);
        Assert.False(MovePlanner.IsImageBook(book));

        Assert.False(LibraryService.MovesContents(Work(AudioFolder), _library.GetRoots())); // 新着の整理ではない
    }

    /// <summary>入れる先に同じ名前のものがあれば、何も移さない（上書きしない）。</summary>
    [Fact]
    public void MoveFolderContents_NeverOverwrites()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "40_voice", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Full("20_anime"));
        File.WriteAllText(Full(@"20_anime\cover.jpg"), "先にある");

        var result = _library.MoveFolderContentsTo(Work(AudioFolder), _rootId, "20_anime", _library.GetRoots());

        Assert.Contains("同じ名前の「cover.jpg」", result.Error);
        Assert.True(File.Exists(Full(AudioFolder + @"\mp3\01 はじまり.mp3")));
        Assert.Equal("先にある", File.ReadAllText(Full(@"20_anime\cover.jpg")));
    }

    /// <summary>2026-11-12: 新着の整理の左のツリー。複数選んだ作品をフォルダーに落とすと、全部そこへ移す。開いたフォルダーは移したあとも開いたまま。</summary>
    [Fact]
    public async Task FolderTree_DropsSelectedWorksIntoASubfolder_AndKeepsTheTreeOpen()
    {
        var shell = InboxShell(new Dialogs { ConfirmResult = false });
        Assert.True(shell.DestinationGroups.Single(g => g.Header == "アニメ").IsExpanded); // メディアのまとまりは開いておく
        Assert.Equal("20_anime", shell.Destinations.Single(d => d.Header == "アニメ: 20_anime").TreeHeader); // 「アニメ: 」は付けない
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(c => c.Label == "動画")); // 新着の整理はメディアのカードから
        // カードに入ると、ツリーはそのメディア（動画: デモライブラリ）だけ
        var top = Assert.Single(Assert.Single(shell.DestinationGroups).Children);
        top.IsExpanded = true; // 開くと中のフォルダーを読む
        await top.EnsureLoadedAsync();
        var anime = top.Children.Single(c => c.Kind == DestinationKind.Folder && c.Header == "20_anime");
        Assert.All(top.Children.Where(c => c.IsHere), c => Assert.False(c.IsTreeNode)); // ツリーでは右クリックに出す
        anime.IsExpanded = true;
        await anime.EnsureLoadedAsync();
        var sub = anime.Children.Single(c => c.Kind == DestinationKind.Folder && c.Header == "架空アニメ");
        Assert.True(sub.IsLeaf); // 中にフォルダーがない: ツリーでは開くしるしを出さない（2026-11-20）
        Assert.Empty(sub.Children);

        var first = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        var second = shell.Works.Single(w => w.Work.SourcePath == @"10_video\ABC-123 架空の品番作品 (1).mp4");
        shell.SelectCommand.Execute(first);
        shell.ToggleSelectCommand.Execute(second);
        var dragged = shell.DragTargetsOf(second);
        Assert.Equal(2, dragged.Count);

        await shell.DropOnDestinationAsync(dragged, sub);

        Assert.True(File.Exists(Full(@"20_anime\架空アニメ\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\架空アニメ\ABC-123 架空の品番作品 (1).mp4")));
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == first.Work.Id || w.Work.Id == second.Work.Id);
        // 開いていたフォルダーは閉じずに読み直し、同じ項目を使う
        Assert.Same(top, Assert.Single(Assert.Single(shell.DestinationGroups).Children));
        Assert.True(top.IsExpanded);
        await top.EnsureLoadedAsync();
        Assert.Contains(top.Children, c => ReferenceEquals(c, anime));
        await anime.EnsureLoadedAsync();
        Assert.Contains(anime.Children, c => ReferenceEquals(c, sub));
    }

    [Fact]
    public async Task InboxDestination_MovesAtOnce_WithoutConfirmation_KeepingTheIdTagsAndNoDuplicates()
    {
        var work = Work(VideoPath);
        _library.SetWorkTags(work, ["ジャンル:SF"]);
        var before = _library.ListWorks().Count;
        var dialogs = new Dialogs { ConfirmResult = false };
        var shell = InboxShell(dialogs);
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.Equal(0, dialogs.Confirmed); // 確認なしですぐ移す（2026-11-06 ユーザー決定）
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == work.Id); // 新着の整理から外れた

        Assert.False(File.Exists(Full(VideoPath)));
        Assert.False(File.Exists(Full(SubtitlePath)));
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.ja.srt")));
        var moved = _library.ListWorks().Single(w => w.Id == work.Id);
        Assert.Equal(@"20_anime\星見サークル; 夜明けの記録.mp4", moved.SourcePath);
        Assert.Equal(["ジャンル:SF"], moved.Tags);
        Assert.Equal(["planned", "done"], States("move"));
        Assert.Contains("へ移しました", shell.StatusText);

        Rescan();
        Assert.Equal(before, _library.ListWorks().Count); // 再走査で重複しない
        Assert.Equal(work.Id, Work(@"20_anime\星見サークル; 夜明けの記録.mp4").Id);
    }

    [Fact]
    public void Execute_MakesTheNewFolder()
    {
        var (work, _) = Plan(@"10_video\ABC-123 架空の品番作品 (1).mp4", "30_manga", "新しい作者 (新しいサークル)");

        var result = Execute(work);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(File.Exists(Full(@"30_manga\新しい作者 (新しいサークル)\ABC-123 架空の品番作品 (1).mp4")));
    }

    [Fact]
    public void Execute_CrossVolume_CopiesVerifiesThenRemovesTheOriginal()
    {
        _environment.Same = false;
        var (work, _) = Plan(VideoPath, "20_anime");
        var hash = MoveExecutor.Hash(Full(VideoPath));

        var result = Execute(work);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(File.Exists(Full(VideoPath)));
        Assert.False(File.Exists(Full(SubtitlePath)));
        Assert.Equal(hash, MoveExecutor.Hash(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Empty(PartialFiles());
        Assert.Equal(["planned", "copied", "done"], States("copy-move"));
    }

    [Fact]
    public void Execute_CrossVolume_MovesAWholeFolderWork()
    {
        _environment.Same = false;
        var (work, _) = Plan(AudioFolder, "90_other");
        var files = Directory.GetFiles(Full(AudioFolder), "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Full(AudioFolder), f)).Order().ToList();

        var result = Execute(work);

        Assert.True(result.Succeeded, result.Error);
        Assert.False(Directory.Exists(Full(AudioFolder)));
        var target = Full(@"90_other\[RJ00000001] 架空の音声作品");
        Assert.Equal(files, Directory.GetFiles(target, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(target, f)).Order().ToList());
        Assert.Equal(@"90_other\[RJ00000001] 架空の音声作品", _library.ListWorks().Single(w => w.Id == work.Id).SourcePath);
    }

    /// <summary>別のドライブへ移すとき、読み取り専用のファイルも元に残さず、隠しファイルの印も付いていく。</summary>
    [Fact]
    public void Execute_CrossVolume_MovesReadOnlyAndHiddenFiles()
    {
        _environment.Same = false;
        var (work, _) = Plan(AudioFolder, "90_other");
        var file = Directory.GetFiles(Full(AudioFolder), "*", SearchOption.AllDirectories)[0];
        var target = Path.Combine(Full(@"90_other\[RJ00000001] 架空の音声作品"), Path.GetRelativePath(Full(AudioFolder), file));
        File.SetAttributes(file, FileAttributes.ReadOnly | FileAttributes.Hidden);
        try
        {
            var result = Execute(work);

            Assert.Equal((true, null), (result.Succeeded, result.Leftover));
            Assert.False(Directory.Exists(Full(AudioFolder)));
            Assert.Equal(FileAttributes.ReadOnly | FileAttributes.Hidden, File.GetAttributes(target) & (FileAttributes.ReadOnly | FileAttributes.Hidden));
        }
        finally
        {
            if (File.Exists(target))
                File.SetAttributes(target, FileAttributes.Normal); // 一時フォルダーを片付けられるように
        }
    }

    [Fact]
    public void Execute_CrossVolume_KeepsTheOriginal_WhenTheCopyDoesNotMatch()
    {
        _environment.Same = false;
        _library = CreateLibrary(partial => File.AppendAllText(partial, "壊れた"));
        var (work, _) = Plan(VideoPath, "20_anime");

        var result = Execute(work);

        Assert.False(result.Succeeded);
        Assert.Contains("照合に失敗", result.Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.True(File.Exists(Full(SubtitlePath)));
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Empty(PartialFiles());
        Assert.Equal(["planned", "failed"], States("copy-move"));
    }

    [Fact]
    public void Execute_CrossVolume_Cancelled_RemovesTheCopyAndKeepsTheOriginal()
    {
        _environment.Same = false;
        using var cancel = new CancellationTokenSource();
        _library = CreateLibrary(_ => cancel.Cancel());
        var (work, _) = Plan(VideoPath, "20_anime");

        var result = Execute(work, cancellationToken: cancel.Token);

        Assert.Contains("取り消しました", result.Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(PartialFiles());
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(["planned", "cancelled"], States("copy-move"));
    }

    [Fact]
    public void Execute_CrossVolume_RefusesWhenTheDriveIsFull()
    {
        _environment.Same = false;
        _environment.Free = 1_000;
        var (work, _) = Plan(VideoPath, "20_anime");

        var result = Execute(work);

        Assert.Contains("空き容量が足りません", result.Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(PartialFiles());
    }

    [Fact]
    public void Execute_SameVolume_FileInUse_RollsBackWhatWasMoved()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        using (new FileStream(Full(SubtitlePath), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var result = Execute(work);

            Assert.False(result.Succeeded);
            Assert.Contains("使用中", result.Error);
        }
        Assert.True(File.Exists(Full(VideoPath))); // 先に移した本体も元に戻っている
        Assert.True(File.Exists(Full(SubtitlePath)));
        Assert.False(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(["planned", "failed"], States("move"));
    }

    [Fact]
    public void Execute_RechecksJustBefore_AndNeverOverwrites()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        File.WriteAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4"), "あとから作られたファイル");

        var result = Execute(work);

        Assert.Contains("同じ名前", result.Error);
        Assert.Equal("あとから作られたファイル", File.ReadAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public void Execute_RefusesKeptFolders_AndDefersBusyWorks()
    {
        var (work, _) = Plan(VideoPath, "20_anime");

        Assert.Contains("延期", Execute(work, busy: true).Error);
        Assert.True(File.Exists(Full(VideoPath)));

        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Keep, null));
        Assert.Contains("保管", Execute(Work(VideoPath)).Error);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_journal.ReadAll());
    }

    [Fact]
    public void Execute_ReportsADatabaseFailure_AfterTheFilesMoved()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        _library.ExcludeWorks([work]); // DB から作品の記録を消して、反映を失敗させる

        var result = Execute(work);

        Assert.True(result.Succeeded);
        Assert.Contains("DB の更新に失敗", result.Leftover);
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
    }

    [Fact]
    public void Recovery_FindsAnInterruptedCopy_AndCleansUpOnlyThePartialCopy()
    {
        // 別ドライブへのコピーの途中で止まった状態（ジャーナルは planned のまま、途中のコピーが残っている）
        var to = Full(@"20_anime\星見サークル; 夜明けの記録.mp4");
        File.WriteAllText(to + MoveExecutor.PartialSuffix, "途中まで");
        _journal.Append(new JournalEntry("op-1", DateTime.UtcNow, "copy-move", "planned", [new PlannedMove(Full(VideoPath), to)]));

        var found = Assert.Single(_library.FindInterrupted());
        Assert.True(found.CanCleanUp);
        Assert.Contains("コピーの途中", found.Advice);

        // 途中のコピーがあるうちは、同じ移動先へ移さない
        var (work, _) = Plan(VideoPath, "20_anime");
        Assert.Contains("中断した操作", Execute(work).Error);

        Assert.Null(_library.CleanUpInterrupted(found));
        Assert.Empty(PartialFiles());
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_library.FindInterrupted());
        Assert.True(Execute(Work(VideoPath)).Succeeded);
    }

    /// <summary>
    /// 2026-11-23 ユーザー指摘「途中で止まった操作が１件ずつしか出ないのが気になる」: 見出しに件数を出し、2 件以上なら「すべて片付ける」でまとめて外す
    /// （片付けられるものは途中のコピーを消し、ほかは確認したことにする。元には触れない）。
    /// </summary>
    [Fact]
    public void Recovery_ResolvesAllAtOnce() => UiThread.Run(async () =>
    {
        var to = Full(@"20_anime\星見サークル; 夜明けの記録.mp4");
        File.WriteAllText(to + MoveExecutor.PartialSuffix, "途中まで");
        _journal.Append(new JournalEntry("op-1", DateTime.UtcNow, "copy-move", "planned", [new PlannedMove(Full(VideoPath), to)]));
        _journal.Append(new JournalEntry("op-2", DateTime.UtcNow, "rename", "planned", [new PlannedMove(@"a\b.mp4", @"a\c.mp4")]));
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs()));
        shell.LoadInterrupted();
        Assert.Equal((2, true), (shell.Interrupted.Count, shell.HasManyInterrupted));
        shell.SelectedNav = shell.NavItems.Single(n => n.IsBackup);

        await shell.ResolveAllInterruptedCommand.ExecuteAsync(null);

        Assert.Empty(shell.Interrupted);
        Assert.False(shell.HasInterrupted);
        Assert.Empty(PartialFiles());
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Empty(_library.FindInterrupted());
    });

    [Fact]
    public void Recovery_ClassifiesWhatHappened()
    {
        var to = Full(@"20_anime\new.mp4");
        _journal.Append(new JournalEntry("not-started", DateTime.UtcNow, "move", "planned", [new PlannedMove(Full(VideoPath), to)]));
        File.Copy(Full(SubtitlePath), Full(@"20_anime\copied.srt"));
        _journal.Append(new JournalEntry("copied", DateTime.UtcNow, "copy-move", "copied", [new PlannedMove(Full(SubtitlePath), Full(@"20_anime\copied.srt"))]));
        _journal.Append(new JournalEntry("rename", DateTime.UtcNow, "rename", "planned", [new PlannedMove(@"a\b.mp4", @"a\c.mp4")]));
        _journal.Append(new JournalEntry("finished", DateTime.UtcNow, "move", "planned", [new PlannedMove(Full("x.mp4"), Full("y.mp4"))]));
        _journal.Append(new JournalEntry("finished", DateTime.UtcNow, "move", "done", [new PlannedMove(Full("x.mp4"), Full("y.mp4"))]));

        var found = _library.FindInterrupted().ToDictionary(o => o.Id);

        Assert.Equal(3, found.Count);
        Assert.Contains("始まる前", found["not-started"].Advice);
        Assert.Contains("どちらを残すか", found["copied"].Advice);
        Assert.False(found["copied"].CanCleanUp);
        Assert.Contains("再走査", found["rename"].Advice);

        _library.ResolveInterrupted(found["rename"]);
        Assert.Equal(2, _library.FindInterrupted().Count);
    }


    /// <summary>
    /// 入れる先の中のフォルダーのメニュー。中にフォルダーがないフォルダー（いちばん下）は下の段を出さずに、押すとすぐ移す
    /// （2026-11-20 ユーザー希望「最下層のフォルダをタップしたら、自動でそこに入れるようにしたい」）。
    /// </summary>
    [Fact]
    public async Task InboxDestination_SubfolderMenu_ListsFolders_AndALeafMovesAtOnce()
    {
        Directory.CreateDirectory(Full(@"20_anime\作品A"));
        Directory.CreateDirectory(Full(@"20_anime\作品B\第1期"));
        Directory.CreateDirectory(Full(@"20_anime\作品C\.hidden"));
        File.SetAttributes(Full(@"20_anime\作品C\.hidden"), FileAttributes.Directory | FileAttributes.Hidden);
        Directory.CreateDirectory(Full(@"20_anime\.hidden"));
        File.SetAttributes(Full(@"20_anime\.hidden"), FileAttributes.Directory | FileAttributes.Hidden);
        var existing = Directory.GetDirectories(Full("20_anime")).Select(d => Path.GetFileName(d))
            .Where(n => n is not ("作品A" or "作品B" or "作品C" or ".hidden")).ToList();
        var shell = InboxShell(new Dialogs());
        var anime = Anime(shell);
        Assert.Equal([DestinationKind.Here, DestinationKind.NewFolder, DestinationKind.Placeholder], anime.Children.Select(c => c.Kind)); // 開くまで読まない

        await anime.EnsureLoadedAsync();

        Assert.Equal(["ここに入れる", "新しいフォルダーを作って入れる…"], anime.Children.Take(2).Select(c => c.Header));
        // 隠しフォルダーは出さない。名前はエクスプローラーと同じ順（2026-11-20。ja-JP では「架空」が「作品」より先）
        Assert.Equal([.. existing.Concat(["作品A", "作品B", "作品C"]).Order(ExplorerOrder.Instance)], anime.Children.Skip(2).Select(c => c.Header));
        // 中にフォルダーがない（隠しフォルダーしかない）フォルダーは、いちばん下: 下の段を出さず、押すとすぐ移す
        var leaf = anime.Children.Single(c => c.Header == "作品A");
        Assert.True(leaf.IsLeaf);
        Assert.True(leaf.IsAction);
        Assert.Empty(leaf.Children);
        Assert.EndsWith(@"20_anime\作品A", leaf.FolderText);
        Assert.True(anime.Children.Single(c => c.Header == "作品C").IsLeaf);
        // 中にフォルダーがあるフォルダーは、今までどおり開くと「ここに入れる」と中のフォルダー
        var folder = anime.Children.Single(c => c.Header == "作品B");
        Assert.False(folder.IsLeaf);
        Assert.False(folder.IsAction);
        await folder.EnsureLoadedAsync();
        Assert.Equal(["ここに入れる", "新しいフォルダーを作って入れる…", "第1期"], folder.Children.Select(c => c.Header));
        Assert.True(folder.Children[2].IsLeaf);

        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        await shell.MoveToCommand.ExecuteAsync(leaf);

        Assert.True(File.Exists(Full(@"20_anime\作品A\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\作品A\星見サークル; 夜明けの記録.ja.srt")));
        Assert.Contains(@"20_anime\作品A」へ移しました", shell.StatusText);
    }

    [Fact]
    public async Task InboxDestination_NeverOverwrites_AndKeepsTheWorkInTheInbox()
    {
        Directory.CreateDirectory(Full("20_anime"));
        File.WriteAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4"), "先にある");
        var shell = InboxShell(new Dialogs());
        var video = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = video;

        await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Equal("先にある", File.ReadAllText(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Contains(shell.Works, w => w.Work.Id == video.Work.Id);
        Assert.Contains("移せませんでした", shell.StatusText);
    }

    /// <summary>
    /// 2026-11-20: 操作の記録（operations.jsonl）をほかのプログラムが開いたままで書けないときは、例外で抜けずに「移せませんでした」を出し、
    /// 作品は新着の整理に残す（前は例外がそのまま抜けて何も知らせなかった。crash.log の「画面の処理の例外」）。中断した操作の一覧も、読めなければ前のまま。
    /// </summary>
    [Fact]
    public async Task InboxDestination_WhenTheJournalCannotBeWritten_ReportsItAndKeepsTheWork()
    {
        var shell = InboxShell(new Dialogs());
        var video = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = video;
        Directory.CreateDirectory(Path.GetDirectoryName(_journal.FilePath)!);

        using (new FileStream(_journal.FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            await shell.MoveToCommand.ExecuteAsync(Anime(shell));

        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Contains(shell.Works, w => w.Work.Id == video.Work.Id);
        Assert.Contains("移せませんでした", shell.StatusText);
    }

    [Fact]
    public void Destinations_SkipInboxFolders_HiddenMedia_AndDuplicates()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        _library.AddMediaDefinition("受信", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "10_video")], null);
        _library.AddMediaDefinition("アニメ", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "20_anime")], null);
        _library.AddMediaDefinition("アニメ2", "tv", MediaKind.Video, ["mkv"], [new MediaFolder(_rootId, "20_anime")], null);
        var hidden = _library.AddMediaDefinition("隠す", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "30_manga")], null);
        _library.UpdateMediaDefinition(hidden.Id, hidden.Name, hidden.Icon, true);
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs()));
        shell.Reload();

        Assert.Contains(shell.Destinations, d => d.Header == "アニメ: 20_anime");
        Assert.DoesNotContain(shell.Destinations, d => d.Header.StartsWith("アニメ2", StringComparison.Ordinal)); // 同じフォルダーは 1 つ
        Assert.DoesNotContain(shell.Destinations, d => d.Header.StartsWith("受信", StringComparison.Ordinal)); // 新着の整理のフォルダーは入れる先にしない
        Assert.DoesNotContain(shell.Destinations, d => d.Header.StartsWith("隠す", StringComparison.Ordinal));
    }

    /// <summary>v0.81.0（2026-11-06 ユーザー回答「メディアごとに▾」）: 帯はメディアごとのまとまり。中はそのメディアのフォルダー。</summary>
    [Fact]
    public void DestinationGroups_AreOnePerMedia_WithTheirFolders()
    {
        _library.AddMediaDefinition("まんが", "book", MediaKind.Manga, ["zip"], [new MediaFolder(_rootId, "30_manga"), new MediaFolder(_rootId, "90_other")], null);
        var shell = InboxShell(new Dialogs());

        var manga = shell.DestinationGroups.Single(g => g.Header == "まんが");
        Assert.Equal(DestinationKind.Group, manga.Kind);
        Assert.Equal(["まんが: 30_manga", "まんが: 90_other"], manga.Children.Select(c => c.Header));
        Assert.Contains(shell.DestinationGroups, g => g.Header == "アニメ" && g.Children.Single().Header == "アニメ: 20_anime");
        Assert.False(manga.CanMoveHere); // まとまりは押しても移さない
        Assert.Equal([.. shell.DestinationGroups, shell.NewFolderDestination], shell.DestinationMenu); // 最近使った先がまだないとき
    }

    /// <summary>v0.81.0（「最近使った先を帯に出す」）: 移した先（中のフォルダーも）を新しい順に 5 つまで覚え、次の起動でも出す。押すとすぐ移す。</summary>
    [Fact]
    public async Task RecentDestinations_RememberTheFoldersUsed_AndMoveAtOnce()
    {
        Directory.CreateDirectory(Full(@"20_anime\作品A"));
        var settings = new ViewSettingsStore(_temp.Combine("data", "settings.json"));
        var shell = InboxShell(new Dialogs(), settings);
        Assert.Empty(shell.RecentDestinations);
        var anime = Anime(shell);
        await anime.EnsureLoadedAsync();
        var sub = anime.Children.Single(c => c.Header == "作品A");
        Assert.True(sub.IsLeaf); // 中にフォルダーがないので、押すとすぐ移す
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        await shell.MoveToCommand.ExecuteAsync(sub);

        var recent = Assert.Single(shell.RecentDestinations);
        Assert.Equal("アニメ: 20_anime › 作品A", recent.Header);
        Assert.Equal("最近: アニメ: 20__anime › 作品A", recent.MenuHeader);
        Assert.Equal(DestinationKind.Recent, shell.DestinationMenu[0].Kind);

        // 次の起動でも出る。押すとすぐ移す
        var again = InboxShell(new Dialogs(), settings);
        var next = again.Works.First(w => w.Work.SourcePath.StartsWith(@"10_video\", StringComparison.Ordinal) && w.Work.Kind == MediaKind.Video);
        again.SelectedItem = next;
        await again.MoveToCommand.ExecuteAsync(Assert.Single(again.RecentDestinations));
        Assert.True(File.Exists(Full(Path.Combine(@"20_anime\作品A", Path.GetFileName(next.Work.SourcePath)))));

        // 6 つ目を入れると古いものから消える
        for (var i = 0; i < 6; i++)
        {
            Directory.CreateDirectory(Full($@"20_anime\f{i}"));
            File.WriteAllText(Full($@"10_video\追加{i}.mp4"), "x");
        }
        Rescan();
        var many = InboxShell(new Dialogs(), settings);
        for (var i = 0; i < 6; i++)
        {
            await Anime(many).EnsureLoadedAsync(); // 移すたびに入れる先を作り直す（中は開いたときに読む）
            var folder = Anime(many).Children.Single(c => c.Header == $"f{i}");
            many.SelectedItem = many.Works.Single(w => w.Work.SourcePath == $@"10_video\追加{i}.mp4");
            await many.MoveToCommand.ExecuteAsync(folder);
        }
        Assert.Equal(ShellViewModel.RecentDestinationLimit, many.RecentDestinations.Count);
        Assert.Equal(["アニメ: 20_anime › f5", "アニメ: 20_anime › f4", "アニメ: 20_anime › f3", "アニメ: 20_anime › f2", "アニメ: 20_anime › f1"],
            many.RecentDestinations.Select(r => r.Header));
    }

    /// <summary>v0.81.0（「名前で検索して選ぶ」）: 入れる先の中のフォルダーまで名前で探せ、Enter でいちばん上の先へ移す。移したら欄を消す。</summary>
    [Fact]
    public async Task DestinationSearch_FindsNestedFolders_AndEnterMovesToTheFirst()
    {
        Directory.CreateDirectory(Full(@"20_anime\架空の監督\秋の架空作品"));
        Directory.CreateDirectory(Full(@"20_anime\別の作品"));
        var shell = InboxShell(new Dialogs());
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        shell.DestinationQuery = "秋の";
        await shell.SearchDestinationsAsync();

        var found = Assert.Single(shell.DestinationResults);
        Assert.Equal("アニメ: 20_anime › 架空の監督 › 秋の架空作品", found.Header);
        Assert.Equal(DestinationKind.Found, found.Kind);

        shell.DestinationQuery = "架空 秋"; // 空白で区切るとすべてを含むもの
        await shell.SearchDestinationsAsync();
        Assert.Single(shell.DestinationResults);

        shell.DestinationQuery = "見つからない名前";
        await shell.SearchDestinationsAsync();
        Assert.True(shell.ShowNoDestinationResults);

        shell.DestinationQuery = "秋の";
        await shell.SearchDestinationsAsync();
        await shell.MoveToFirstResultCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Full(@"20_anime\架空の監督\秋の架空作品\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal("", shell.DestinationQuery);
        Assert.Empty(shell.DestinationResults);
    }

    /// <summary>
    /// 2026-11-20: メディアのまとまり（「動画 ▾」）は、開いたときに対象フォルダーがいちばん下かを確かめる（作ったときには読まない。
    /// 入れる先を作り直すたびに、止まっているドライブを起こさないため）。いちばん下の対象フォルダーは押すとすぐ移し、中にフォルダーができたら開くフォルダーに戻す。
    /// </summary>
    [Fact]
    public async Task DestinationGroup_ChecksItsFoldersWhenOpened_AndALeafFolderMovesAtOnce()
    {
        Directory.CreateDirectory(Full("95_sorted"));
        _library.AddMediaDefinition("仕分け", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "95_sorted"), new MediaFolder(_rootId, "30_manga")], null);
        var shell = InboxShell(new Dialogs());
        var group = shell.DestinationGroups.Single(g => g.Header == "仕分け");
        var sorted = group.Children.Single(c => c.RelativePath == "95_sorted");
        var manga = group.Children.Single(c => c.RelativePath == "30_manga");
        Assert.False(sorted.IsLeaf); // 作っただけでは読まない

        await group.EnsureLoadedAsync();

        Assert.True(sorted.IsLeaf);
        Assert.True(sorted.IsAction);
        Assert.Empty(sorted.Children);
        Assert.False(manga.IsLeaf); // 中にフォルダーがある
        Assert.Equal([DestinationKind.Here, DestinationKind.NewFolder, DestinationKind.Placeholder], manga.Children.Select(c => c.Kind));
        // ビューアの帯（見ている作品を移す）のまとまりも同じ
        var action = shell.ActionDestinationGroups.Single(g => g.Header == "仕分け");
        await action.EnsureLoadedAsync();
        Assert.True(action.Children.Single(c => c.RelativePath == "95_sorted").IsLeaf);

        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        await shell.MoveToCommand.ExecuteAsync(sorted);
        Assert.True(File.Exists(Full(@"95_sorted\星見サークル; 夜明けの記録.mp4")));

        // 中にフォルダーができたら、次に開いたときに開くフォルダーに戻す
        Directory.CreateDirectory(Full(@"95_sorted\第1期"));
        await group.EnsureLoadedAsync();
        Assert.False(sorted.IsLeaf);
        Assert.False(sorted.IsAction);
        Assert.Equal([DestinationKind.Here, DestinationKind.NewFolder, DestinationKind.Placeholder], sorted.Children.Select(c => c.Kind));
    }

    /// <summary>
    /// 2026-11-20: 新着の整理のツリーで開いたフォルダーに中のフォルダーがなければ、開くしるしを消す（いちばん下にする）。
    /// メニューで開いたとき（ツリーで開いていない）は、開いた段を消さないよう「ここに入れる」を出す。
    /// </summary>
    [Fact]
    public async Task FolderTree_AFolderWithoutSubfolders_BecomesALeafWhenOpened()
    {
        Directory.CreateDirectory(Full("95_sorted"));
        _library.AddMediaDefinition("仕分け", "tv", MediaKind.Video, ["mp4"], [new MediaFolder(_rootId, "95_sorted")], null);
        var shell = InboxShell(new Dialogs());
        var top = shell.DestinationGroups.Single(g => g.Header == "仕分け").Children.Single();

        top.IsExpanded = true;
        await top.EnsureLoadedAsync();

        Assert.True(top.IsLeaf);
        Assert.Empty(top.Children);
        var menu = shell.ActionDestinationGroups.Single(g => g.Header == "仕分け").Children.Single();
        await menu.EnsureLoadedAsync();
        Assert.False(menu.IsLeaf);
        Assert.Equal([DestinationKind.Here, DestinationKind.NewFolder], menu.Children.Select(c => c.Kind));
    }

    /// <summary>
    /// 「新しいフォルダーを作って入れる…」（2026-12-30 ユーザー希望「新着の整理でフォルダを追加できるようにしたい」・回答「移す先に新しく作る」）:
    /// 開いたメニューのフォルダーを、はじめの場所にして聞く。やめたら、フォルダーも作らない。
    /// </summary>
    [Fact]
    public async Task NewFolder_IsMadeInTheOpenedFolder_AndTheWorkGoesInside()
    {
        var dialogs = new Dialogs();
        var shell = InboxShell(dialogs);
        var before = Directory.GetDirectories(Full("20_anime"));
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        var item = Anime(shell).Children.Single(c => c.Kind == DestinationKind.NewFolder);
        Assert.True(item.IsAction);

        await shell.MoveToCommand.ExecuteAsync(item); // やめた
        Assert.Equal(1, dialogs.FolderAsked);
        Assert.True(File.Exists(Full(VideoPath)));
        Assert.Equal(before, Directory.GetDirectories(Full("20_anime")));

        dialogs.NewFolder = asked =>
        {
            Assert.Contains("星見サークル", asked.What);
            Assert.Contains("20_anime", asked.Places[asked.Start]);
            Assert.Equal(asked.Places.Count, asked.Places.Distinct().Count());
            return new(asked.Start, "架空の新作");
        };
        await shell.MoveToCommand.ExecuteAsync(item);
        Assert.True(File.Exists(Full(@"20_anime\架空の新作\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\架空の新作\星見サークル; 夜明けの記録.ja.srt")));
        Assert.Contains(@"20_anime\架空の新作」へ移しました", shell.StatusText);
        Assert.Contains("架空の新作", shell.RecentDestinations[0].Header); // 次の作品も、すぐ同じ所へ入れられる
    }

    /// <summary>場所を決めずに押したとき（メニューの終わり・帯）は、場所も選ぶ。探していた言葉は名前の欄に入れ、同じ名前のフォルダーがあればその中へ入れる。</summary>
    [Fact]
    public async Task NewFolder_FromTheEndOfTheMenu_AsksWhere_AndUsesAnExistingFolderOfTheSameName()
    {
        Directory.CreateDirectory(Full(@"20_anime\架空の題"));
        var dialogs = new Dialogs();
        var shell = InboxShell(dialogs);
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.DestinationQuery = " 架空の題 ";
        dialogs.NewFolder = asked =>
        {
            Assert.Equal("架空の題", asked.Name);
            return new(asked.Places.ToList().FindIndex(p => p.Contains("20_anime")), asked.Name);
        };
        Assert.Same(shell.NewFolderDestination, shell.DestinationMenu.Last());

        await shell.MoveToCommand.ExecuteAsync(shell.NewFolderDestination);

        Assert.True(File.Exists(Full(@"20_anime\架空の題\星見サークル; 夜明けの記録.mp4")));
        Assert.Single(Directory.GetDirectories(Full("20_anime")), d => Path.GetFileName(d) == "架空の題");
        shell.SelectedItem = null;
        await shell.MoveToCommand.ExecuteAsync(shell.NewFolderDestination); // 何も選んでいなければ聞かない
        Assert.Equal(1, dialogs.FolderAsked);
    }

    /// <summary>使えない名前では作れない。</summary>
    [Theory]
    [InlineData("架空の作品", true)]
    [InlineData("  架空の作品  ", true)]
    [InlineData("", false)]
    [InlineData("a/b", false)]
    [InlineData("a:b", false)]
    [InlineData("CON", false)]
    public void NewFolder_NeedsAUsableName(string name, bool usable) => Assert.Equal(usable, MediaShelf.App.Views.NewFolderDialog.Problem(name) is null);

    [Fact]
    public async Task InboxDelete_GoesToTheRecycleBinWithoutConfirmation()
    {
        var dialogs = new Dialogs { ConfirmResult = false };
        var shell = InboxShell(dialogs);
        var video = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = video;

        await shell.DeleteCommand.ExecuteAsync(null);

        Assert.Equal(0, dialogs.Confirmed);
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == video.Work.Id);
    }

    private void DestinationMenu_PassesItsStyleToTheNextLevel_AndOnlyHereAndLeavesCanBePressed() => UiThread.Run(async () =>
    {
        Directory.CreateDirectory(Full(@"20_anime\作品A"));
        var shell = InboxShell(new Dialogs());
        var theme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        var style = (System.Windows.Style)theme["DestinationMenuItem"];
        var item = new System.Windows.Controls.MenuItem { Style = style, DataContext = Anime(shell) };

        ShellViewModel.OpenDestinationSubmenu(item);
        await Anime(shell).EnsureLoadedAsync();

        Assert.Same(style, item.ItemContainerStyle); // 中の階層も同じ書式（「ここに入れる」といちばん下のフォルダーだけ押せる）
        Assert.Null(item.Command); // 中にフォルダーがあるフォルダーの行は押しても移さない（中を開くだけ）
        var here = new System.Windows.Controls.MenuItem { Style = style, DataContext = Anime(shell).Children[0] };
        var leaf = Anime(shell).Children.Single(c => c.Header == "作品A");
        var leafItem = new System.Windows.Controls.MenuItem { Style = style, DataContext = leaf };
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
        Assert.Same(shell.MoveToCommand, here.Command);
        // 2026-11-20: 中にフォルダーがないフォルダーは下の段を出さず、押すとすぐそこへ移す
        Assert.Same(shell.MoveToCommand, leafItem.Command);
        Assert.Same(leaf, leafItem.CommandParameter);
        Assert.False(leafItem.HasItems);
        Assert.Equal("アニメ: 20__anime", item.Header); // _ をアクセスキーにしない
    });

    /// <summary>
    /// v1.4.0（2026-11-07 ユーザー指摘「移動先のとこが画面外に出るとその画面外のものが選べない」）:
    /// 右クリックメニューとその下の段は、高さが足りないと中がスクロールし、最後の項目までたどれる。
    /// </summary>
    private void LongMenus_ScrollInsteadOfRunningOffTheScreen() => UiThread.Run(async () =>
    {
        _ = new System.Windows.Controls.ContextMenu(); // WPF の部品を先に作る（pack:// の読み込みを使えるようにする）
        var theme = new System.Windows.ResourceDictionary { Source = new Uri("pack://application:,,,/MediaShelf;component/Themes/Theme.xaml") };
        System.Windows.Controls.ScrollViewer Measure(System.Windows.Controls.Control control)
        {
            control.Measure(new System.Windows.Size(400, 300));
            control.Arrange(new System.Windows.Rect(0, 0, 400, 300));
            control.UpdateLayout();
            return FindScroller(control) ?? throw new Xunit.Sdk.XunitException("ScrollViewer がありません");
        }

        var menu = new System.Windows.Controls.ContextMenu { Style = (System.Windows.Style)theme["DarkContextMenu"] };
        for (var i = 0; i < 80; i++)
            menu.Items.Add(new System.Windows.Controls.MenuItem { Header = $"フォルダー {i}" });
        menu.MaxHeight = 300; // 画面の高さの代わり
        var scroller = Measure(menu);
        Assert.True(scroller.ScrollableHeight > 0);
        scroller.ScrollToEnd();
        scroller.UpdateLayout();
        Assert.Equal(scroller.ScrollableHeight, scroller.VerticalOffset);

        var item = new System.Windows.Controls.MenuItem { Style = (System.Windows.Style)theme["DarkMenuItem"] };
        item.ApplyTemplate();
        var popup = (System.Windows.Controls.Primitives.Popup)item.Template.FindName("PART_Popup", item);
        var sub = Assert.IsType<System.Windows.Controls.ScrollViewer>(((System.Windows.Controls.Border)popup.Child).Child);
        Assert.Equal(System.Windows.SystemParameters.WorkArea.Height, sub.MaxHeight);
        Assert.Equal(System.Windows.Controls.ScrollBarVisibility.Auto, sub.VerticalScrollBarVisibility);
        await Task.CompletedTask;
    });

    private static System.Windows.Controls.ScrollViewer? FindScroller(System.Windows.DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is System.Windows.Controls.ScrollViewer found)
                return found;
            if (FindScroller(child) is { } deeper)
                return deeper;
        }
        return null;
    }

    /// <summary>
    /// v1.4.0（2026-11-07 ユーザー希望）: 受信箱でフォルダーにまとめたグループに入ってビューアを開くと、一覧はそのグループの作品だけ。
    /// ビューアの入れる先で移すと、開いたまま同じ位置の次の作品を出す。
    /// </summary>
    [Fact]
    public async Task InboxViewer_ListsOnlyTheOpenGroup_AndMovingShowsTheNext()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "60_picture", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Full("80_sorted"));
        _library.AddMediaDefinition("保存先", "image", MediaKind.Image, ["jpg", "png"], [new MediaFolder(_rootId, "80_sorted")], null);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.GroupBy = GroupBy.Folder;
        shell.GroupDisplay = GroupDisplay.Folders;
        TestShell.EnterInboxMedia(shell, c => c.Label == "保存先"); // v1.15.0: 新着の整理はメディアのカードから（1 枚なら開いたときに入っている）
        var cards = shell.Items.Cast<GroupCard>().ToList();
        Assert.True(cards.Count >= 2, string.Join(" / ", shell.Works.Select(w => w.Work.SourcePath)));
        var camera = cards.FirstOrDefault(c => c.Label.Contains("camera", StringComparison.Ordinal)) ?? throw new Xunit.Sdk.XunitException(string.Join(" / ", cards.Select(c => c.Label)));
        shell.OpenItemCommand.Execute(camera);
        var inGroup = shell.Items.Cast<WorkRow>().ToList();
        Assert.Equal(2, inGroup.Count);

        await shell.OpenItemCommand.ExecuteAsync(inGroup[0]);

        Assert.True(shell.IsViewerOpen);
        Assert.Equal(inGroup.Select(r => r.Work.Id), shell.ViewerItems.Select(r => r.Work.Id)); // ほかのグループ（CG 集）は出さない
        Assert.Equal(2, shell.Viewer!.PageCount);

        MoveDestination Here() => shell.ActionDestinationGroups.Single(g => g.Header == "保存先").Children.Single().Children.Single(c => c.IsHere);
        TestShell.Unhurried(shell);
        var here = Here();
        Assert.Same(shell.ActionMoveToCommand, here.Command);
        await shell.ActionMoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Full(@"80_sorted\" + Path.GetFileName(inGroup[0].Work.SourcePath))));
        Assert.True(shell.IsViewerOpen); // 開いたまま
        Assert.Equal(inGroup[1].Work.Id, shell.ViewerCurrent!.Work.Id); // 同じ位置の次の作品
        Assert.Equal([inGroup[1].Work.Id], shell.ViewerItems.Select(r => r.Work.Id));
        Assert.Contains("移しました", shell.StatusText); // 結果の文は開き直しで消さない

        // v1.4.1（2026-11-07 ユーザー指摘「入れる先に入れたらビュワーから出てしまう」）:
        // グループの最後の 1 件を移したら、一覧の次の作品（CG 集）を、そのグループに入り直して開く
        await WaitFor(() => shell.Viewer is { IsPageLoading: false }); // 映るまでに押した分は受けない
        await shell.ActionMoveToCommand.ExecuteAsync(Here());
        Assert.True(shell.IsViewerOpen);
        Assert.Contains("CG集", shell.ViewerCurrent!.Work.SourcePath, StringComparison.Ordinal);
        Assert.True(shell.IsInGroup);
        Assert.Equal("保存先 › " + shell.ViewerCurrent.GroupLabel, shell.OpenGroupLabel); // メディアのカード › グループ

        // 開ける作品が受信箱に 1 つもなくなったら一覧に戻る
        while (shell.IsViewerOpen)
        {
            await WaitFor(() => shell.Viewer is { IsPageLoading: false });
            await shell.ActionMoveToCommand.ExecuteAsync(Here());
        }
        Assert.DoesNotContain(shell.Works, w => w.Work.SourcePath.StartsWith("60_picture", StringComparison.Ordinal));
    }

    /// <summary>
    /// v1.4.1: おまかせのシリーズ（2 つ以上の同じ名前）は、1 つ移すとグループの名前が変わる（残りは親フォルダーのグループへ）。
    /// それでもビューアは閉じず、残りの巻をそのグループに入り直して開く。
    /// </summary>
    [Fact]
    public async Task InboxViewer_AutoSeriesGroupChangesItsName_StillOpensTheNextVolume()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "30_manga", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Full("80_sorted"));
        _library.AddMediaDefinition("保存先", "book", MediaKind.Manga, ["zip", "cbz"], [new MediaFolder(_rootId, "80_sorted")], null);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.GroupBy = GroupBy.Auto;
        shell.GroupDisplay = GroupDisplay.Folders;
        shell.OpenItemCommand.Execute(shell.Items.OfType<GroupCard>().Single(c => c.Label == "保存先")); // v1.15.0: 新着の整理はメディアのカードから
        var series = shell.Items.Cast<GroupCard>().FirstOrDefault(c => c.Label == "架空のまんが")
            ?? throw new Xunit.Sdk.XunitException(string.Join(" / ", shell.Items.OfType<GroupCard>().Select(c => c.Label)));
        shell.OpenItemCommand.Execute(series);
        var volumes = shell.Items.Cast<WorkRow>().ToList();
        Assert.Equal(2, volumes.Count);
        await shell.OpenItemCommand.ExecuteAsync(volumes[0]);
        Assert.True(shell.IsViewerOpen);

        var here = shell.ActionDestinationGroups.Single(g => g.Header == "保存先").Children.Single().Children.Single(c => c.IsHere);
        await shell.ActionMoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Full(@"80_sorted\" + Path.GetFileName(volumes[0].Work.SourcePath))));
        Assert.True(shell.IsViewerOpen); // ビューアから出ない
        Assert.Equal(volumes[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.True(shell.IsInGroup);
        Assert.NotEqual("架空のまんが", shell.OpenGroupLabel); // シリーズでなくなった
        Assert.Contains(shell.ViewerItems, r => r.Work.Id == volumes[1].Work.Id);
    }

    /// <summary>
    /// 2026-11-08 ユーザー指摘「名前を変更したときにすぐ反映されない。再走査しろと言われる」:
    /// どの種類の作品でも、名前を変えたら走査しなくても新しい名前になり、続けて変えることもでき、走査しても増減しない。
    /// </summary>
    [Fact]
    public void Rename_EveryKindOfWork_IsReflectedWithoutRescanning()
    {
        var problems = new List<string>();
        var number = 0;
        foreach (var id in _library.ListWorks().Select(w => w.Id).ToList())
        {
            var work = _library.ListWorks().Single(w => w.Id == id);
            var roots = _library.GetRoots();
            foreach (var round in new[] { 1, 2 })
            {
                var name = $"改名{++number}";
                var plan = _library.PlanRename(work, roots, name);
                if (!plan.IsValid)
                {
                    problems.Add($"{work.Unit} {work.SourcePath} ({round} 回目の計画): {plan.Error}");
                    break;
                }
                if (_library.Rename(work, plan) is { } error)
                {
                    problems.Add($"{work.Unit} {work.SourcePath} ({round} 回目): {error}");
                    break;
                }
                var renamed = _library.ListWorks().SingleOrDefault(w => w.Id == id);
                if (renamed is null)
                {
                    problems.Add($"{work.Unit} {work.SourcePath} ({round} 回目): 作品がなくなった");
                    break;
                }
                if (!renamed.SourcePath.Contains(name, StringComparison.Ordinal) || !renamed.Title.Contains(name, StringComparison.Ordinal))
                    problems.Add($"{work.Unit} {work.SourcePath} ({round} 回目): 反映されない path={renamed.SourcePath} title={renamed.Title}");
                work = renamed;
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>走査が読み終えてから DB に書くまでの間に呼ぶ（走査の途中で操作したのと同じ）。</summary>
    private sealed class OnFirstReport(Action action) : IProgress<int>
    {
        private bool _done;

        public void Report(int value)
        {
            if (_done)
                return;
            _done = true;
            action();
        }
    }

    /// <summary>走査の途中で名前を変えても、古い名前の作品が戻らない（戻ると「見つかりません。再走査してください」になる）。</summary>
    [Fact]
    public void Rename_DuringAScan_IsNotUndoneByTheScan()
    {
        const string Before = @"10_video\ABC-123 架空の品番作品 (1).mp4";
        var work = Work(Before);
        var progress = new OnFirstReport(() =>
        {
            var plan = _library.PlanRename(work, _library.GetRoots(), "走査中に変えた名前");
            Assert.Null(_library.Rename(work, plan));
        });

        var summary = _library.ScanRoot(_library.GetRoots().Single(), progress);

        Assert.NotNull(summary);
        var works = _library.ListWorks();
        Assert.DoesNotContain(works, w => w.SourcePath == Before);
        var renamed = Assert.Single(works, w => w.Id == work.Id);
        Assert.Equal(@"10_video\走査中に変えた名前.mp4", renamed.SourcePath);
        Assert.True(File.Exists(Full(renamed.SourcePath)));
        Assert.Equal(0, summary.Missing);
    }

    /// <summary>走査の途中で移しても・消しても、元の場所の作品が戻らない。</summary>
    [Fact]
    public void MoveAndDelete_DuringAScan_AreNotUndoneByTheScan()
    {
        const string Moved = @"10_video\ABC-123 架空の品番作品 (1).mp4";
        const string Deleted = @"20_anime\架空アニメ\架空アニメ - 01.mkv";
        var moved = Work(Moved);
        var deleted = Work(Deleted);
        Directory.CreateDirectory(Full("80_sorted"));
        var progress = new OnFirstReport(() =>
        {
            var roots = _library.GetRoots();
            Assert.True(_library.MoveWorkTo(moved, _rootId, "80_sorted", roots, false, null, default).Succeeded);
            Assert.Null(_library.Delete(deleted, _library.PlanDelete(deleted, roots)));
        });

        _library.ScanRoot(_library.GetRoots().Single(), progress);

        var works = _library.ListWorks();
        Assert.DoesNotContain(works, w => w.SourcePath == Moved);
        Assert.DoesNotContain(works, w => w.SourcePath == Deleted);
        Assert.Equal(@"80_sorted\ABC-123 架空の品番作品 (1).mp4", works.Single(w => w.Id == moved.Id).SourcePath);
    }

    /// <summary>読み直しが重なっても、あとから始めたほうの内容が残る（古い一覧に戻らない）。</summary>
    [Fact]
    public void Rename_WhileAnOlderReloadIsRunning_IsNotOverwritten() => UiThread.Run(async () =>
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs { RenameTo = "改名の結果" }));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        var name = "改名の結果";
        for (var i = 0; i < 12; i++)
        {
            var row = shell.Works.First(w => w.Work.SourcePath.StartsWith(@"10_video\", StringComparison.Ordinal));
            var older = shell.ReloadAsync(); // 変える前の内容を読んでいる読み直し
            var plan = _library.PlanRename(row.Work, _library.GetRoots(), name + i);
            Assert.Null(_library.Rename(row.Work, plan));
            await shell.ReloadAsync();
            await older;
            Assert.Contains(shell.Works, w => w.Work.Id == row.Work.Id && w.Work.SourcePath.Contains(name + i, StringComparison.Ordinal));
        }
    });

    // ---- ビューアにいたまま整理する（2026-11-08 ユーザー希望）----

    /// <summary>受信箱の画像を、グループに分けず開いた画面（入れる先は「保存先」）。</summary>
    private async Task<(ShellViewModel Shell, MoveDestination Here, List<WorkRow> Rows)> ViewerInInbox(Dialogs? dialogs = null, bool inGroup = false)
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "60_picture", FolderHandling.Inbox, null));
        Directory.CreateDirectory(Full("80_sorted"));
        _library.AddMediaDefinition("保存先", "image", MediaKind.Image, ["jpg", "png"], [new MediaFolder(_rootId, "80_sorted")], null);
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs ?? new Dialogs()));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        if (inGroup) // 画面で開くときと同じく、グループのカードに入ってから開く（ギャラリーと並べたとき、左に作品が並ぶ）
            TestShell.EnterInboxMedia(shell); // 2026-11-23: カードが 1 枚なら開いたときに入っている
        var rows = shell.Works.Where(w => ShellViewModel.CanOpenInApp(w.Work)).ToList();
        Assert.True(rows.Count >= 4, string.Join(" / ", rows.Select(r => r.Work.SourcePath)));
        await shell.OpenItemCommand.ExecuteAsync(rows[0]);
        Assert.True(shell.IsViewerOpen);
        var here = shell.ActionDestinationGroups.Single(g => g.Header == "保存先").Children.Single().Children.Single(c => c.IsHere);
        return (shell, here, rows);
    }

    private string Sorted(WorkRow row) => Full(@"80_sorted\" + Path.GetFileName(row.Work.SourcePath));

    private WorkRow ListRow(ShellViewModel shell, WorkRow row) => shell.ViewerItems.Single(r => r.Work.Id == row.Work.Id);

    /// <summary>ファイルを動かしている最中には、もう次の作品が出ている（一覧へ戻らない）。</summary>
    [Fact]
    public async Task Viewer_MovingTheViewedWork_ShowsTheNextBeforeTheFileMoves()
    {
        _environment.Same = false; // コピーの途中を見る
        ShellViewModel? shell = null;
        (bool Open, bool ListVisible, string? Current)? during = null;
        _library = CreateLibrary(_ => during ??= (shell!.IsViewerOpen, shell.IsMediaListVisible, shell.ViewerCurrent?.Work.Id));
        var opened = await ViewerInInbox();
        shell = opened.Shell;

        await shell.ActionMoveToCommand.ExecuteAsync(opened.Here);

        Assert.True(File.Exists(Sorted(opened.Rows[0])));
        Assert.NotNull(during);
        Assert.True(during!.Value.Open);
        Assert.True(during.Value.ListVisible);
        Assert.Equal(opened.Rows[1].Work.Id, during.Value.Current);
        Assert.True(shell.IsViewerOpen);
        Assert.Equal(opened.Rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.DoesNotContain(shell.ViewerItems, r => r.Work.Id == opened.Rows[0].Work.Id);
    }

    /// <summary>すばやく 2 回押しても、同じ作品を 2 回移そうとして失敗しない。</summary>
    [Fact]
    public async Task Viewer_PressingMoveTwiceQuickly_DoesNotMoveTheSameWorkTwice()
    {
        var (shell, here, rows) = await ViewerInInbox();

        var first = shell.ActionMoveToCommand.ExecuteAsync(here);
        var second = shell.ActionMoveToCommand.ExecuteAsync(here);
        await Task.WhenAll(first, second);

        Assert.True(File.Exists(Sorted(rows[0])));
        Assert.DoesNotContain("移せません", shell.StatusText, StringComparison.Ordinal);
        Assert.True(shell.IsViewerOpen);
    }

    /// <summary>続けて順に押すと、押した分だけ移って次へ進む。</summary>
    [Fact]
    public async Task Viewer_MovingOneAfterAnother_MovesEachInOrder()
    {
        var (shell, here, rows) = await ViewerInInbox();
        TestShell.Unhurried(shell);

        var first = shell.ActionMoveToCommand.ExecuteAsync(here);
        await WaitFor(() => shell.ViewerCurrent?.Work.Id == rows[1].Work.Id && shell.Viewer is { IsPageLoading: false }); // 次の作品が出たらすぐ押す（前の移動は終わっていなくてよい）
        var second = shell.ActionMoveToCommand.ExecuteAsync(here);
        await Task.WhenAll(first, second);

        Assert.True(File.Exists(Sorted(rows[0])));
        Assert.True(File.Exists(Sorted(rows[1])));
        Assert.Equal(rows[2].Work.Id, shell.ViewerCurrent!.Work.Id);
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "時間内に終わりませんでした");
            await Task.Delay(5);
        }
    }

    /// <summary>左の一覧で選ぶと帯の相手が変わる。見ている作品は変わらず、選んだ作品だけに操作する。</summary>
    [Fact]
    public async Task Viewer_PickedWorks_AreTheTargets_AndTheViewedWorkStays()
    {
        var (shell, here, rows) = await ViewerInInbox();
        var pagesBefore = shell.Viewer!.PageCount;
        var viewedId = shell.ViewerCurrent!.Work.Id;

        shell.TogglePickCommand.Execute(ListRow(shell, rows[1]));
        shell.TogglePickCommand.Execute(ListRow(shell, rows[2]));

        Assert.True(shell.HasPicks);
        Assert.Equal(2, shell.PickCount);
        Assert.False(shell.IsActionSingle); // 名前の変更など 1 件だけの操作は隠す
        Assert.Equal("2 件を選択中", shell.ActionTargetText);
        Assert.True(ListRow(shell, rows[1]).IsPicked);
        Assert.Equal(viewedId, shell.ViewerCurrent!.Work.Id);

        await shell.WorkActionCommand.ExecuteAsync("favorite");
        Assert.True(_library.ListWorks().Single(w => w.Id == rows[1].Work.Id).IsFavorite);
        Assert.True(_library.ListWorks().Single(w => w.Id == rows[2].Work.Id).IsFavorite);
        Assert.False(_library.ListWorks().Single(w => w.Id == viewedId).IsFavorite);
        Assert.True(shell.HasPicks); // 続けて操作できるよう選択は残す

        await shell.ActionMoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Sorted(rows[1])));
        Assert.True(File.Exists(Sorted(rows[2])));
        Assert.False(File.Exists(Sorted(rows[0])));
        Assert.False(shell.HasPicks);
        // 見ている画像はそのまま。前後の画像の並びからは、移した画像が消える（並びは見ている画像のまま作り直す）
        Assert.Equal(pagesBefore - 2, shell.Viewer!.PageCount);
        Assert.Equal(viewedId, shell.ViewerCurrent!.Work.Id);
        Assert.DoesNotContain(shell.ViewerItems, r => r.Work.Id == rows[1].Work.Id);
        Assert.Equal(rows[0].Work.Id, shell.ActionWork!.Work.Id);
    }

    /// <summary>見ている作品も選んで移すと、残った作品の中の次を出す。</summary>
    [Fact]
    public async Task Viewer_MovingPicksIncludingTheViewedWork_ShowsARemainingWork()
    {
        var (shell, here, rows) = await ViewerInInbox();

        shell.TogglePickCommand.Execute(ListRow(shell, rows[0]));
        shell.TogglePickCommand.Execute(ListRow(shell, rows[1]));
        await shell.ActionMoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Sorted(rows[0])));
        Assert.True(File.Exists(Sorted(rows[1])));
        Assert.True(shell.IsViewerOpen);
        Assert.Equal(rows[2].Work.Id, shell.ViewerCurrent!.Work.Id);
    }

    [Fact]
    public async Task Viewer_ShiftRange_AllAndClear()
    {
        var (shell, _, rows) = await ViewerInInbox();

        shell.TogglePickCommand.Execute(ListRow(shell, rows[1]));
        shell.PickRangeCommand.Execute(ListRow(shell, rows[3]));
        Assert.Equal(3, shell.PickCount);
        Assert.False(ListRow(shell, rows[0]).IsPicked);

        shell.PickAllCommand.Execute(null);
        Assert.Equal(shell.ViewerItems.Count, shell.PickCount);

        shell.ClearPicksCommand.Execute(null);
        Assert.False(shell.HasPicks);
        Assert.All(shell.ViewerItems, r => Assert.False(r.IsPicked));
        Assert.Equal(shell.ViewerCurrent!.Title, shell.ActionTargetText); // 相手は見ている作品に戻る
    }

    /// <summary>右クリック: 選択の外の作品ならその作品だけ、選択の中なら選択のまま。見ている作品なら選択はいらない。</summary>
    [Fact]
    public async Task Viewer_RightClickInTheList_ChoosesTheTarget()
    {
        var (shell, _, rows) = await ViewerInInbox();
        var viewedId = shell.ViewerCurrent!.Work.Id;

        shell.PickForMenu(ListRow(shell, rows[2]));
        Assert.Equal(rows[2].Work.Id, shell.ActionSingle!.Work.Id);
        Assert.Equal(viewedId, shell.ViewerCurrent!.Work.Id);

        shell.TogglePickCommand.Execute(ListRow(shell, rows[3]));
        shell.PickForMenu(ListRow(shell, rows[3]));
        Assert.Equal(2, shell.PickCount);

        shell.PickForMenu(ListRow(shell, rows[0])); // 見ている作品
        Assert.False(shell.HasPicks);
        Assert.Equal(viewedId, shell.ActionSingle!.Work.Id);
    }

    /// <summary>
    /// 本物の ListBox を画面と同じようにつないで確かめる: 見ている行が一覧から消えると ListBox は選択を空にして書き戻すが、それでビューアを閉じたり別の作品へ飛んだりしない。
    /// 一覧で作品を押すと、その作品へ切り替わる。
    /// </summary>
    [Fact]
    public void Viewer_WithARealListBox_FollowsTheNextWork_AndClickingSwitches()
    {
        UiThread.Run(async () =>
        {
            var (shell, here, rows) = await ViewerInInbox();
            var list = new System.Windows.Controls.ListBox { DataContext = shell };
            list.SetBinding(System.Windows.Controls.ItemsControl.ItemsSourceProperty, nameof(ShellViewModel.ViewerItemsView));
            list.SetBinding(System.Windows.Controls.Primitives.Selector.SelectedItemProperty,
                new System.Windows.Data.Binding(nameof(ShellViewModel.ViewerCurrent)) { Mode = System.Windows.Data.BindingMode.TwoWay });
            Assert.Equal(rows[0].Work.Id, ((WorkRow)list.SelectedItem).Work.Id);

            await shell.ActionMoveToCommand.ExecuteAsync(here);

            Assert.True(File.Exists(Sorted(rows[0])));
            Assert.True(shell.IsViewerOpen);
            Assert.Equal(rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
            Assert.Same(shell.ViewerCurrent, list.SelectedItem);
            Assert.Equal(shell.ViewerItems.Count, list.Items.Count);

            // 選んで移しても、見ている作品の選択は外れない
            shell.TogglePickCommand.Execute(ListRow(shell, rows[3]));
            await shell.ActionMoveToCommand.ExecuteAsync(here);
            Assert.True(File.Exists(Sorted(rows[3])));
            Assert.Equal(rows[1].Work.Id, ((WorkRow)list.SelectedItem).Work.Id);

            // 一覧で押す
            list.SelectedItem = ListRow(shell, rows[2]);
            await WaitFor(() => shell.ActionWork?.Work.Id == rows[2].Work.Id && shell.IsViewerOpen);
            Assert.Equal(rows[2].Work.Id, ((WorkRow)list.SelectedItem).Work.Id);
        });
    }

    /// <summary>消すときも閉じない。受信箱は確認なし。</summary>
    [Fact]
    public async Task Viewer_DeleteInTheInbox_ShowsTheNextWithoutClosing()
    {
        var (shell, _, rows) = await ViewerInInbox();
        var path = Full(rows[0].Work.SourcePath);

        await shell.WorkActionCommand.ExecuteAsync("delete");

        Assert.False(File.Exists(path));
        Assert.True(shell.IsViewerOpen);
        Assert.Equal(rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.False(shell.IsViewedHolding);
    }

    /// <summary>名前を変えても同じ作品を出したまま。キャンセルなら何も変えない。</summary>
    [Fact]
    public async Task Viewer_Rename_KeepsShowingTheSameWork()
    {
        var dialogs = new Dialogs();
        var (shell, _, rows) = await ViewerInInbox(dialogs);
        var viewer = shell.Viewer;

        await shell.WorkActionCommand.ExecuteAsync("rename"); // キャンセル
        Assert.Same(viewer, shell.Viewer);

        dialogs.RenameTo = "新しい名前";
        var holds = new List<bool>();
        shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsMediaListVisible))
                holds.Add(shell.IsMediaListVisible);
        };
        await shell.WorkActionCommand.ExecuteAsync("rename");

        Assert.True(shell.IsViewerOpen);
        Assert.False(shell.IsViewedHolding);
        Assert.Equal(rows[0].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.Contains("新しい名前", shell.ViewerCurrent.Work.SourcePath, StringComparison.Ordinal);
        Assert.DoesNotContain(false, holds); // 途中で一覧の画面に戻らない
    }

    /// <summary>左の一覧で別の作品の名前を変えても、見ている作品は読み直さない。</summary>
    [Fact]
    public async Task Viewer_RenameAPickedWork_DoesNotReopenTheViewed()
    {
        var dialogs = new Dialogs { RenameTo = "別の名前" };
        var (shell, _, rows) = await ViewerInInbox(dialogs);
        var viewedId = shell.ViewerCurrent!.Work.Id;

        shell.TogglePickCommand.Execute(ListRow(shell, rows[2]));
        await shell.WorkActionCommand.ExecuteAsync("rename");

        Assert.True(_library.ListWorks().Single(w => w.Id == rows[2].Work.Id).SourcePath.Contains("別の名前", StringComparison.Ordinal));
        Assert.Equal(viewedId, shell.ViewerCurrent!.Work.Id);
        Assert.True(shell.IsViewerOpen);
    }

    /// <summary>
    /// 2026-11-22 ユーザー希望「ビュワーを開いてるときに画面半分をギャラリーの画面にして整理しやすくもしたい」: ギャラリーと並べると、
    /// 見ている作品をギャラリーでも選び、ギャラリーで選んだ作品を右のビューアに出す（Ctrl で足した選択ではビューアを変えない）。ビューアで送るとギャラリーもついてくる。
    /// 並べている間はサイドバー（メディアの一覧）を隠すので、そこで選んだ作品は残さず、サイドバーも切り替えない。
    /// </summary>
    [Fact]
    public async Task Split_GalleryAndViewerFollowEachOther()
    {
        var (shell, _, rows) = await ViewerInInbox(inGroup: true);
        shell.TogglePickCommand.Execute(ListRow(shell, rows[3]));
        Assert.True(shell.HasPicks);
        Assert.False(shell.IsSplitShown);

        shell.SplitWithGallery = true;

        Assert.True(shell.IsSplitShown);
        Assert.False(shell.HasPicks);
        Assert.False(shell.IsGalleryActive); // 開いた直後のキーはビューアに効く
        Assert.Equal(rows[0].Work.Id, shell.SelectedWork?.Work.Id);
        shell.ToggleSidebarCommand.Execute(null);
        Assert.False(shell.IsSidebarCollapsed);

        shell.SetGalleryActive(true); // 左のギャラリーを押した
        shell.SelectedItem = rows[2];
        await WaitFor(() => shell.ActionWork?.Work.Id == rows[2].Work.Id && shell.IsViewerOpen);
        Assert.True(shell.IsGalleryActive);

        shell.ToggleSelectCommand.Execute(rows[3]); // Ctrl+クリックで足す
        Assert.Equal(rows[2].Work.Id, shell.ActionWork!.Work.Id);
        Assert.Equal(2, shell.Items.Count(i => i.IsSelected));

        shell.SetGalleryActive(false); // 右のビューアを押して送った
        var before = shell.ActionWork!.Work.Id;
        shell.Viewer!.Next();
        await WaitFor(() => shell.ActionWork?.Work.Id != before);
        Assert.Equal(shell.ActionWork!.Work.Id, shell.SelectedWork?.Work.Id);
        Assert.Single(shell.Items, i => i.IsSelected);

        shell.CloseViewerCommand.Execute(null);
        Assert.False(shell.IsSplitShown);
        Assert.True(shell.SplitWithGallery); // 次に開いたときも並べる
    }

    /// <summary>並べたギャラリーから移すと、ギャラリーで選んだ作品を移す。見ている作品が入っていれば、先に残った作品を出す（閉じない）。</summary>
    [Fact]
    public async Task Split_MovingFromTheGallery_MovesTheGallerySelection()
    {
        var (shell, here, rows) = await ViewerInInbox(inGroup: true);
        shell.SplitWithGallery = true;
        shell.SetGalleryActive(true);
        shell.ToggleSelectCommand.Execute(rows[2]);

        await shell.MoveToCommand.ExecuteAsync(here);

        Assert.True(File.Exists(Sorted(rows[0])));
        Assert.True(File.Exists(Sorted(rows[2])));
        Assert.False(File.Exists(Sorted(rows[1])));
        Assert.True(shell.IsViewerOpen);
        Assert.Equal(rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.DoesNotContain("移せません", shell.StatusText, StringComparison.Ordinal);
    }

    /// <summary>並べたギャラリーで見ている作品を消す・名前を変えても閉じない（消すときは先に次の作品を出す）。ビューアを押したあとは、帯と同じく見ている作品が相手。</summary>
    [Fact]
    public async Task Split_DeleteAndRenameFromTheGallery_KeepTheViewerOpen()
    {
        var dialogs = new Dialogs { RenameTo = "並べて変えた名前" };
        var (shell, here, rows) = await ViewerInInbox(dialogs, inGroup: true);
        shell.SplitWithGallery = true;
        shell.SetGalleryActive(true);
        var path = Full(rows[0].Work.SourcePath);

        await shell.DeleteCommand.ExecuteAsync(null); // ギャラリーで選んでいる（見ている）作品を Del
        Assert.False(File.Exists(path));
        Assert.True(shell.IsViewerOpen);
        Assert.Equal(rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.Equal(rows[1].Work.Id, shell.SelectedWork?.Work.Id); // ギャラリーも次の作品を選ぶ
        Assert.False(shell.IsViewedHolding);

        await shell.RenameCommand.ExecuteAsync(null);
        Assert.True(shell.IsViewerOpen);
        Assert.Equal(rows[1].Work.Id, shell.ViewerCurrent!.Work.Id);
        Assert.Contains("並べて変えた名前", shell.ViewerCurrent.Work.SourcePath, StringComparison.Ordinal);

        shell.SetGalleryActive(false);
        shell.ToggleSelectCommand.Execute(shell.Works.Single(w => w.Work.Id == rows[3].Work.Id)); // ギャラリーで選んでいても、ビューアを押したあとは見ている作品だけを移す
        await shell.MoveToCommand.ExecuteAsync(here);
        Assert.True(File.Exists(Full(@"80_sorted\並べて変えた名前" + Path.GetExtension(rows[1].Work.SourcePath))));
        Assert.False(File.Exists(Sorted(rows[3])));
        Assert.True(shell.IsViewerOpen);
    }

    /// <summary>並べるかどうかと区切りの位置は設定に覚える（割合は使える範囲に収める）。</summary>
    [Fact]
    public void Split_IsRemembered()
    {
        var path = _temp.Combine("data", "settings.json");
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path)));
        Assert.False(shell.SplitWithGallery);
        Assert.Equal(ShellViewModel.DefaultSplitRatio, shell.SplitRatio);

        shell.SplitWithGallery = true;
        shell.SplitRatio = 0.35;
        var again = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path)));
        Assert.True(again.SplitWithGallery);
        Assert.Equal(0.35, again.SplitRatio, 3);

        Assert.Equal(0.8, ShellViewModel.ClampSplitRatio(0.95));
        Assert.Equal(0.2, ShellViewModel.ClampSplitRatio(0.01));
        Assert.Equal(ShellViewModel.DefaultSplitRatio, ShellViewModel.ClampSplitRatio(double.NaN));
    }

    private sealed class FakeMoveEnvironment : IMoveEnvironment
    {
        public bool Same { get; set; } = true;

        public long? Free { get; set; }

        public bool SameVolume(string a, string b) => Same;

        public long? FreeSpace(string path) => Free;
    }

    /// <summary>架空の画像（中身は 1 バイト。種類は拡張子で決まる）を folder（ルートからの相対パス）に作る。</summary>
    private void Images(string folder, params string[] names)
    {
        Directory.CreateDirectory(Full(folder));
        foreach (var name in names)
            File.WriteAllBytes(Full(Path.Combine(folder, name)), [1]);
    }

    /// <summary>
    /// 作った @tmp を読み込み（メディアがまだないのでルート全体を読む）、メディア「架空のマンガ」に 30_manga を登録して新着の整理を出す。
    /// fanPosts なら @tmp にファンの投稿の形式を付ける（下にフォルダーのないフォルダーが投稿 1 件の作品になる）。形式がなければ画像は 1 枚ずつの作品。
    /// </summary>
    private ShellViewModel MangaInboxShell(bool fanPosts)
    {
        if (fanPosts)
            _library.SetFolderSetting(new FolderSetting(_rootId, "@tmp", null, null, FormatId: FolderFormats.FanPostsId));
        Rescan();
        _library.AddMediaDefinition("架空のマンガ", "book", MediaKind.Manga, ["zip", "cbz", "pdf", "png", "jpg"], [new MediaFolder(_rootId, "30_manga")], null);
        return InboxShell(new Dialogs());
    }

    private static MoveDestination Manga(ShellViewModel shell) => shell.Destinations.Single(d => d.Header == "架空のマンガ: 30_manga");

    /// <summary>
    /// 2026-11-29 ユーザー希望「フォルダに入れてしまうと裸のファイルが入れられてしまう。親フォルダに入れた場合のみ作者^フォルダごとうつしてほしい」・
    /// 回答「メディアのフォルダーだけ」「投稿のフォルダーのまま」: 新着の整理から @tmp の作者の作品をメディアのフォルダーそのものへ移すと、
    /// 「作者^名前」に投稿のフォルダーのまま入れる（同じ作品のまま）。作者のフォルダーごと 1 つの作品なら、その中身を「作者^名前」に入れる。
    /// </summary>
    [Fact]
    public async Task TmpAuthorPosts_IntoTheMediaFolder_GoIntoTheAuthorFolder()
    {
        Images(@"@tmp\架空の投稿者\2024-09-01_架空の投稿", "001.png", "002.png");
        Images(@"@tmp\架空の投稿者\2024-09-02_架空の投稿", "001.png");
        Images(@"@tmp\架空の作者B", "001.png", "002.png");
        var shell = MangaInboxShell(fanPosts: true);
        var post = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-01_架空の投稿");
        Assert.Equal(WorkUnit.Folder, post.Work.Unit);
        shell.SelectedItem = post;

        await shell.MoveToCommand.ExecuteAsync(Manga(shell));

        Assert.True(File.Exists(Full(@"30_manga\作者^架空の投稿者\2024-09-01_架空の投稿\001.png"))); // 投稿のフォルダーのまま
        Assert.False(File.Exists(Full(@"30_manga\001.png"))); // 裸のファイルにしない
        Assert.False(Directory.Exists(Full(@"@tmp\架空の投稿者\2024-09-01_架空の投稿")));
        Assert.Equal(@"30_manga\作者^架空の投稿者\2024-09-01_架空の投稿", _library.ListWorks().Single(w => w.Id == post.Work.Id).SourcePath); // 同じ作品のまま
        Assert.Contains(@"30_manga\作者^架空の投稿者」へ移しました", shell.StatusText);

        // 同じ作者の次の投稿は、できた作者のフォルダーに足す
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-02_架空の投稿");
        await shell.MoveToCommand.ExecuteAsync(Manga(shell));
        Assert.True(File.Exists(Full(@"30_manga\作者^架空の投稿者\2024-09-02_架空の投稿\001.png")));

        // 作者のフォルダーごと 1 つの作品（投稿が 1 つだけの作者）: 中身を「作者^名前」に入れ、入れた先を走査して作品にする
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の作者B");
        await shell.MoveToCommand.ExecuteAsync(Manga(shell));
        Assert.True(File.Exists(Full(@"30_manga\作者^架空の作者B\001.png")));
        Assert.False(Directory.Exists(Full(@"30_manga\作者^架空の作者B\架空の作者B")));
        Assert.False(Directory.Exists(Full(@"@tmp\架空の作者B")));
        Assert.Contains(_library.ListWorks(), w => w.SourcePath.StartsWith(@"30_manga\作者^架空の作者B", StringComparison.Ordinal));
    }

    /// <summary>
    /// 1 枚ずつの作品（形式のない @tmp）も、投稿のフォルダーの中の場所のまま「作者^名前」に入れる（前は「30_manga\001.png」のように裸で入っていた）。
    /// 何件かまとめて移すと、同じ作者は同じフォルダーへ。作者が分からない @tmp のすぐ下のファイルは今までどおり入れる先へ。
    /// </summary>
    [Fact]
    public async Task TmpAuthorFiles_IntoTheMediaFolder_KeepTheirPostFolder()
    {
        Images(@"@tmp\架空の投稿者\2024-09-01_架空の投稿", "001.png", "002.png");
        Images(@"@tmp\架空の作者B", "001.png");
        Images(@"@tmp", "作者なし.png");
        var shell = MangaInboxShell(fanPosts: false);
        var first = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-01_架空の投稿\001.png");
        Assert.Equal(WorkUnit.File, first.Work.Unit);
        var second = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-01_架空の投稿\002.png");

        await shell.DropOnDestinationAsync([first, second], Manga(shell)); // 左のツリーのメディアのフォルダーに 2 件を落とす

        Assert.True(File.Exists(Full(@"30_manga\作者^架空の投稿者\2024-09-01_架空の投稿\001.png")), shell.StatusText);
        Assert.True(File.Exists(Full(@"30_manga\作者^架空の投稿者\2024-09-01_架空の投稿\002.png")));
        Assert.False(File.Exists(Full(@"30_manga\001.png")));
        Assert.Equal(@"30_manga\作者^架空の投稿者\2024-09-01_架空の投稿\001.png", _library.ListWorks().Single(w => w.Id == first.Work.Id).SourcePath);
        Assert.Contains(@"2 件を「", shell.StatusText);
        Assert.Contains(@"30_manga\作者^架空の投稿者」へ移しました", shell.StatusText);

        // 作者の分かるものと分からないものを一緒に: 分かるものだけ作者のフォルダーへ
        await shell.DropOnDestinationAsync(
            [shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の作者B\001.png"), shell.Works.Single(w => w.Work.SourcePath == @"@tmp\作者なし.png")],
            Manga(shell));
        Assert.True(File.Exists(Full(@"30_manga\作者^架空の作者B\001.png")));
        Assert.True(File.Exists(Full(@"30_manga\作者なし.png")));
        Assert.Contains("（1 件は作者のフォルダーに入れました）", shell.StatusText);
    }

    /// <summary>入れる先にもう同じ作者のフォルダーがあれば（目印が全角でも）そこに入れる。同じ名前の投稿があれば何も移さない（上書きしない）。</summary>
    [Fact]
    public async Task TmpAuthorPost_UsesTheExistingAuthorFolder_AndNeverOverwrites()
    {
        Images(@"@tmp\架空の投稿者\2024-09-01_架空の投稿", "001.png", "002.png");
        Images(@"@tmp\架空の投稿者\2024-09-02_架空の投稿", "001.png");
        Images(@"30_manga\作者＾架空の投稿者\2024-09-02_架空の投稿", "先にある.png");
        var shell = MangaInboxShell(fanPosts: true);

        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-01_架空の投稿");
        await shell.MoveToCommand.ExecuteAsync(Manga(shell));
        Assert.True(File.Exists(Full(@"30_manga\作者＾架空の投稿者\2024-09-01_架空の投稿\001.png")));
        Assert.False(Directory.Exists(Full(@"30_manga\作者^架空の投稿者")));

        var same = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-02_架空の投稿");
        shell.SelectedItem = same;
        await shell.MoveToCommand.ExecuteAsync(Manga(shell));
        Assert.True(File.Exists(Full(@"@tmp\架空の投稿者\2024-09-02_架空の投稿\001.png"))); // 移していない
        Assert.True(File.Exists(Full(@"30_manga\作者＾架空の投稿者\2024-09-02_架空の投稿\先にある.png")));
        Assert.False(File.Exists(Full(@"30_manga\作者＾架空の投稿者\2024-09-02_架空の投稿\001.png")));
        Assert.Contains(shell.Works, w => w.Work.Id == same.Work.Id);
    }

    /// <summary>中のフォルダーへ移すときは今までどおり（作者のフォルダーを作らない。画像だけのフォルダー＝1 冊の本はフォルダーのまま）。</summary>
    [Fact]
    public async Task TmpAuthorWork_IntoASubfolder_DoesNotMakeAnAuthorFolder()
    {
        Images(@"@tmp\架空の投稿者\2024-09-01_架空の投稿", "001.png", "002.png");
        Images(@"@tmp\架空の投稿者\2024-09-02_架空の投稿", "001.png");
        var shell = MangaInboxShell(fanPosts: true);
        var top = Manga(shell);
        top.IsExpanded = true;
        await top.EnsureLoadedAsync();
        var sub = top.Children.Single(c => c.Kind == DestinationKind.Folder && c.Header == "架空作者 (架空サークル)");
        var post = shell.Works.Single(w => w.Work.SourcePath == @"@tmp\架空の投稿者\2024-09-01_架空の投稿");

        await shell.DropOnDestinationAsync([post], sub);

        Assert.True(File.Exists(Full(@"30_manga\架空作者 (架空サークル)\2024-09-01_架空の投稿\001.png")));
        Assert.False(Directory.Exists(Full(@"30_manga\架空作者 (架空サークル)\作者^架空の投稿者")));
        Assert.False(Directory.Exists(Full(@"30_manga\作者^架空の投稿者")));
    }

    /// <summary>@tmp の作者の見つけ方と、入れる先にある同じ名前の作者のフォルダー（目印・英字の全角半角・大文字小文字・空白を問わない）を使うこと。</summary>
    [Fact]
    public void InboxAuthorFolders_FindTheTmpAuthor_AndReuseTheSameNamedAuthorFolder()
    {
        Assert.Equal(new TmpAuthorPlace("架空の投稿者", "", false), InboxAuthorFolders.PlaceOf(@"@tmp\架空の投稿者\2024-09-01_架空の投稿", WorkUnit.Folder));
        Assert.Equal(new TmpAuthorPlace("架空の投稿者", "", false), InboxAuthorFolders.PlaceOf(@"5_fan\@tmp\架空の投稿者\001.jpg", WorkUnit.File));
        Assert.Equal(new TmpAuthorPlace("架空の投稿者", @"pixiv\2024", false), InboxAuthorFolders.PlaceOf(@"@tmp\架空の投稿者\pixiv\2024\投稿", WorkUnit.Folder));
        Assert.Equal(new TmpAuthorPlace("架空の作者B", "", true), InboxAuthorFolders.PlaceOf(@"5_fan\@tmp\架空の作者B", WorkUnit.Folder));
        Assert.Equal(new TmpAuthorPlace("架空の作者C", "", false), InboxAuthorFolders.PlaceOf(@"@tmp\作者^架空の作者C\投稿", WorkUnit.Folder));
        Assert.Equal(new TmpAuthorPlace("架空の作者E", "投稿", false),
            InboxAuthorFolders.PlaceOf(@"30_manga\@tmp\架空の作者D\@tmp\架空の作者E\投稿\1.png", WorkUnit.File)); // 見出しと同じくいちばん深い @tmp
        Assert.Null(InboxAuthorFolders.PlaceOf(@"@tmp\001.jpg", WorkUnit.File)); // 作者が分からない
        Assert.Null(InboxAuthorFolders.PlaceOf(@"@tmp\2024-09-01_架空の投稿", WorkUnit.Group)); // @tmp のすぐ下の束も
        Assert.Null(InboxAuthorFolders.PlaceOf(@"@tmp", WorkUnit.Folder));
        Assert.Null(InboxAuthorFolders.PlaceOf(@"30_manga\架空作者\本", WorkUnit.Folder)); // @tmp の外
        Assert.Null(InboxAuthorFolders.PlaceOf(@"x@tmp\架空の投稿者\投稿", WorkUnit.Folder)); // @tmp のフォルダーではない

        var media = _temp.Combine("media");
        Directory.CreateDirectory(Path.Combine(media, "作者＾ＡＢＣ 作家"));
        Directory.CreateDirectory(Path.Combine(media, "作者^ほかの人"));
        Assert.Equal("作者＾ＡＢＣ 作家", InboxAuthorFolders.FolderNameIn(media, "abc作家"));
        Assert.Equal("作者^新しい人", InboxAuthorFolders.FolderNameIn(media, "新しい人"));
        Assert.Equal("作者^新しい人", InboxAuthorFolders.FolderNameIn(_temp.Combine("無いフォルダー"), "新しい人"));
        Assert.Equal("作者^新しい人", InboxAuthorFolders.FolderNameIn(null, "新しい人"));
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public bool ConfirmResult { get; init; }

        public int Confirmed { get; private set; }

        public string? PickFolder(string title) => null;

        /// <summary>名前の変更で入れる名前（null はキャンセル）。</summary>
        public string? RenameTo { get; set; }

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => RenameTo;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            return ConfirmResult;
        }

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => null;

        /// <summary>「新しいフォルダーを作って入れる…」の答え（はじめはキャンセル）。</summary>
        public Func<NewFolderRequest, NewFolderAnswer?> NewFolder { get; set; } = _ => null;

        public int FolderAsked { get; private set; }

        public NewFolderAnswer? AskNewFolder(NewFolderRequest request)
        {
            FolderAsked++;
            return NewFolder(request);
        }
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly MoveExecutionTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void DestinationMenu_PassesItsStyleToTheNextLevel_AndOnlyHereAndLeavesCanBePressed() => _tests.DestinationMenu_PassesItsStyleToTheNextLevel_AndOnlyHereAndLeavesCanBePressed();

        [Fact]
        public void LongMenus_ScrollInsteadOfRunningOffTheScreen() => _tests.LongMenus_ScrollInsteadOfRunningOffTheScreen();
    }
}
