using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// バックアップ（D:）連動と削除予定（§5.12。P4-2）。一時フォルダーに「E」「D」の 2 つのボリュームを作り、
/// 架空ライブラリを E に、その写しを D に置く。D を外す（未接続）・つなぐ・時刻を進める、で保留と期限を再現する。
/// </summary>
public sealed class BackupTests : IDisposable
{
    private const string VideoPath = @"10_video\星見サークル; 夜明けの記録.mp4";
    private const string SubtitlePath = @"10_video\星見サークル; 夜明けの記録.ja.srt";
    private const string MovedVideo = @"20_anime\星見サークル; 夜明けの記録.mp4";
    private const string MovedSubtitle = @"20_anime\星見サークル; 夜明けの記録.ja.srt";

    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly CatalogDatabase _database;
    private readonly OperationJournal _journal;
    private readonly string _rootPath;
    private readonly string _backupPath;
    private readonly RootRecord _root;
    private DateTime _now = new(2026, 10, 29, 3, 0, 0, DateTimeKind.Utc);
    private LibraryService _library;

    public BackupTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = CreateLibrary(_recycleBin);
        _rootPath = DemoLibrary.Create(_temp.Combine("E"));
        _backupPath = Path.Combine(_temp.Combine("D"), Path.GetFileName(_rootPath));
        CopyTree(_rootPath, _backupPath);
        _root = _library.AddRoot(_rootPath).Root!;
        _library.ScanRoot(_library.GetRoots().Single());
        Assert.Null(_library.SetBackupPair(_root, _backupPath));
    }

    public void Dispose() => _temp.Dispose();

    private LibraryService CreateLibrary(FakeRecycleBin recycleBin) =>
        new(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), recycleBin, _journal) { UtcNow = () => _now };

    private string Primary(string relative) => Path.Combine(_rootPath, relative);

    private string Backup(string relative) => Path.Combine(_backupPath, relative);

    private WorkSummary Work(string sourcePath) => _library.ListWorks().Single(w => w.SourcePath == sourcePath);

    private void MoveVideoTo20Anime()
    {
        var result = _library.MoveWorkTo(Work(VideoPath), _root.Id, "20_anime", _library.GetRoots());
        Assert.True(result.Succeeded, result.Error);
    }

    private BackupRunResult Process(bool retryFailed = false) => _library.ProcessBackups(_library.GetRoots(), retryFailed);

    private void Disconnect() => _volumes.Volumes.RemoveAll(v => v.VolumeId == "vol-d");

    private void Reconnect() => _volumes.Set("vol-d", _temp.Combine("D"));

    [Fact]
    public void SetBackupPair_RefusesMissingFoldersAndFoldersThatOverlapTheLibrary()
    {
        Assert.Equal("フォルダーが見つかりません", _library.SetBackupPair(_root, _temp.Combine("D", "ない")));
        Assert.Contains("ライブラリのルート", _library.SetBackupPair(_root, Primary("10_video")));

        var pair = Assert.Single(_library.GetBackupPairs());
        Assert.Equal("vol-d", pair.VolumeId);
        Assert.Equal(Path.GetFileName(_rootPath), pair.RelativePath); // ドライブ文字ではなくボリューム＋相対パス
    }

    [Fact]
    public void Move_IsMirroredOnTheBackup()
    {
        MoveVideoTo20Anime();
        Assert.Equal(2, _library.GetBackupTasks().Count);

        var result = Process();

        Assert.Equal(new BackupRunResult(2, 0, 0, 0), result);
        Assert.True(File.Exists(Backup(MovedVideo)));
        Assert.True(File.Exists(Backup(MovedSubtitle)));
        Assert.False(File.Exists(Backup(VideoPath)));
        Assert.False(File.Exists(Backup(SubtitlePath)));
        Assert.Empty(_library.GetBackupTasks());
    }

    [Fact]
    public void Rename_IsMirroredOnTheBackup()
    {
        var work = Work(VideoPath);
        var plan = _library.PlanRename(work, _library.GetRoots(), "新しい名前");
        Assert.Null(_library.Rename(work, plan));

        Process();

        Assert.True(File.Exists(Backup(@"10_video\新しい名前.mp4")));
        Assert.True(File.Exists(Backup(@"10_video\新しい名前.ja.srt")));
        Assert.False(File.Exists(Backup(VideoPath)));
    }

    [Fact]
    public void BackupOffline_KeepsTasksPending_AndRunsThemWhenReconnected()
    {
        Disconnect();
        MoveVideoTo20Anime();

        var offline = Process();

        Assert.Equal(new BackupRunResult(0, 2, 0, 0), offline);
        Assert.All(_library.GetBackupTasks(), t => Assert.Equal("pending", t.State));
        Assert.Contains("接続されていません", _library.GetBackupTasks()[0].Error);
        Assert.True(File.Exists(Backup(VideoPath))); // 何も変えていない

        Reconnect();
        var online = Process();

        Assert.Equal(new BackupRunResult(2, 0, 0, 0), online);
        Assert.True(File.Exists(Backup(MovedVideo)));
        Assert.False(File.Exists(Backup(VideoPath)));
    }

    [Fact]
    public void QueuedTasks_RunInOrder_AfterReconnecting()
    {
        Disconnect();
        var work = Work(VideoPath);
        Assert.Null(_library.Rename(work, _library.PlanRename(work, _library.GetRoots(), "一度目")));
        work = Work(@"10_video\一度目.mp4");
        Assert.Null(_library.Rename(work, _library.PlanRename(work, _library.GetRoots(), "二度目")));
        Process();
        Assert.Equal(4, _library.GetBackupTasks().Count);

        Reconnect();
        Assert.Equal(new BackupRunResult(4, 0, 0, 0), Process());

        Assert.True(File.Exists(Backup(@"10_video\二度目.mp4")));
        Assert.True(File.Exists(Backup(@"10_video\二度目.ja.srt")));
        Assert.False(File.Exists(Backup(@"10_video\一度目.mp4")));
        Assert.False(File.Exists(Backup(VideoPath)));
    }

    [Fact]
    public void Conflict_OnTheBackup_IsNotOverwritten()
    {
        Directory.CreateDirectory(Backup("20_anime"));
        File.WriteAllText(Backup(MovedVideo), "バックアップ先にだけある別のもの");
        MoveVideoTo20Anime();

        var result = Process();

        Assert.Equal(1, result.Failed);
        Assert.Equal("バックアップ先にだけある別のもの", File.ReadAllText(Backup(MovedVideo)));
        Assert.True(File.Exists(Backup(VideoPath))); // 元のコピーも残す
        var failed = _library.GetBackupTasks().Single(t => t.State == "failed");
        Assert.Contains("上書きしません", failed.Error);

        // 失敗したものは、自動では繰り返さない。一覧から外せる
        Assert.Equal(0, Process().Failed);
        _library.DiscardBackupTask(failed);
        Assert.DoesNotContain(_library.GetBackupTasks(), t => t.Id == failed.Id);
    }

    [Fact]
    public void MissingOnTheBackup_IsCopiedFromThePrimaryAndVerified()
    {
        File.Delete(Backup(VideoPath));
        MoveVideoTo20Anime();

        Assert.Equal(2, Process().Done);

        Assert.True(File.Exists(Backup(MovedVideo)));
        Assert.True(File.Exists(Primary(MovedVideo))); // 保管先は残す
        Assert.Equal(MoveExecutor.Hash(Primary(MovedVideo)), MoveExecutor.Hash(Backup(MovedVideo)));
        Assert.Contains(_journal.ReadAll(), e => e.Operation == "copy" && e.State == "done");
        Assert.Empty(Directory.GetFiles(_backupPath, "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories));
    }

    [Fact]
    public void Delete_KeepsTheBackupUntilTheDueDate_ThenRecyclesIt()
    {
        var work = Work(VideoPath);
        Assert.Null(_library.Delete(work, _library.PlanDelete(work, _library.GetRoots())));
        Assert.False(File.Exists(Primary(VideoPath)));

        var pending = _library.GetPendingBackupDeletions();
        Assert.Equal(2, pending.Count);
        Assert.All(pending, d => Assert.Equal(_now.AddDays(7), d.DueAtUtc));

        _now = _now.AddDays(6);
        Assert.Equal(0, Process().Deleted);
        Assert.True(File.Exists(Backup(VideoPath))); // 期限の前は残す

        _now = _now.AddDays(1);
        Assert.Equal(2, Process().Deleted);
        Assert.False(File.Exists(Backup(VideoPath)));
        Assert.False(File.Exists(Backup(SubtitlePath)));
        Assert.Contains(Backup(VideoPath), _recycleBin.Recycled); // 完全削除ではなく、D のごみ箱へ
        Assert.Empty(_library.GetPendingBackupDeletions());
    }

    [Fact]
    public void Deletion_CanBeCancelled_AndWaitsWhileTheBackupIsOffline()
    {
        var work = Work(VideoPath);
        Assert.Null(_library.Delete(work, _library.PlanDelete(work, _library.GetRoots())));
        var deletions = _library.GetPendingBackupDeletions();
        _library.CancelBackupDeletion(deletions.Single(d => d.RelativePath == VideoPath));

        Disconnect();
        _now = _now.AddDays(30);
        Assert.Equal(0, Process().Deleted);
        Assert.Single(_library.GetPendingBackupDeletions()); // 未接続のあいだは待つ

        Reconnect();
        Assert.Equal(1, Process().Deleted);
        Assert.True(File.Exists(Backup(VideoPath))); // 取り消したものは残る
        Assert.False(File.Exists(Backup(SubtitlePath)));
    }

    [Fact]
    public void RecycleBinUnavailable_FailsUnlessPermanentDeleteIsAllowed()
    {
        var work = Work(VideoPath);
        Assert.Null(_library.Delete(work, _library.PlanDelete(work, _library.GetRoots())));
        _now = _now.AddDays(8);
        _library = CreateLibrary(new FakeRecycleBin { Unavailable = "ごみ箱が使えないドライブです" });

        var result = Process();

        Assert.Equal(2, result.Failed);
        Assert.True(File.Exists(Backup(VideoPath)));
        Assert.Contains("完全削除を許可", _library.GetPendingBackupDeletions()[0].Error);

        _library.BackupPermanentDelete = true;
        Assert.Equal(0, Process().Deleted); // 失敗したものは「今すぐ反映」で試し直す
        Assert.Equal(2, Process(retryFailed: true).Deleted);
        Assert.False(File.Exists(Backup(VideoPath)));
        Assert.Contains(_journal.ReadAll(), e => e.Operation == "backup-delete" && e.State == "done");
    }

    [Fact]
    public void DeleteAfterDays_IsTakenFromTheSetting()
    {
        _library.BackupDeleteAfterDays = 14;
        var work = Work(VideoPath);
        Assert.Null(_library.Delete(work, _library.PlanDelete(work, _library.GetRoots())));

        Assert.All(_library.GetPendingBackupDeletions(), d => Assert.Equal(_now.AddDays(14), d.DueAtUtc));
    }

    [Fact]
    public void RemovingThePair_CancelsWaitingWork_AndLeavesTheBackupFiles()
    {
        Disconnect();
        MoveVideoTo20Anime();
        var other = Work(@"10_video\ABC-123 架空の品番作品 (1).mp4");
        Assert.Null(_library.Delete(other, _library.PlanDelete(other, _library.GetRoots())));

        _library.RemoveBackupPair(_root.Id);
        Reconnect();
        _now = _now.AddDays(30);
        Process();

        Assert.Empty(_library.GetBackupTasks());
        Assert.Empty(_library.GetPendingBackupDeletions());
        Assert.True(File.Exists(Backup(VideoPath)));
        Assert.True(File.Exists(Backup(@"10_video\ABC-123 架空の品番作品 (1).mp4")));
    }

    [Fact]
    public void WithoutAPair_NothingIsQueued()
    {
        _library.RemoveBackupPair(_root.Id);
        MoveVideoTo20Anime();

        Assert.Empty(_library.GetBackupTasks());
        Assert.True(File.Exists(Backup(VideoPath)));
    }

    [Fact]
    public async Task Shell_ShowsTheBackupRows_AndCancelsADeletion()
    {
        Disconnect();
        MoveVideoTo20Anime();
        var other = Work(@"10_video\ABC-123 架空の品番作品 (1).mp4");
        Assert.Null(_library.Delete(other, _library.PlanDelete(other, _library.GetRoots())));
        var dialogs = new Dialogs { Folder = _backupPath };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();
        shell.LoadBackups();

        var row = Assert.Single(shell.BackupRoots);
        Assert.Equal(Path.GetFileName(_rootPath) + "（全体）", row.Name);
        Assert.Contains("接続されていません", row.StateText);
        Assert.Equal(2, shell.BackupTasks.Count);
        Assert.All(shell.BackupTasks, t => Assert.Equal("待機中", t.StateText));
        var deletion = Assert.Single(shell.BackupDeletions);

        await shell.CancelBackupDeletionCommand.ExecuteAsync(deletion);
        Assert.Empty(shell.BackupDeletions);

        Reconnect();
        await shell.ProcessBackupsNowCommand.ExecuteAsync(null);
        Assert.Contains("反映 2 件", shell.StatusText);
        Assert.True(File.Exists(Backup(MovedVideo)));

        shell.SetBackupDaysCommand.Execute("14");
        Assert.Equal(14, _library.BackupDeleteAfterDays);

        await shell.RemoveBackupFolderCommand.ExecuteAsync(shell.BackupRoots.Single());
        Assert.Empty(shell.BackupRoots);
        Assert.True(shell.HasNoBackupPairs);
        Assert.Equal(1, dialogs.Confirmed);
    }

    [Fact]
    public async Task Shell_SyncAll_ShowsThePlan_ThenCopiesAfterConfirming()
    {
        const string NewFile = @"10_video\架空の足りない動画.mp4";
        File.WriteAllBytes(Primary(NewFile), [1, 2, 3]);
        File.WriteAllBytes(Backup("バックアップ先にだけある.txt"), [1]);
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.SyncAllBackupsCommand.ExecuteAsync(null);

        Assert.Equal(1, dialogs.Confirmed);
        Assert.Contains(dialogs.LastDetails, d => d.Contains("＋ " + NewFile, StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d.Contains("－ バックアップ先にだけある.txt", StringComparison.Ordinal));
        Assert.True(File.Exists(Backup(NewFile)));
        Assert.Contains("写した 1 件・削除予定 1 件", shell.StatusText);

        // 揃ったあとは確認を出さずに知らせる
        await shell.SyncAllBackupsCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Confirmed);
        Assert.Equal("バックアップ先はバックアップ元と同じ構成です", shell.StatusText);
    }

    /// <summary>
    /// v1.1.0（2026-11-06 ユーザー決定「整理のたびに揃える」）: 受信箱から入れる先へ移すと、移した分の反映に続けて、
    /// 触れた場所のバックアップ先を確認なしで揃える（足りないものを写し、バックアップ先にだけあるものは削除予定）。揃っていれば何も足さない。
    /// </summary>
    [Fact]
    public async Task Shell_MoveFromInbox_SyncsTheTouchedBackupWithoutConfirming()
    {
        const string Missing = @"20_anime\架空の写していない動画.mp4";
        File.WriteAllBytes(Primary(Missing), [1, 2, 3]);
        File.WriteAllBytes(Backup(@"20_anime\バックアップ先にだけある.txt"), [1]);
        _library.SetFolderSetting(new FolderSetting(_root.Id, "10_video", FolderHandling.Inbox, null));
        _library.AddMediaDefinition("アニメ", "tv", MediaKind.Video, ["mp4", "mkv"], [new MediaFolder(_root.Id, "20_anime")], null);
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == VideoPath);

        await shell.MoveToCommand.ExecuteAsync(shell.Destinations.Single(d => d.Header == "アニメ: 20_anime"));

        Assert.Equal(0, dialogs.Confirmed); // 確認の画面は出さない
        Assert.True(File.Exists(Backup(MovedVideo))); // 移した分の反映
        Assert.False(File.Exists(Backup(VideoPath)));
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Backup(Missing))); // 揃えて写した
        var deletion = Assert.Single(_library.GetPendingBackupDeletions());
        Assert.Equal(@"20_anime\バックアップ先にだけある.txt", deletion.RelativePath);
        Assert.True(File.Exists(Backup(@"20_anime\バックアップ先にだけある.txt"))); // すぐには消さない
        Assert.StartsWith("「夜明けの記録」を「", shell.StatusText); // 移した結果の文に続けて書く
        Assert.Contains("バックアップ先を揃えました: 写した 1 件・削除予定 1 件", shell.StatusText);

        // もう揃っていれば、移した結果の文だけ
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        File.WriteAllBytes(Primary(@"10_video\架空の次の動画.mp4"), [4, 5]);
        File.WriteAllBytes(Backup(@"10_video\架空の次の動画.mp4"), [4, 5]);
        _library.ScanRoot(_library.GetRoots().Single());
        shell.Reload();
        shell.SelectedItem = shell.Works.Single(w => w.Work.SourcePath == @"10_video\架空の次の動画.mp4");
        await shell.MoveToCommand.ExecuteAsync(shell.Destinations.Single(d => d.Header == "アニメ: 20_anime"));
        Assert.Equal(0, dialogs.Confirmed);
        Assert.True(File.Exists(Backup(@"20_anime\架空の次の動画.mp4")));
        Assert.DoesNotContain("バックアップ先", shell.StatusText);
        Assert.Contains("へ移しました", shell.StatusText);
    }

    private sealed class Collect : IProgress<BackupCopyProgress>
    {
        public List<BackupCopyProgress> Reports { get; } = [];

        public Action<BackupCopyProgress>? OnReport { get; init; }

        public void Report(BackupCopyProgress value)
        {
            Reports.Add(value);
            OnReport?.Invoke(value);
        }
    }

    /// <summary>
    /// v1.3.0（2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）: 揃えるは写すファイルの数と大きさで報告し、
    /// 中止すると写し終えたものだけ残して、削除予定は作らない。
    /// </summary>
    [Fact]
    public void Sync_ReportsProgress_AndCancellingSchedulesNoDeletions()
    {
        File.WriteAllBytes(Primary(@"10_video\架空の足りない 1.mp4"), new byte[1000]);
        File.WriteAllBytes(Primary(@"10_video\架空の足りない 2.mp4"), new byte[2000]);
        File.WriteAllBytes(Backup("バックアップ先にだけある.txt"), [1]);
        var collect = new Collect();

        var preview = PlanSync();
        var result = _library.RunBackupSync(preview, collect);

        var last = collect.Reports[^1];
        Assert.Equal((2, 2, 3000L, 3000L), (last.DoneFiles, last.TotalFiles, last.DoneBytes, last.TotalBytes));
        Assert.False(result.Cancelled);

        // もう一度、足りないものを作って、1 つ目を写したところで中止
        File.Delete(Backup(@"10_video\架空の足りない 1.mp4"));
        File.Delete(Backup(@"10_video\架空の足りない 2.mp4"));
        foreach (var deletion in _library.GetPendingBackupDeletions())
            _library.CancelBackupDeletion(deletion);
        using var cancel = new CancellationTokenSource();
        var stopping = new Collect { OnReport = p => { if (p.DoneFiles == 1) cancel.Cancel(); } };

        var stopped = _library.RunBackupSync(PlanSync(), stopping, cancel.Token);

        Assert.True(stopped.Cancelled);
        Assert.Equal((1, 0, 0), (stopped.Copied, stopped.Failed, stopped.Scheduled));
        Assert.True(File.Exists(Backup(@"10_video\架空の足りない 1.mp4")));
        Assert.False(File.Exists(Backup(@"10_video\架空の足りない 2.mp4")));
        Assert.DoesNotContain(_library.GetPendingBackupDeletions(), d => d.State == "pending");
    }

    /// <summary>v1.3.0: 反映は件数で報告する。中止したら残りは待ったまま（失敗にしない）で、次の反映で行う。</summary>
    [Fact]
    public void Process_ReportsCount_AndCancelledTasksStayPending()
    {
        MoveVideoTo20Anime();
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();

        var stopped = _library.ProcessBackups(_library.GetRoots(), cancellationToken: cancel.Token);

        Assert.True(stopped.Cancelled);
        Assert.Equal(2, _library.GetBackupTasks().Count(t => t.State == "pending"));

        var collect = new Collect();
        var result = _library.ProcessBackups(_library.GetRoots(), progress: collect);

        Assert.Equal(2, result.Done);
        Assert.Equal((2, 2), (collect.Reports[^1].DoneFiles, collect.Reports[^1].TotalFiles));
        Assert.True(File.Exists(Backup(MovedVideo)));

        // 何もないときは報告しない（画面に欄を出さない）
        var none = new Collect();
        _library.ProcessBackups(_library.GetRoots(), progress: none);
        Assert.Empty(none.Reports);
    }

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Folder { get; init; }

        public int Confirmed { get; private set; }

        public string? PickFolder(string title) => Folder;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public IReadOnlyList<string> LastDetails { get; private set; } = [];

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            LastDetails = details;
            return true;
        }
    }

    /// <summary>
    /// v0.50.0（2026-10-30 ユーザー決定: 新しいファイルは走査のたびに自動でバックアップへ写す）: アプリを通さずに入れたファイルだけを積み、
    /// コピー → 照合で写す。未接続なら待ち、同じ大きさのものがあれば写し済み、違えば上書きしない。
    /// </summary>
    [Fact]
    public void Scan_CopiesOnlyNewFilesToTheBackup_WaitsWhileDisconnected_AndNeverOverwrites()
    {
        const string NewVideo = @"10_video\架空の新しい動画.mp4";
        const string SameVideo = @"10_video\架空の写し済みの動画.mp4";
        const string OtherVideo = @"10_video\架空の別の中身の動画.mp4";
        File.WriteAllBytes(Primary(NewVideo), [1, 2, 3, 4]);
        File.WriteAllBytes(Primary(SameVideo), [5, 6, 7]);
        File.WriteAllBytes(Backup(SameVideo), [5, 6, 7]);
        File.WriteAllBytes(Primary(OtherVideo), [8, 9]);
        File.WriteAllBytes(Backup(OtherVideo), [1, 1, 1, 1, 1]);
        Disconnect();

        var summary = _library.ScanRoot(_library.GetRoots().Single())!;

        Assert.Equal(3, summary.BackupQueued); // 前から知っているファイルは積まない
        Assert.Equal(new[] { NewVideo, OtherVideo, SameVideo }.Order(StringComparer.Ordinal), _library.GetBackupTasks().Select(t => t.ToPath).Order(StringComparer.Ordinal));
        Assert.All(_library.GetBackupTasks(), t => Assert.Equal(("copy", _root.Id, _root.Id), (t.Operation, t.FromRootId, t.ToRootId)));
        Assert.Equal(3, Process().Waiting); // 未接続なら待つ
        Assert.False(File.Exists(Backup(NewVideo)));

        Reconnect();
        var result = Process();

        Assert.Equal((2, 1), (result.Done, result.Failed));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(Backup(NewVideo)));
        Assert.Equal([1, 1, 1, 1, 1], File.ReadAllBytes(Backup(OtherVideo))); // 上書きしない
        var failed = Assert.Single(_library.GetBackupTasks());
        Assert.Equal(OtherVideo, failed.ToPath);
        Assert.Contains("上書きしません", failed.Error);
        Assert.True(File.Exists(Primary(NewVideo))); // 保管先はそのまま

        // 次の走査では、もう知っているので積まない
        Assert.Equal(0, _library.ScanRoot(_library.GetRoots().Single())!.BackupQueued);
    }

    [Fact]
    public void FirstScan_DoesNotCopyTheWholeLibrary()
    {
        var otherPath = _temp.Combine("E", "別のライブラリ");
        Directory.CreateDirectory(Path.Combine(otherPath, "10_video"));
        File.WriteAllBytes(Path.Combine(otherPath, @"10_video\架空の動画.mp4"), [1, 2]);
        var otherBackup = _temp.Combine("D", "別のライブラリ");
        Directory.CreateDirectory(otherBackup);
        var other = _library.AddRoot(otherPath).Root!;
        Assert.Null(_library.SetBackupPair(other, otherBackup));

        var summary = _library.ScanRoot(_library.GetRoots().Single(r => r.Root.Id == other.Id))!;

        Assert.Equal(0, summary.BackupQueued);
        Assert.Empty(_library.GetBackupTasks());
    }

    /// <summary>v0.63.0（2026-11-04 ユーザー決定: バックアップ先はメディアの対象フォルダーごと）: 中のフォルダーは別のバックアップ先へ写せる。</summary>
    [Fact]
    public void PairFor_PicksTheDeepestFolder()
    {
        var pairs = new[]
        {
            new BackupPair("r", "v", "all", null, ""),
            new BackupPair("r", "v", "video", null, "10_video"),
            new BackupPair("s", "v", "other", null, ""),
        };

        Assert.Equal("video", LibraryService.PairFor(pairs, "r", @"10_VIDEO\a.mp4")!.RelativePath);
        Assert.Equal("all", LibraryService.PairFor(pairs, "r", @"10_video2\a.mp4")!.RelativePath); // 名前の先頭が同じだけの別フォルダー
        Assert.Equal("all", LibraryService.PairFor(pairs, "r", @"40_voice\a.mp3")!.RelativePath);
        Assert.Null(LibraryService.PairFor(pairs, "t", "a.mp4"));
        Assert.Equal(@"a\b.mp4", LibraryService.PathInPair(pairs[1], @"10_video\a\b.mp4"));
    }

    [Fact]
    public void FolderPair_CopiesIntoItsOwnDestination_AndRemovingItKeepsTheOthers()
    {
        _library.RemoveBackupPair(_root.Id);
        var videoBackup = _temp.Combine("D", "動画の写し");
        Directory.CreateDirectory(videoBackup);
        Assert.Null(_library.SetBackupPair(_root, "10_video", videoBackup));
        Assert.Null(_library.SetBackupPair(_root, "", _backupPath));
        Assert.Equal(2, _library.GetBackupPairs().Count);
        Directory.CreateDirectory(Path.Combine(videoBackup, "中"));
        Assert.Contains("のバックアップ先と重なっています", _library.SetBackupPair(_root, "40_voice", Path.Combine(videoBackup, "中"))); // 重なるバックアップ先は断る

        const string NewVideo = @"10_video\架空の新しい動画.mp4";
        const string NewImage = @"30_image\架空の新しい画像.png";
        Directory.CreateDirectory(Path.GetDirectoryName(Primary(NewImage))!);
        File.WriteAllBytes(Primary(NewVideo), [1, 2, 3]);
        File.WriteAllBytes(Primary(NewImage), [4, 5]);
        Assert.Equal(2, _library.ScanRoot(_library.GetRoots().Single())!.BackupQueued);

        _library.RemoveBackupPair(_root.Id, "");
        Assert.Equal(NewVideo, Assert.Single(_library.GetBackupTasks()).ToPath); // 外したバックアップ先の分だけ取り消す
        Process();

        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(videoBackup, "架空の新しい動画.mp4"))); // 対象フォルダーの中の場所で写す
        Assert.False(File.Exists(Backup(NewVideo)));
        Assert.False(File.Exists(Backup(NewImage)));
    }

    // ---- v0.75.0: バックアップ先を同じ構成に揃える ----

    private BackupSyncPreview PlanSync(BackupPair? pair = null) =>
        _library.PlanBackupSync(pair ?? _library.GetBackupPairs().Single(), _library.GetRoots());

    [Fact]
    public void Sync_AlreadyCopiedTree_IsInSync()
    {
        var preview = PlanSync();

        Assert.Null(preview.Error);
        Assert.True(preview.Plan!.IsInSync);
        Assert.Empty(preview.Plan.Different);
        Assert.True(preview.Plan.SameFiles > 0);
    }

    [Fact]
    public void Sync_CopiesMissing_SchedulesExtras_AndLeavesDifferentFilesAlone()
    {
        const string NewFile = @"10_video\架空の足りない動画.mp4";
        const string NewFolder = @"50_new\架空の新しいフォルダー";
        File.WriteAllBytes(Primary(NewFile), [1, 2, 3]);
        Directory.CreateDirectory(Primary(NewFolder));
        File.WriteAllBytes(Path.Combine(Primary(NewFolder), "a.png"), [4]);
        File.WriteAllBytes(Path.Combine(Primary(NewFolder), "b.png"), [5, 6]);
        File.Delete(Primary(SubtitlePath)); // 元で消したもの → バックアップ先にだけある
        Directory.CreateDirectory(Backup(@"60_old\架空の古いフォルダー"));
        File.WriteAllBytes(Backup(@"60_old\架空の古いフォルダー\c.png"), [7]);
        File.AppendAllText(Backup(VideoPath), "違う中身"); // 同じ名前で中身が違う
        var differentBefore = File.ReadAllBytes(Backup(VideoPath));

        var preview = PlanSync();
        var plan = preview.Plan!;

        Assert.Equal([NewFile, "50_new"], plan.Copies.Select(c => c.Path).OrderBy(p => p.StartsWith("10_") ? 0 : 1).ToArray());
        Assert.Equal(3, plan.CopyFiles); // 足りないフォルダーはまるごと（中の 2 件）
        Assert.Equal([SubtitlePath, "60_old"], plan.Extras.Select(e => e.Path).OrderBy(p => p.StartsWith("10_") ? 0 : 1).ToArray());
        Assert.Equal([VideoPath], plan.Different);

        var result = _library.RunBackupSync(preview);

        Assert.Equal(new BackupSyncResult(3, 0, 2, []), result with { Errors = [] });
        Assert.Empty(result.Errors);
        Assert.True(File.Exists(Backup(NewFile)));
        Assert.True(File.Exists(Backup(Path.Combine(NewFolder, "b.png"))));
        Assert.Equal(differentBefore, File.ReadAllBytes(Backup(VideoPath))); // 上書きしない
        Assert.True(File.Exists(Backup(SubtitlePath))); // すぐには消さない
        var deletions = _library.GetPendingBackupDeletions();
        Assert.Equal([SubtitlePath, "60_old"], deletions.Select(d => d.RelativePath).OrderBy(p => p.StartsWith("10_") ? 0 : 1).ToArray());
        Assert.All(deletions, d => Assert.Equal(_now.AddDays(7), d.DueAtUtc));

        // 期限が来たらバックアップ先から消えて、同じ構成になる（中身が違うものだけが残る）
        _now = _now.AddDays(8);
        Process();
        Assert.False(File.Exists(Backup(SubtitlePath)));
        Assert.False(Directory.Exists(Backup("60_old")));
        var after = PlanSync().Plan!;
        Assert.True(after.IsInSync);
        Assert.Equal([VideoPath], after.Different);
    }

    [Fact]
    public void Sync_EmptyBackup_CopiesTheWholeTree_AndDoesNotScheduleTwice()
    {
        var empty = _temp.Combine("D", "空のバックアップ先");
        Directory.CreateDirectory(empty);
        Assert.Null(_library.SetBackupPair(_root, empty));

        var preview = PlanSync();
        Assert.Empty(preview.Plan!.Extras);
        var result = _library.RunBackupSync(preview);

        Assert.Equal(0, result.Failed);
        var files = Directory.EnumerateFiles(_rootPath, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_rootPath, f)).Order().ToList();
        Assert.Equal(files, Directory.EnumerateFiles(empty, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(empty, f)).Order().ToList());
        Assert.True(PlanSync().Plan!.IsInSync);

        // バックアップ先にだけあるものは、2 回揃えても削除予定は 1 つ
        File.WriteAllBytes(Path.Combine(empty, "余分.txt"), [1]);
        _library.RunBackupSync(PlanSync());
        Assert.Empty(PlanSync().Plan!.Extras);
        Assert.Single(_library.GetPendingBackupDeletions());
    }

    [Fact]
    public void Sync_LeavesFoldersWithTheirOwnBackupToThem()
    {
        var videoBackup = _temp.Combine("D", "動画の写し");
        Directory.CreateDirectory(videoBackup);
        Assert.Null(_library.SetBackupPair(_root, "10_video", videoBackup));
        File.WriteAllBytes(Primary(@"10_video\架空の新しい動画.mp4"), [1]);

        var whole = PlanSync(_library.GetBackupPairs().Single(p => p.SourcePath.Length == 0)).Plan!;
        Assert.DoesNotContain(whole.Copies, c => c.Path.StartsWith("10_video", StringComparison.Ordinal));
        Assert.DoesNotContain(whole.Extras, e => e.Path.StartsWith("10_video", StringComparison.Ordinal)); // 全体のバックアップ先の古い 10_video も消さない

        var video = PlanSync(_library.GetBackupPairs().Single(p => p.SourcePath == "10_video")).Plan!;
        Assert.Contains(video.Copies, c => c.Path == "架空の新しい動画.mp4");
    }

    [Fact]
    public void Sync_CancelsPendingDeletionsOfFilesThatAreBackInTheSource()
    {
        var work = Work(VideoPath);
        var bytes = File.ReadAllBytes(Primary(VideoPath));
        var time = File.GetLastWriteTimeUtc(Primary(VideoPath));
        var plan = _library.PlanDelete(work, _library.GetRoots());
        Assert.Null(_library.Delete(work, plan));
        Assert.Contains(_library.GetPendingBackupDeletions(), d => d.RelativePath == VideoPath);

        File.WriteAllBytes(Primary(VideoPath), bytes); // 手で戻した
        File.SetLastWriteTimeUtc(Primary(VideoPath), time);
        _library.RunBackupSync(PlanSync());

        Assert.DoesNotContain(_library.GetPendingBackupDeletions(), d => d.RelativePath == VideoPath);
    }

    [Fact]
    public void Sync_WithTheBackupDriveUnplugged_SaysWhy()
    {
        Disconnect();

        var preview = PlanSync();

        Assert.Null(preview.Plan);
        Assert.Equal("バックアップ先のドライブが接続されていません", preview.Error);
        Assert.Equal(["バックアップ先のドライブが接続されていません"], _library.RunBackupSync(preview).Errors);
    }

    private BackupRun? LastRun => _library.GetBackupRuns().GetValueOrDefault((_root.Id, ""));

    /// <summary>2026-11-09 ユーザー希望「バックアップをいつ実行したかわかるようにしてほしい」: 揃えると日時と結果が残り、中止のあとに作業を 1 件済ませても中止のまま。</summary>
    [Fact]
    public void Sync_RecordsWhenItRan_AndACancelStaysUntilTheNextFullRun()
    {
        Assert.Null(LastRun);
        File.WriteAllBytes(Primary(@"10_video\架空の足りない動画.mp4"), [1, 2, 3]);

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        _library.RunBackupSync(PlanSync(), cancellationToken: cancel.Token);
        var cancelledAt = _now;
        Assert.Equal(new BackupRun(cancelledAt, BackupRun.Cancelled), LastRun);

        _now = _now.AddHours(1);
        MoveVideoTo20Anime();
        Assert.True(Process().Done > 0);
        Assert.Equal(new BackupRun(cancelledAt, BackupRun.Cancelled), LastRun);

        _now = _now.AddHours(1);
        _library.RunBackupSync(PlanSync());
        Assert.Equal(new BackupRun(_now, BackupRun.Done), LastRun);

        // 待っている作業を行っても新しくなる（走査で見つけたファイルや移動は、自動のバックアップの実行そのもの）
        _now = _now.AddHours(1);
        var other = Work(@"10_video\ABC-123 架空の品番作品 (1).mp4");
        Assert.True(_library.MoveWorkTo(other, _root.Id, "20_anime", _library.GetRoots()).Succeeded);
        Process();
        Assert.Equal(new BackupRun(_now, BackupRun.Done), LastRun);
    }

    /// <summary>接続していなくて行えなかったときは、実行した記録を残さない。</summary>
    [Fact]
    public void Sync_RecordsNothing_WhenItCouldNotRun()
    {
        Disconnect();
        _library.RunBackupSync(PlanSync());
        Assert.Null(LastRun);
    }

    /// <summary>同じバックアップ先を選び直しても記録は残り、別の先に変えると前の記録は引き継がない。</summary>
    [Fact]
    public void ChangingTheBackupFolder_ClearsTheRecord()
    {
        _library.RunBackupSync(PlanSync());
        Assert.NotNull(LastRun);

        Assert.Null(_library.SetBackupPair(_root, _backupPath));
        Assert.NotNull(LastRun);

        Assert.Null(_library.SetBackupPair(_root, Directory.CreateDirectory(_temp.Combine("D", "別の先")).FullName));
        Assert.Null(LastRun);
    }

    /// <summary>比べて写すものがなくても実行として残り、画面の行と先頭に出る。</summary>
    [Fact]
    public async Task Shell_RecordsARunThatFoundNothingToCopy_AndShowsIt()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), new Dialogs()));
        shell.Reload();
        shell.LoadBackups();
        Assert.Equal("実行の記録はまだありません", shell.BackupLastRunText);
        Assert.Equal("実行の記録はまだありません", shell.BackupRoots.Single().LastRunText);

        await shell.SyncAllBackupsCommand.ExecuteAsync(null);

        Assert.Equal("バックアップ先はバックアップ元と同じ構成です", shell.StatusText);
        Assert.Equal(new BackupRun(_now, BackupRun.Done), LastRun);
        shell.LoadBackups();
        Assert.StartsWith($"最後の実行: {_now.ToLocalTime():yyyy/MM/dd HH:mm}", shell.BackupRoots.Single().LastRunText);
        Assert.Equal(shell.BackupRoots.Single().LastRunText, shell.BackupLastRunText);
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
    }
}
