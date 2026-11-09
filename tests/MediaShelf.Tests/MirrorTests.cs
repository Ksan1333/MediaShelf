using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 完全バックアップ（v1.2.0。2026-11-06 ユーザー決定: どのフォルダーでも・押したときだけ・要らないものはすぐごみ箱へ・中身が違うものは置き換える）。
/// 一時フォルダーに「E」「D」の 2 つのボリュームを作り、E の架空のフォルダーを D の架空のフォルダーへ写す。
/// </summary>
public sealed class MirrorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin;
    private readonly LibraryService _library;
    private readonly string _source;
    private readonly string _target;

    public MirrorTests() : this(new FakeRecycleBin())
    {
    }

    private MirrorTests(FakeRecycleBin recycleBin)
    {
        _recycleBin = recycleBin;
        _volumes.Set("vol-e", _temp.Combine("E"));
        _volumes.Set("vol-d", _temp.Combine("D"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), _recycleBin, journal);
        _source = Directory.CreateDirectory(_temp.Combine("E", "架空のセーブ")).FullName;
        _target = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空のセーブ")).FullName;
    }

    public void Dispose() => _temp.Dispose();

    private static void Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private static string[] Tree(string folder) =>
        [.. Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(folder, p) + (Directory.Exists(p) ? "\\" : ":" + Convert.ToHexString(File.ReadAllBytes(p))))
            .Order(StringComparer.OrdinalIgnoreCase)];

    private MirrorPreview Plan() => _library.PlanMirror(_library.GetMirrorPairs().Single());

    [Fact]
    public void Add_RejectsOverlapsDriveRootsAndLibraryFolders_AndKeepsNoDriveLetter()
    {
        Assert.Equal("バックアップ元とバックアップ先が同じか、片方がもう片方の中にあります", _library.AddMirrorPair(_source, _source));
        Assert.Equal("バックアップ元とバックアップ先が同じか、片方がもう片方の中にあります",
            _library.AddMirrorPair(_source, Directory.CreateDirectory(Path.Combine(_source, "中")).FullName));
        Assert.StartsWith("バックアップ先にドライブのいちばん上は選べません", _library.AddMirrorPair(_source, _temp.Combine("D")));
        Assert.Equal("バックアップ先のフォルダーが見つかりません", _library.AddMirrorPair(_source, _temp.Combine("D", "ない")));
        var library = DemoLibrary.Create(_temp.Combine("D"));
        _library.AddRoot(library);
        Assert.StartsWith("バックアップ先がライブラリのフォルダー", _library.AddMirrorPair(_source, Directory.CreateDirectory(Path.Combine(library, "架空の中")).FullName));
        Assert.Empty(_library.GetMirrorPairs());

        Assert.Null(_library.AddMirrorPair(_source, _target));
        var pair = Assert.Single(_library.GetMirrorPairs());
        Assert.Equal(("vol-e", "架空のセーブ", "vol-d", @"写し\架空のセーブ"), (pair.SourceVolumeId, pair.SourcePath, pair.TargetVolumeId, pair.TargetPath));
        Assert.StartsWith("バックアップ先が、ほかの完全バックアップのバックアップ先", _library.AddMirrorPair(_source, Path.GetDirectoryName(_target)!));
        Assert.StartsWith("バックアップ元が、ほかの完全バックアップのバックアップ先",
            _library.AddMirrorPair(_target, Directory.CreateDirectory(_temp.Combine("E", "別の写し")).FullName));

        _library.RemoveMirrorPair(pair.Id);
        Assert.Empty(_library.GetMirrorPairs());
        Assert.True(Directory.Exists(_target)); // 外してもファイルには触れない
    }

    /// <summary>
    /// v1.2.1（2026-11-06 ユーザー「完全バックアップが足せない」）: メディアの歯車のバックアップ先（D:\写し\架空の棚\1_anime）と同じ並びで重なる
    /// 完全バックアップ（E:\架空の棚 → D:\写し\架空の棚）は足せる。並びが食い違う重なり（→ D:\写し）は、そのバックアップ先を消してしまうので断る。
    /// </summary>
    [Fact]
    public void Add_AllowsOverlapWithAMediaBackupOnlyWhenTheLayoutMatches()
    {
        var library = Directory.CreateDirectory(_temp.Combine("E", "架空の棚")).FullName;
        Directory.CreateDirectory(Path.Combine(library, "1_anime"));
        var root = _library.AddRoot(library).Root!;
        var animeBackup = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空の棚", "1_anime")).FullName;
        Assert.Null(_library.SetBackupPair(root, "1_anime", animeBackup));

        Assert.StartsWith("バックアップ先が、メディアの歯車で決めたバックアップ先", _library.AddMirrorPair(library, _temp.Combine("D", "写し")));
        Assert.StartsWith("バックアップ先が、メディアの歯車で決めたバックアップ先",
            _library.AddMirrorPair(_source, Path.GetDirectoryName(animeBackup)!)); // バックアップ元が違うフォルダー
        Assert.Empty(_library.GetMirrorPairs());

        Assert.Null(_library.AddMirrorPair(library, Path.GetDirectoryName(animeBackup)!));
        Assert.Single(_library.GetMirrorPairs());

        // 歯車のバックアップ先の中へ、同じ並びで（E:\架空の棚\1_anime\中 → D:\写し\架空の棚\1_anime\中）
        var inner = Directory.CreateDirectory(Path.Combine(library, @"1_anime\中")).FullName;
        var innerBackup = Directory.CreateDirectory(Path.Combine(animeBackup, "中")).FullName;
        Assert.StartsWith("バックアップ先が、ほかの完全バックアップのバックアップ先", _library.AddMirrorPair(inner, innerBackup));
        _library.RemoveMirrorPair(_library.GetMirrorPairs().Single().Id);
        Assert.Null(_library.AddMirrorPair(inner, innerBackup));
        var other = Directory.CreateDirectory(Path.Combine(animeBackup, "別")).FullName;
        Assert.StartsWith("バックアップ先が、メディアの歯車で決めたバックアップ先", _library.AddMirrorPair(_source, other)); // 歯車のバックアップ先の中へ、違うバックアップ元から
    }

    [Fact]
    public void Run_MakesTheTargetExactlyTheSource_RecyclingExtrasAndReplacingDifferentFiles()
    {
        Write(Path.Combine(_source, "a.sav"), [1, 2]);
        Write(Path.Combine(_source, @"中\b.sav"), [3]);
        Write(Path.Combine(_source, @"新しいフォルダー\c.sav"), [4, 4]);
        Write(Path.Combine(_source, "変わった.sav"), [5, 5, 5]);
        Write(Path.Combine(_target, "a.sav"), [1, 2]);
        File.SetLastWriteTimeUtc(Path.Combine(_target, "a.sav"), File.GetLastWriteTimeUtc(Path.Combine(_source, "a.sav")));
        Write(Path.Combine(_target, @"中\要らない.sav"), [9]);
        Write(Path.Combine(_target, "変わった.sav"), [0]);
        Write(Path.Combine(_target, @"要らないフォルダー\x.sav"), [9, 9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var preview = Plan();
        Assert.Null(preview.Error);
        var plan = preview.Plan!;
        Assert.Equal(["変わった.sav"], plan.Different);
        Assert.Equal(2, plan.Extras.Count);
        Assert.Equal(1, plan.SameFiles);
        Assert.True(File.Exists(Path.Combine(_target, @"中\要らない.sav"))); // 比べるだけでは変えない

        var result = _library.RunMirror(preview);

        Assert.Equal((2, 1, 2, 0), (result.Copied, result.Replaced, result.Recycled, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.Contains(Path.Combine(_target, @"中\要らない.sav"), _recycleBin.Recycled); // すぐごみ箱へ（完全削除ではない）
        Assert.Contains(Path.Combine(_target, "要らないフォルダー"), _recycleBin.Recycled);
        Assert.Contains(Path.Combine(_target, "変わった.sav"), _recycleBin.Recycled); // 置き換える前の古い方もごみ箱へ
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_source, "変わった.sav"))); // バックアップ元はそのまま

        // 2 度目は何もしない（写したファイルの更新日時がバックアップ元と同じ）
        var again = Plan().Plan!;
        Assert.True(again.IsInSync);
        Assert.Empty(again.Different);
    }

    [Fact]
    public void Plan_RefusesWhenTheSourceIsEmptyOrDisconnected()
    {
        Write(Path.Combine(_target, "残す.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        Assert.StartsWith("バックアップ元のフォルダーが空です", Plan().Error);
        Assert.Null(Plan().Plan);

        _volumes.Volumes.RemoveAll(v => v.VolumeId == "vol-e");
        Assert.Equal("バックアップ元のドライブが接続されていません", Plan().Error);
        Assert.True(File.Exists(Path.Combine(_target, "残す.sav")));
    }

    [Fact]
    public void Run_KeepsExtrasWhenTheRecycleBinIsUnavailable()
    {
        using var temp = new MirrorTests(new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がありません" });
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Write(Path.Combine(temp._target, "要らない.sav"), [2]);
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));

        var result = temp._library.RunMirror(temp.Plan());

        Assert.Equal((1, 1), (result.Copied, result.Failed));
        Assert.Contains("ごみ箱がありません", result.Errors.Single());
        Assert.True(File.Exists(Path.Combine(temp._target, "要らない.sav"))); // 完全削除はしない
    }

    [Fact]
    public async Task Shell_AddsAMirror_ShowsTheListBeforeRunning_AndHomeBacksUpEverything()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_target, "要らない.sav"), [2]);
        var dialogs = new Dialogs(_source, _target) { ConfirmResults = new Queue<bool>([true, false, true]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.AddMirrorCommand.ExecuteAsync(null);
        Assert.Single(_library.GetMirrorPairs());
        shell.LoadBackups();
        var row = Assert.Single(shell.Mirrors);
        Assert.Equal(_source, row.SourceText);
        Assert.Equal("接続中", row.StateText);

        // やめると何も変えない
        await shell.RunMirrorCommand.ExecuteAsync(row);
        Assert.Equal("完全バックアップをやめました", shell.StatusText);
        Assert.Contains(dialogs.LastDetails, d => d.Contains("－ 要らない.sav", StringComparison.Ordinal));
        Assert.Contains(dialogs.LastDetails, d => d.Contains("＋ a.sav", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(_target, "要らない.sav")));

        // ホームの「すべてバックアップ」（バックアップ先がなく完全バックアップだけ）
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal("完全バックアップ: 写した 1 件・置き換えた 0 件・ごみ箱へ 1 件", shell.StatusText);
        Assert.Equal(Tree(_source), Tree(_target));

        var confirmed = dialogs.Confirmed;
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(confirmed, dialogs.Confirmed); // 同じなら確認を出さない
        Assert.Equal("完全バックアップ: バックアップ先はバックアップ元と同じです", shell.StatusText);
    }

    /// <summary>v1.2.1: 足せなかった理由は、状態欄だけでなく画面に出す。</summary>
    [Fact]
    public async Task Shell_ShowsWhyAMirrorCannotBeAdded()
    {
        var dialogs = new Dialogs(_source, _temp.Combine("D")) { ConfirmResults = new Queue<bool>([true, true]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.AddMirrorCommand.ExecuteAsync(null);

        Assert.Empty(_library.GetMirrorPairs());
        Assert.Equal(2, dialogs.Confirmed); // 足す前の確認と、足せなかった理由
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith("バックアップ先: ", StringComparison.Ordinal));
        Assert.StartsWith("完全バックアップを足せませんでした: バックアップ先にドライブのいちばん上", shell.StatusText);
    }

    /// <summary>同じスレッドで受け取る進み具合（Progress は別のスレッドに送るので、テストでは順番が崩れる）。</summary>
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
    /// v1.3.0（2026-11-06 ユーザー希望「バックアップの進捗が分かるようにしたい」）: 完全バックアップは、ファイルの数と大きさで進み具合を報告する
    /// （ごみ箱へ移すものは大きさ 0）。最後は全部済んだ数と大きさ。大きさは減らない。
    /// </summary>
    [Fact]
    public void Run_ReportsFilesAndBytesUntilEverythingIsDone()
    {
        Write(Path.Combine(_source, "a.sav"), new byte[300_000]);
        Write(Path.Combine(_source, @"中\b.sav"), new byte[5]);
        Write(Path.Combine(_source, "変わった.sav"), [1, 2, 3]);
        Write(Path.Combine(_target, "変わった.sav"), [9]);
        Write(Path.Combine(_target, "要らない.sav"), [9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var collect = new Collect();

        var result = _library.RunMirror(Plan(), collect);

        Assert.False(result.Cancelled);
        var last = collect.Reports[^1];
        Assert.Equal((4, 4, 300_008L, 300_008L, (string?)null), (last.DoneFiles, last.TotalFiles, last.DoneBytes, last.TotalBytes, last.Current));
        Assert.Contains(collect.Reports, r => r.Current == "要らない.sav");
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.DoneBytes > 0 && r.DoneBytes < 300_008); // 1 つのファイルの途中も
        Assert.True(collect.Reports.Zip(collect.Reports.Skip(1)).All(p => p.First.DoneBytes <= p.Second.DoneBytes));
    }

    /// <summary>v1.3.0: 中止すると、いま写しているものを片付けて止める。写し終えたものは残し、途中のコピーは残さない。</summary>
    [Fact]
    public void Run_StopsWhenCancelled_LeavingNoPartialCopies()
    {
        Write(Path.Combine(_source, "1.sav"), [1]);
        Write(Path.Combine(_source, "2.sav"), new byte[2_000_000]);
        Write(Path.Combine(_source, "3.sav"), [3]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        using var cancel = new CancellationTokenSource();
        var collect = new Collect { OnReport = p => { if (p.Current == "2.sav" && p.DoneBytes > 1) cancel.Cancel(); } };

        var result = _library.RunMirror(Plan(), collect, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((1, 0), (result.Copied, result.Failed)); // 中止は失敗に数えない
        Assert.True(File.Exists(Path.Combine(_target, "1.sav")));
        Assert.False(File.Exists(Path.Combine(_target, "2.sav")));
        Assert.False(File.Exists(Path.Combine(_target, "3.sav")));
        Assert.Empty(Directory.GetFiles(_target, "*" + MoveExecutor.PartialSuffix));
        Assert.True(File.Exists(Path.Combine(_source, "2.sav")));
    }

    /// <summary>v1.3.0: 画面: 行っている間は進み具合の欄を出し、終わったら消す。確認のあとで中止すると「中止しました」。</summary>
    [Fact]
    public async Task Shell_ShowsProgressWhileRunning_AndCanBeCancelled()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        ShellViewModel? shell = null;
        BackupProgressView? seen = null;
        var dialogs = new Dialogs
        {
            ConfirmResults = new Queue<bool>([true]),
            OnConfirm = () =>
            {
                seen = shell!.BackupProgress;
                shell.CancelBackupCommand.Execute(null);
            },
        };
        shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();

        await shell.RunAllMirrorsCommand.ExecuteAsync(null);

        Assert.NotNull(seen); // 確認の画面の間も欄は出ている
        Assert.Equal("完全バックアップ", seen!.Title);
        Assert.True(seen.IsCancelling);
        Assert.Null(shell.BackupProgress); // 終わったら消す
        Assert.False(shell.IsBackupInProgress);
        Assert.DoesNotContain(shell.Activities, a => a.Text.Contains("完全バックアップ", StringComparison.Ordinal));
        Assert.StartsWith("完全バックアップを中止しました: 写した 0 件", shell.StatusText);
        Assert.False(File.Exists(Path.Combine(_target, "a.sav")));
    }

    [Theory]
    [InlineData(0.4, "まもなく")]
    [InlineData(42.2, "約 43 秒")]
    [InlineData(125, "約 3 分")]
    [InlineData(3_900, "約 1 時間 5 分")]
    public void RemainingText_RoundsUp(double seconds, string expected) => Assert.Equal(expected, ShellViewModel.RemainingText(seconds));

    private sealed class Opener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    /// <summary>2026-11-09: やめたら残さない。行うと残る。比べて変えるものがなくても残る。一部できなかった・中止は結果も残す。</summary>
    [Fact]
    public async Task Run_RecordsWhenItRan_ButNotWhenDeclined()
    {
        Write(Path.Combine(_source, "セーブ.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([false, true]) };
        var shell = TestShell.Flat(new ShellViewModel(_library, new Opener(), dialogs));
        shell.Reload();
        BackupRun? Run() => _library.GetMirrorRuns().GetValueOrDefault(_library.GetMirrorPairs().Single().Id);

        await shell.RunAllMirrorsCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Confirmed);
        Assert.Null(Run());

        await shell.RunAllMirrorsCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.Confirmed);
        Assert.Equal(BackupRun.Done, Run()?.State);

        _library.RemoveMirrorPair(_library.GetMirrorPairs().Single().Id);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Null(Run());
        await shell.RunAllMirrorsCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.Confirmed); // 同じなので確認は出ない
        Assert.Equal("完全バックアップ: バックアップ先はバックアップ元と同じです", shell.StatusText);
        Assert.Equal(BackupRun.Done, Run()?.State);

        File.WriteAllBytes(Path.Combine(_source, "セーブ2.sav"), [2]);
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        _library.RunMirror(Plan(), cancellationToken: cancel.Token);
        Assert.Equal(BackupRun.Cancelled, Run()?.State);

        shell.LoadBackups();
        Assert.Contains("中止しました", shell.Mirrors.Single().LastRunText);
    }

    private sealed class Dialogs(params string[] folders) : IDialogService
    {
        private readonly Queue<string> _folders = new(folders);

        public Queue<bool> ConfirmResults { get; init; } = new();

        public Action? OnConfirm { get; init; }

        public int Confirmed { get; private set; }

        public IReadOnlyList<string> LastDetails { get; private set; } = [];

        public string? PickFolder(string title) => _folders.TryDequeue(out var folder) ? folder : null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed++;
            OnConfirm?.Invoke();
            LastDetails = details;
            return ConfirmResults.TryDequeue(out var result) && result;
        }
    }
}
