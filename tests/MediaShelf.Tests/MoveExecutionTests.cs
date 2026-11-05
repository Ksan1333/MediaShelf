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

    private (WorkSummary Work, MovePreset Preset) Plan(string sourcePath, string presetPath, SubfolderRule rule = SubfolderRule.None)
    {
        var preset = _library.AddMovePreset(_rootId, presetPath, Path.GetFileName(presetPath), rule)!;
        _library.SetPlannedMove([Work(sourcePath)], preset);
        return (Work(sourcePath), preset);
    }

    private MoveResult Execute(WorkSummary work, bool busy = false, CancellationToken cancellationToken = default) =>
        _library.ExecuteMove(work, _library.GetMovePresets(), _library.GetRoots(), busy, null, cancellationToken);

    private string[] PartialFiles() =>
        Directory.GetFileSystemEntries(_rootPath, "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories);

    private string[] States(string operation) => [.. _journal.ReadAll().Where(e => e.Operation == operation).Select(e => e.State)];

    [Fact]
    public async Task ExecutePlan_SameVolume_MovesTheWorkAndItsSubtitle_KeepingTheIdTagsAndNoDuplicates()
    {
        var (work, _) = Plan(VideoPath, "20_anime");
        _library.SetWorkTags(work, ["ジャンル:SF"]);
        var before = _library.ListWorks().Count;
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs { ConfirmResult = true }));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsPlan);
        shell.LoadPlan();

        await shell.ExecutePlanCommand.ExecuteAsync(null);

        Assert.False(File.Exists(Full(VideoPath)));
        Assert.False(File.Exists(Full(SubtitlePath)));
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.ja.srt")));
        var moved = _library.ListWorks().Single(w => w.Id == work.Id);
        Assert.Equal(@"20_anime\星見サークル; 夜明けの記録.mp4", moved.SourcePath);
        Assert.Null(moved.PlannedPresetId);
        Assert.Equal(["ジャンル:SF"], moved.Tags);
        Assert.Equal(["planned", "done"], States("move"));
        Assert.Empty(shell.PlanRows);
        Assert.Contains("1 件を移動しました", shell.StatusText);

        Rescan();
        Assert.Equal(before, _library.ListWorks().Count); // 再走査で重複しない
        Assert.Equal(work.Id, Work(@"20_anime\星見サークル; 夜明けの記録.mp4").Id);
    }

    [Fact]
    public void Execute_MakesTheAuthorFolder()
    {
        var (work, _) = Plan(@"10_video\ABC-123 架空の品番作品 (1).mp4", "30_manga", SubfolderRule.Author);
        _library.SetAuthor(work, "新しい作者", "新しいサークル");

        var result = Execute(Work(work.SourcePath));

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
        Assert.NotNull(Work(VideoPath).PlannedPresetId); // 計画に残る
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

    [Fact]
    public async Task InboxShiftNumber_MovesImmediately_AndPlainNumberOnlyPlans()
    {
        _library.SetFolderSetting(new FolderSetting(_rootId, "10_video", FolderHandling.Inbox, null));
        _library.AddMovePreset(_rootId, "20_anime", "アニメ", SubfolderRule.None);
        var dialogs = new Dialogs { ConfirmResult = true };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        var video = shell.Works.Single(w => w.Work.SourcePath == VideoPath);
        shell.SelectedItem = video;

        shell.PresetKey(1, shift: true);
        Assert.Null(shell.PlanMoveCommand.ExecutionTask);
        await shell.MoveNowCommand.ExecutionTask!;
        Assert.DoesNotContain(shell.Works, w => w.Work.Id == video.Work.Id);

        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
        Assert.Equal(1, dialogs.Confirmed);
        Assert.Contains("1 件を移動しました", shell.StatusText); // 受信箱から外れた（上で待った）

        var other = shell.Works.First();
        shell.SelectedItem = other;
        shell.PresetKey(1, shift: false);
        await shell.PlanMoveCommand.ExecutionTask!;
        Assert.NotNull(_library.ListWorks().Single(w => w.Id == other.Work.Id).PlannedPresetId);
        Assert.True(File.Exists(Full(other.Work.SourcePath))); // 計画に積んだだけ
    }

    [Fact]
    public async Task MoveNow_WithoutConfirmation_WhenTheSettingIsOff()
    {
        _library.AddMovePreset(_rootId, "20_anime", "アニメ", SubfolderRule.None);
        var dialogs = new Dialogs { ConfirmResult = false };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs) { ConfirmImmediateMove = false });
        shell.Reload();
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        await shell.MoveNowCommand.ExecuteAsync(1);

        Assert.Equal(0, dialogs.Confirmed);
        Assert.True(File.Exists(Full(@"20_anime\星見サークル; 夜明けの記録.mp4")));
    }

    private sealed class FakeMoveEnvironment : IMoveEnvironment
    {
        public bool Same { get; set; } = true;

        public long? Free { get; set; }

        public bool SameVolume(string a, string b) => Same;

        public long? FreeSpace(string path) => Free;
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

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            return ConfirmResult;
        }
    }
}
