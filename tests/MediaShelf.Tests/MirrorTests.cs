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

    /// <summary>バックアップ元のファイルを、更新日時をそろえてバックアップ先の別の名前に置く（前に写した状態をまねる）。</summary>
    private void Backed(string sourceRelative, string targetRelative, byte[]? targetBytes = null)
    {
        var source = Path.Combine(_source, sourceRelative);
        var target = Path.Combine(_target, targetRelative);
        Write(target, targetBytes ?? File.ReadAllBytes(source));
        File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(source));
    }

    private static byte[] Big(byte fill) => Enumerable.Repeat(fill, (int)BackupSync.MinRenameFileBytes).ToArray();

    [Fact]
    public void Run_RenamesAFolderInTheBackupInsteadOfCopyingItAgain()
    {
        // 2026-11-19 ユーザー希望「フォルダの名前が変わった可能性を考慮できないものだろうか」
        Write(Path.Combine(_source, @"新しい名前\1.sav"), [1]);
        Write(Path.Combine(_source, @"新しい名前\中\2.sav"), [2, 2]);
        Backed(@"新しい名前\1.sav", @"古い名前\1.sav");
        Backed(@"新しい名前\中\2.sav", @"古い名前\中\2.sav");
        Write(Path.Combine(_source, @"移した先\作品\3.sav"), [3]); // 別のフォルダーへ移したものも
        Directory.CreateDirectory(Path.Combine(_target, "移した先"));
        Backed(@"移した先\作品\3.sav", @"作品\3.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Empty(plan.Copies);
        Assert.Empty(plan.Extras);
        Assert.Equal(2, plan.Renames.Count);
        Assert.Contains(("古い名前", "新しい名前", true, 2), plan.Renames.Select(r => (r.From, r.To, r.IsDirectory, r.Files)));
        Assert.Contains(("作品", @"移した先\作品", true, 1), plan.Renames.Select(r => (r.From, r.To, r.IsDirectory, r.Files)));

        var result = _library.RunMirror(Plan());

        Assert.Equal((0, 0, 0, 2, 0), (result.Copied, result.Replaced, result.Recycled, result.Renamed, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.Empty(_recycleBin.Recycled);
        Assert.True(Plan().Plan!.IsInSync);
    }

    [Fact]
    public void Plan_DoesNotTreatAFolderAsRenamedWhenItsContentsDifferOrAreAmbiguous()
    {
        Write(Path.Combine(_source, @"新しい\1.sav"), [1]);
        Write(Path.Combine(_source, @"新しい\増えた.sav"), [9]);
        Backed(@"新しい\1.sav", @"古い\1.sav");
        // 同じ中身のフォルダーが 2 つあると、どちらの名前を変えたか分からない
        Write(Path.Combine(_source, @"写しA\x.sav"), [5]);
        Backed(@"写しA\x.sav", @"元1\x.sav");
        Backed(@"写しA\x.sav", @"元2\x.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Empty(plan.Renames);
        Assert.Equal(["写しA", "新しい"], plan.Copies.Select(c => c.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["元1", "元2", "古い"], plan.Extras.Select(e => e.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Run_RenamesALargeFileOnlyWhenItsContentIsTheSame()
    {
        Write(Path.Combine(_source, "新しい名前.mp4"), Big(1));
        Backed("新しい名前.mp4", "古い名前.mp4");
        Write(Path.Combine(_source, "別物.mp4"), Big(2));
        File.SetLastWriteTimeUtc(Path.Combine(_source, "別物.mp4"), DateTime.UtcNow.AddHours(-1)); // 同じ時刻だと、どれがどれか分からないので見送る
        Backed("別物.mp4", "似ている.mp4", Big(3)); // 大きさ・更新日時は同じでも中身が違う
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal(2, plan.Renames.Count);
        Assert.Contains(("似ている.mp4", "別物.mp4"), plan.Renames.Select(r => (r.From, r.To)));
        Assert.Contains(("古い名前.mp4", "新しい名前.mp4"), plan.Renames.Select(r => (r.From, r.To)));

        var result = _library.RunMirror(Plan());

        Assert.Equal((1, 1, 1, 0), (result.Copied, result.Recycled, result.Renamed, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.Equal([Path.Combine(_target, "似ている.mp4")], _recycleBin.Recycled); // 違った方は前と同じくごみ箱へ移して写す
    }

    [Fact]
    public void Run_MatchesTheCaseOfRenamedNames()
    {
        Write(Path.Combine(_source, @"Folder\File.sav"), [1]);
        Backed(@"Folder\File.sav", @"folder\file.sav");
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal(1, plan.SameFiles); // 中身は同じと見る
        Assert.Equal([("folder", "Folder"), (@"Folder\file.sav", @"Folder\File.sav")], plan.Renames.Select(r => (r.From, r.To)));
        Assert.All(plan.Renames, r => Assert.True(r.CaseOnly));

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 0), (result.Renamed, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
        Assert.True(Plan().Plan!.IsInSync);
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

        await shell.BackupEverythingCommand.ExecuteAsync(null);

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
        public List<string> Revealed { get; } = [];

        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath)
        {
            Revealed.Add(fullPath);
            return OpenResult.Opened;
        }
    }

    /// <summary>両方に置く（更新日時を揃えるので、実行では「同じ」に見える）。</summary>
    private void WriteBoth(string relative, byte[] source, byte[] target)
    {
        var (a, b) = (Path.Combine(_source, relative), Path.Combine(_target, relative));
        Write(a, source);
        Write(b, target);
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(a));
    }

    private MirrorVerifyPreview PlanVerify(bool restart = false) => _library.PlanMirrorVerify(_library.GetMirrorPairs().Single(), restart);

    private MirrorVerification? Verification() => _library.GetMirrorVerifications().GetValueOrDefault(_library.GetMirrorPairs().Single().Id);

    /// <summary>
    /// 2026-11-10 ユーザー希望「壊れたファイルに気づかないは直してください」: 大きさも更新日時も同じなのに中身が違うファイルは、実行では「同じ」に見える。
    /// 照合なら見つかる。ファイルは変えない（どちらが正しいか分からないので直さない）。
    /// </summary>
    [Fact]
    public void Verify_FindsDamageTheNormalRunCannotSee_AndChangesNothing()
    {
        WriteBoth("正常.sav", [1, 2, 3], [1, 2, 3]);
        var big = new byte[9 * 1024 * 1024]; // 読む単位より後ろだけ違う
        var damagedBig = (byte[])big.Clone();
        damagedBig[^1] = 1;
        WriteBoth(@"中\壊れた.sav", big, damagedBig);
        WriteBoth("空.sav", [], []);
        Write(Path.Combine(_source, "足りない.sav"), [9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var before = Tree(_target);

        Assert.Empty(Plan().Plan!.Different); // 実行では違いが見えない
        var preview = PlanVerify();
        Assert.Equal(3, preview.Files.Count);
        Assert.Equal(1, preview.NotCompared);
        var result = _library.RunMirrorVerify(preview);

        Assert.Equal((3, 1, 1), (result.Checked, result.Problems, result.TotalProblems));
        var problem = Assert.Single(_library.GetMirrorVerifyProblems());
        Assert.Equal((@"中\壊れた.sav", MirrorVerifyProblem.Different), (problem.Path, problem.Kind));
        Assert.Equal(before, Tree(_target));
        Assert.False(Verification()!.IsPaused);

        // 揃っていないものを残したので「問題なし」とは言わない
        Assert.Equal(BackupRun.Partial, Verification()!.State);
        Assert.Contains("揃っていない 1 件", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));
        Assert.Contains("合わない 1 件", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));

        _library.RemoveMirrorPair(_library.GetMirrorPairs().Single().Id); // 組を外すと問題も消える
        Assert.Empty(_library.GetMirrorVerifyProblems());
    }

    [Fact]
    public void Verify_SaysNoProblemsOnlyWhenEverythingWasCompared()
    {
        WriteBoth("a.sav", [1], [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Equal("中身の照合: まだしていません", ShellViewModel.DescribeVerify(null, 0, DateTime.UtcNow));

        _library.RunMirrorVerify(PlanVerify());

        Assert.Equal(BackupRun.Done, Verification()!.State);
        Assert.EndsWith("（たった今・問題なし）", ShellViewModel.DescribeVerify(Verification(), 0, DateTime.UtcNow));
    }

    /// <summary>何時間もかかるので、中止したら次は続きから。見つけた問題は残る。最初からやり直すと消える。</summary>
    [Fact]
    public void Verify_ContinuesWhereItStopped_AndCanRestart()
    {
        WriteBoth("a.sav", [1], [2]);
        WriteBoth("b.sav", [3], [3]);
        WriteBoth("c.sav", [4], [4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        using var cancel = new CancellationTokenSource();
        var collect = new Collect { OnReport = p => { if (p.Current == "b.sav") cancel.Cancel(); } };

        var stopped = _library.RunMirrorVerify(PlanVerify(), collect, cancel.Token);

        Assert.True(stopped.Cancelled);
        Assert.Equal(1, stopped.Checked);
        Assert.True(Verification()!.IsPaused);
        Assert.Contains("途中です", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));
        Assert.Contains("合わない 1 件", ShellViewModel.DescribeVerify(Verification(), 1, DateTime.UtcNow));

        var rest = PlanVerify();
        Assert.True(rest.Resuming);
        Assert.Equal(["b.sav", "c.sav"], rest.Files.Select(f => f.Path));
        var finished = _library.RunMirrorVerify(rest);
        Assert.Equal((2, 0, 1), (finished.Checked, finished.Problems, finished.TotalProblems));
        Assert.False(Verification()!.IsPaused);

        // 終わったら次は最初から。やり直すと前の結果を消して見つけ直す
        Assert.False(PlanVerify().Resuming);
        File.WriteAllBytes(Path.Combine(_target, "a.sav"), [1]);
        File.SetLastWriteTimeUtc(Path.Combine(_target, "a.sav"), File.GetLastWriteTimeUtc(Path.Combine(_source, "a.sav")));
        _library.RunMirrorVerify(PlanVerify());
        Assert.Empty(_library.GetMirrorVerifyProblems());

        using var again = new CancellationTokenSource();
        collect = new Collect { OnReport = p => { if (p.Current == "b.sav") again.Cancel(); } };
        _library.RunMirrorVerify(PlanVerify(), collect, again.Token);
        Assert.True(Verification()!.IsPaused);
        var restart = PlanVerify(restart: true);
        Assert.False(restart.Resuming);
        Assert.Equal(3, restart.Files.Count);
    }

    /// <summary>読めないファイルは、どちら側かを問題として残す（別のアプリが開いている場合も同じ）。</summary>
    [Fact]
    public void Verify_ReportsWhichSideCouldNotBeRead()
    {
        WriteBoth("開いている.sav", [1], [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = PlanVerify();
        using (new FileStream(Path.Combine(_target, "開いている.sav"), FileMode.Open, FileAccess.Read, FileShare.None))
            _library.RunMirrorVerify(preview);

        var problem = Assert.Single(_library.GetMirrorVerifyProblems());
        Assert.Equal(MirrorVerifyProblem.TargetUnreadable, problem.Kind);
        Assert.False(string.IsNullOrEmpty(problem.Detail));
    }

    /// <summary>比べる前に変わった・消えたファイルは、壊れたのではないので問題にしない（照合していないことは記録に残す）。</summary>
    [Fact]
    public void Verify_DoesNotCallAChangedFileDamaged()
    {
        WriteBoth("変わる.sav", [1], [1]);
        WriteBoth("消える.sav", [2], [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = PlanVerify();
        File.WriteAllBytes(Path.Combine(_source, "変わる.sav"), [1, 2, 3]);
        File.Delete(Path.Combine(_target, "消える.sav"));

        var result = _library.RunMirrorVerify(preview);

        Assert.Equal((0, 2), (result.Problems, result.Changed));
        Assert.Empty(_library.GetMirrorVerifyProblems());
        Assert.Equal(BackupRun.Partial, Verification()!.State);
        Assert.Contains("照合中に変わった 2 件", Verification()!.Detail);
    }

    /// <summary>途中でドライブが外れたら、残りを全部「問題」にせずに止める。つなぎ直せば続きから。</summary>
    [Fact]
    public void Verify_StopsWhenTheDriveGoesAway()
    {
        WriteBoth("a.sav", [1], [1]);
        WriteBoth("b.sav", [2], [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var preview = PlanVerify();
        Directory.Move(_target, _target + "-外した");

        var result = _library.RunMirrorVerify(preview);

        Assert.Equal("バックアップ先のドライブが見つからなくなりました", result.Stopped);
        Assert.Empty(_library.GetMirrorVerifyProblems());
        Assert.True(Verification()!.IsPaused);

        Directory.Move(_target + "-外した", _target);
        var finished = _library.RunMirrorVerify(PlanVerify());
        Assert.Equal((2, 0), (finished.Checked, finished.Problems));
    }

    /// <summary>画面: 確認してから照合し、合わないものを一覧に出す。場所を開ける。「確認した」で外れる。状態の札も変わる。</summary>
    [Fact]
    public async Task Shell_VerifiesAfterConfirming_AndListsProblems()
    {
        WriteBoth(@"中\壊れた.sav", [1], [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([false, true]) };
        var opener = new Opener();
        var shell = TestShell.Flat(new ShellViewModel(_library, opener, dialogs));
        shell.Reload();
        shell.LoadBackups();
        var row = Assert.Single(shell.Mirrors);
        Assert.Equal("中身を照合…", row.VerifyMenuText);

        await shell.VerifyMirrorCommand.ExecuteAsync(row);
        Assert.Equal("中身の照合をやめました", shell.StatusText);
        Assert.Null(Verification()); // やめたら記録しない
        Assert.Contains(dialogs.LastDetails, d => d.Contains("照合する 1 件", StringComparison.Ordinal));

        await shell.VerifyMirrorCommand.ExecuteAsync(row);
        shell.LoadBackups();
        Assert.Contains("合わないファイルが 1 件", shell.StatusText);
        Assert.Null(shell.BackupProgress);
        var problem = Assert.Single(shell.MirrorProblems);
        Assert.Equal("中身が違う", problem.KindText);
        Assert.Equal(1, shell.Mirrors.Single().Problems);
        Assert.True(shell.BackupNeedsAttention);
        Assert.Equal("中身が合わないファイルが 1 件あります", shell.BackupStateTitle);

        shell.RevealMirrorProblemTargetCommand.Execute(problem);
        shell.RevealMirrorProblemSourceCommand.Execute(problem);
        Assert.Equal([Path.Combine(_target, @"中\壊れた.sav"), Path.Combine(_source, @"中\壊れた.sav")], opener.Revealed);

        await shell.DismissMirrorProblemCommand.ExecuteAsync(problem);
        shell.LoadBackups();
        Assert.Empty(shell.MirrorProblems);
        Assert.False(shell.HasMirrorProblems);
        Assert.Equal([1], File.ReadAllBytes(Path.Combine(_source, @"中\壊れた.sav"))); // どちらも変えない
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(_target, @"中\壊れた.sav")));
    }

    /// <summary>2026-11-10 ユーザー決定: 読めないものがあった実行を「できた」と記録しない。内訳も残す。</summary>
    [Fact]
    public void Run_RecordsPartial_WhenSomethingCouldNotBeRead()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        BackupRun? Run() => _library.GetMirrorRuns().GetValueOrDefault(_library.GetMirrorPairs().Single().Id);
        var preview = Plan();
        var unreadable = preview with { Plan = preview.Plan! with { Unreadable = ["読めないフォルダー"] } };

        _library.RunMirror(unreadable);
        Assert.Equal((BackupRun.Partial, "読めない 1 件"), (Run()?.State, Run()?.Detail));
        Assert.Contains("一部できませんでした: 読めない 1 件", ShellViewModel.DescribeRun(Run(), DateTime.UtcNow));

        _library.RecordMirrorChecked([unreadable]);
        Assert.Equal(BackupRun.Partial, Run()?.State);
        _library.RecordMirrorChecked([Plan()]);
        Assert.Equal(BackupRun.Done, Run()?.State);
        Assert.Null(Run()?.Detail);

        // 消せなかったものがあるときも内訳を残す
        using var temp = new MirrorTests(new FakeRecycleBin { Unavailable = "ごみ箱がありません" });
        Write(Path.Combine(temp._target, "要らない.sav"), [1]);
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));
        temp._library.RunMirror(temp.Plan());
        var run = temp._library.GetMirrorRuns().Values.Single();
        Assert.Equal((BackupRun.Partial, "できなかった 1 件"), (run.State, run.Detail));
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

        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Confirmed);
        Assert.Null(Run());

        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.Confirmed);
        Assert.Equal(BackupRun.Done, Run()?.State);

        _library.RemoveMirrorPair(_library.GetMirrorPairs().Single().Id);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        Assert.Null(Run());
        await shell.BackupEverythingCommand.ExecuteAsync(null);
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
