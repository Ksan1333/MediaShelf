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
    private readonly CatalogDatabase _database;
    private readonly OperationJournal _journal;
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
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _library = NewLibrary();
        _source = Directory.CreateDirectory(_temp.Combine("E", "架空のセーブ")).FullName;
        _target = Directory.CreateDirectory(_temp.Combine("D", "写し", "架空のセーブ")).FullName;
    }

    /// <summary>同じ DB・ジャーナルを使う別の LibraryService（1 ファイル写すたびに呼ぶ処理・空き容量を差し替える）。</summary>
    private LibraryService NewLibrary(Action<string>? afterFileCopied = null, IMoveEnvironment? environment = null) =>
        new(new CatalogStore(_database), _volumes, new DirectoryWalker(new ZipInspector()), _recycleBin, _journal)
        {
            AfterFileCopied = afterFileCopied,
            MoveEnvironment = environment ?? FileSystemMoveEnvironment.Instance,
        };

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

    /// <summary>バックアップ先の中身（ごみ箱フォルダーを除く）。</summary>
    private string[] Backup() =>
        [.. Tree(_target).Where(p => !p.StartsWith(BackupSync.TrashFolderName + "\\", StringComparison.OrdinalIgnoreCase))];

    private string TrashRoot => Path.Combine(_target, BackupSync.TrashFolderName);

    /// <summary>この回のごみ箱フォルダー（1 つだけのはず）。</summary>
    private string TrashRun() => Assert.Single(Directory.GetDirectories(TrashRoot));

    /// <summary>バックアップ先の中に残った途中のコピー。</summary>
    private string[] Partials() =>
        [.. Directory.EnumerateFileSystemEntries(_target, "*" + MoveExecutor.PartialSuffix, SearchOption.AllDirectories)];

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
    /// 2026-11-20 段階①: バックアップ元にないもの・置き換えた古い方は、Windows のごみ箱ではなく、バックアップ先の中の
    /// .mediashelf-trash\&lt;日時&gt;\&lt;元の相対パス&gt; へ移す（確認の画面は出ない。そこから元の場所へ戻せる）。ごみ箱フォルダーは比べない。
    /// </summary>
    [Fact]
    public void Run_MakesTheTargetExactlyTheSource_MovingExtrasAndOldVersionsToTheTrashFolder()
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
        Assert.Equal(Tree(_source), Backup());
        Assert.Empty(_recycleBin.Recycled); // Windows のごみ箱は使わない（上限を超えたときの確認の画面も出ない）
        var run = TrashRun();
        Assert.Equal(run, result.TrashFolder);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}_\d{6}$", Path.GetFileName(run));
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(run, @"中\要らない.sav"))); // 元の相対パスのまま
        Assert.Equal([9, 9], File.ReadAllBytes(Path.Combine(run, @"要らないフォルダー\x.sav")));
        Assert.Equal([0], File.ReadAllBytes(Path.Combine(run, "変わった.sav"))); // 置き換える前の古い方もごみ箱フォルダーへ
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_target, "変わった.sav")));
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_source, "変わった.sav"))); // バックアップ元はそのまま
        Assert.Equal(3 + 2 + 1, result.CopiedBytes); // 写した大きさ（置き換えた分も）

        // 2 度目は何もしない（写したファイルの更新日時がバックアップ元と同じ。ごみ箱フォルダーは比べない）
        var again = Plan().Plan!;
        Assert.True(again.IsInSync);
        Assert.Empty(again.Different);
        Assert.Empty(again.Extras);

        // ごみ箱フォルダーから元の場所へ戻せる
        File.Move(Path.Combine(run, @"中\要らない.sav"), Path.Combine(_target, @"中\要らない.sav"));
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(_target, @"中\要らない.sav")));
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
        Assert.False(Directory.Exists(TrashRoot)); // 何も移さなければ、ごみ箱フォルダーは作らない
        Assert.Null(result.TrashFolder);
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
        Assert.Equal(Tree(_source), Backup());
        // 違った方は写し、古い方は最後にごみ箱フォルダーへ（2026-11-20 から。前は Windows のごみ箱へ移してから写していた）
        Assert.Empty(_recycleBin.Recycled);
        Assert.Equal(Big(3), File.ReadAllBytes(Path.Combine(TrashRun(), "似ている.mp4")));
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

    /// <summary>
    /// 2026-11-20 段階①: ごみ箱フォルダーはバックアップ先の中なので、Windows のごみ箱がないドライブでも余りを移せる。
    /// 使用中で移せないものは消さずに残し、できなかったものとして数える（完全削除はしない）。
    /// </summary>
    [Fact]
    public void Run_MovesExtrasToTheTrashFolderWithoutTheRecycleBin_AndKeepsWhatIsInUse()
    {
        using var temp = new MirrorTests(new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がありません" });
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Write(Path.Combine(temp._target, "要らない.sav"), [2]);
        Write(Path.Combine(temp._target, "使用中.sav"), [3]);
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));

        MirrorResult result;
        using (new FileStream(Path.Combine(temp._target, "使用中.sav"), FileMode.Open, FileAccess.Read, FileShare.Read)) // 名前を変えられない
            result = temp._library.RunMirror(temp.Plan());

        Assert.Equal((1, 1, 1), (result.Copied, result.Recycled, result.Failed));
        Assert.Contains("ごみ箱フォルダーへ移せませんでした", result.Errors.Single());
        Assert.Equal([2], File.ReadAllBytes(Path.Combine(temp.TrashRun(), "要らない.sav")));
        Assert.True(File.Exists(Path.Combine(temp._target, "使用中.sav"))); // 移せなければ元の場所に残す
        Assert.Empty(temp._recycleBin.Recycled);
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
        Assert.Equal("完全バックアップ: 写した 1 件・置き換えた 0 件・ごみ箱フォルダーへ 1 件", shell.StatusText);
        Assert.Equal(Tree(_source), Backup());
        Assert.Contains(dialogs.LastDetails, d => d.Contains("ごみ箱フォルダーへ 1 件（1 B）", StringComparison.Ordinal)); // 件数と大きさ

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
        Assert.Equal((300_008L, true, 600_016L, 600_016L), (last.CheckedBytes, last.ChecksCopies, last.DoneWork, last.TotalWork)); // 照合の読み直しも数える
        Assert.Contains(collect.Reports, r => r.Current == "要らない.sav");
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.DoneBytes > 0 && r.DoneBytes < 300_008); // 1 つのファイルの途中も
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.Phase == "照合しています" && r.CheckedBytes > 0);
        Assert.Contains(collect.Reports, r => r.Current == "a.sav" && r.Phase?.StartsWith("書き込みを確定しています", StringComparison.Ordinal) == true);
        Assert.True(collect.Reports.Zip(collect.Reports.Skip(1)).All(p => p.First.DoneBytes <= p.Second.DoneBytes));
        Assert.True(collect.Reports.Zip(collect.Reports.Skip(1)).All(p => p.First.DoneWork <= p.Second.DoneWork));
        // 余りは最後に動く（写すものを先に済ませる）
        var order = collect.Reports.Select(r => r.Current).OfType<string>().Distinct().ToList();
        Assert.Equal("要らない.sav", order[^1]);
    }

    /// <summary>
    /// 2026-11-20 段階①: 写し終えたあとの書き込みの確定と照合の読み直しの間も、進み具合が届く（前は写し終えると止まって見えた。
    /// 500 GB のフォルダーなら照合だけで 1 時間以上）。大きなファイルは 1 MB ごとに照合した大きさが増える。
    /// </summary>
    [Fact]
    public void Run_ReportsProgressWhileFlushingAndVerifyingTheCopy()
    {
        const int size = 2_500_000; // 1 MB ごとに読むので、照合の途中の報告が 2 回以上ある
        Write(Path.Combine(_source, "大きい.sav"), Enumerable.Range(0, size).Select(i => (byte)i).ToArray());
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var collect = new Collect();

        var result = _library.RunMirror(Plan(), collect);

        Assert.Equal((1, 0), (result.Copied, result.Failed));
        var verifying = collect.Reports.Where(r => r.Phase == "照合しています").ToList();
        Assert.True(verifying.Select(r => r.CheckedBytes).Distinct().Count(b => b > 0 && b < size) >= 2, "照合の途中の報告");
        Assert.All(verifying, r => Assert.Equal(size, r.DoneBytes)); // 写し終えてから照合する
        Assert.All(verifying, r => Assert.Equal("大きい.sav", r.Current));
        Assert.Contains(collect.Reports, r => r.Phase == $"書き込みを確定しています（{MoveExecutor.FormatBytes(size)} / {MoveExecutor.FormatBytes(size)}）");
        var last = collect.Reports[^1];
        Assert.Equal((size * 2L, size * 2L), (last.DoneWork, last.TotalWork));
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
        Assert.Empty(Partials());
        Assert.True(File.Exists(Path.Combine(_source, "2.sav")));

        // もう一度行うと、残りだけを写して終わる
        var again = Plan().Plan!;
        Assert.Equal(["2.sav", "3.sav"], again.Copies.Select(c => c.Path));
        Assert.Equal((2, 0), (_library.RunMirror(Plan()).Copied, Plan().Plan!.Copies.Count));
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階①: 照合の途中で中止しても止まる（前は 1 つのファイルを読み終えるまで止まらなかった）。途中のコピーは残さない。
    /// 置き換えの途中で中止したときは、バックアップ先の古い方をそのまま残す（新しい方の照合が済むまで動かさない）。
    /// </summary>
    [Fact]
    public void Run_StopsWhileVerifying_KeepingTheOldVersionOfAReplacement()
    {
        Write(Path.Combine(_source, "変わった.sav"), new byte[3_000_000]);
        Write(Path.Combine(_target, "変わった.sav"), [7]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        using var cancel = new CancellationTokenSource();
        var collect = new Collect { OnReport = p => { if (p.Phase == "照合しています" && p.CheckedBytes > 0) cancel.Cancel(); } };

        var result = _library.RunMirror(Plan(), collect, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((0, 0), (result.Replaced, result.Failed));
        Assert.Equal([7], File.ReadAllBytes(Path.Combine(_target, "変わった.sav"))); // 古い方はそのまま
        Assert.Empty(Partials());
        Assert.False(Directory.Exists(TrashRoot));
        Assert.True(collect.Reports.Last(r => r.Phase == "照合しています").CheckedBytes < 3_000_000); // 読み終える前に止まった

        var again = _library.RunMirror(Plan());
        Assert.Equal((1, 0), (again.Replaced, again.Failed));
        Assert.Equal(Tree(_source), Backup());
        Assert.Equal([7], File.ReadAllBytes(Path.Combine(TrashRun(), "変わった.sav")));
    }

    /// <summary>
    /// 2026-11-20 段階①: 中身が違うものは「新しい方を一時の名前で写して照合 → 古い方をごみ箱フォルダーへ → 付け替える」。
    /// 写している間・照合している間は、バックアップ先に古い方が残っている（どちらの版もない時間を作らない）。
    /// </summary>
    [Fact]
    public void Run_ReplacesADifferentFileOnlyAfterTheNewCopyIsWritten()
    {
        Write(Path.Combine(_source, @"中\変わった.sav"), [5, 5, 5]);
        Write(Path.Combine(_target, @"中\変わった.sav"), [0]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var seen = new List<byte[]>();
        var library = NewLibrary(afterFileCopied: _ => seen.Add(File.ReadAllBytes(Path.Combine(_target, @"中\変わった.sav"))));

        var result = library.RunMirror(Plan());

        Assert.Equal((1, 0), (result.Replaced, result.Failed));
        Assert.Equal([0], Assert.Single(seen)); // 写し終えたときも、古い方がまだある
        Assert.Equal([5, 5, 5], File.ReadAllBytes(Path.Combine(_target, @"中\変わった.sav")));
        Assert.Equal([0], File.ReadAllBytes(Path.Combine(TrashRun(), @"中\変わった.sav")));
        Assert.Empty(Partials());
    }

    /// <summary>
    /// 2026-11-20 段階①: 余り（バックアップ元にないもの）は最後に動く。写している間は、まだバックアップ先の元の場所にある
    /// （途中で止めても、バックアップ先から先に消えるものがない。あとの段階で、余りの中の同じファイルを移して使い回すため）。
    /// </summary>
    [Fact]
    public void Run_MovesExtrasLast()
    {
        Write(Path.Combine(_source, "新しい.sav"), [1]);
        Write(Path.Combine(_target, "要らない.sav"), [2]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var stillThere = new List<bool>();
        var library = NewLibrary(afterFileCopied: _ => stillThere.Add(File.Exists(Path.Combine(_target, "要らない.sav"))));

        var result = library.RunMirror(Plan());

        Assert.Equal((1, 1, 0), (result.Copied, result.Recycled, result.Failed));
        Assert.True(Assert.Single(stillThere));
        Assert.False(File.Exists(Path.Combine(_target, "要らない.sav")));
        Assert.True(File.Exists(Path.Combine(TrashRun(), "要らない.sav")));
    }

    /// <summary>
    /// 2026-11-20 段階①: コピーの途中でアプリが落ちた（強制終了）ときに残る途中のコピーは、次に比べる前にジャーナルと照らして消す
    /// （前は残ったままで、次の実行で同じもののコピーが「前回の途中のコピーがあります」で毎回失敗した）。次の実行は最後まで通る。
    /// </summary>
    [Fact]
    public void Plan_CleansUpACopyLeftByACrash_AndTheNextRunFinishes()
    {
        Write(Path.Combine(_source, @"フォルダー\1.sav"), [1]);
        Write(Path.Combine(_source, @"フォルダー\2.sav"), [2]);
        Write(Path.Combine(_source, "a.sav"), [3]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var crashing = NewLibrary(afterFileCopied: _ => throw new InvalidOperationException("強制終了のまね"));

        Assert.Throws<InvalidOperationException>(() => crashing.RunMirror(Plan()));
        Assert.NotEmpty(Partials()); // 落ちると途中のコピーが残る
        Assert.Contains(_library.FindInterrupted(), o => o.CanCleanUp);

        var preview = Plan();
        Assert.Empty(Partials()); // 比べる前に片付けた
        Assert.Empty(preview.Plan!.Partials);
        Assert.DoesNotContain(_library.FindInterrupted(), o => o.CanCleanUp); // 「途中で止まった操作」からも外れる

        var result = _library.RunMirror(preview);
        Assert.Equal((3, 0), (result.Copied, result.Failed));
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階①: ジャーナルに残っていない途中のコピー（「途中で止まった操作」で「確認した」を押した・ジャーナルを消したなど）も、
    /// 比べたときに見つけ、確認の画面に出し、行う最初に消す（ファイルもフォルダーも）。
    /// </summary>
    [Fact]
    public void Run_RemovesLeftoverPartialCopiesTheJournalDoesNotKnow()
    {
        Write(Path.Combine(_source, "a.sav"), [1]);
        Write(Path.Combine(_source, @"フォルダー\b.sav"), [2]);
        Directory.CreateDirectory(Path.Combine(_target, "フォルダー"));
        Write(Path.Combine(_target, "a.sav" + MoveExecutor.PartialSuffix), [9]);
        Write(Path.Combine(_target, @"フォルダー\b.sav" + MoveExecutor.PartialSuffix), [9]);
        Write(Path.Combine(_target, @"消えた" + MoveExecutor.PartialSuffix + @"\x.sav"), [9]);
        Assert.Null(_library.AddMirrorPair(_source, _target));

        var plan = Plan().Plan!;
        Assert.Equal(["a.sav" + MoveExecutor.PartialSuffix, @"フォルダー\b.sav" + MoveExecutor.PartialSuffix, "消えた" + MoveExecutor.PartialSuffix],
            plan.Partials.Order(StringComparer.Ordinal));
        Assert.Empty(plan.Extras); // 途中のコピーは余りとして扱わない

        var result = _library.RunMirror(Plan());

        Assert.Equal((2, 0), (result.Copied, result.Failed));
        Assert.Empty(Partials());
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>2026-11-20 段階①: 比べている間は、読んだフォルダーの数とファイルの数（両側の合計）を渡す。</summary>
    [Fact]
    public void Plan_ReportsFoldersAndFilesWhileComparing()
    {
        Write(Path.Combine(_source, @"同じ\1.sav"), [1]);
        Backed(@"同じ\1.sav", @"同じ\1.sav");
        Write(Path.Combine(_source, @"新しい\中\2.sav"), [2]);
        Write(Path.Combine(_source, @"新しい\3.sav"), [3]);
        Write(Path.Combine(_target, @"要らない\4.sav"), [4]);
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var reports = new List<BackupScanProgress>();

        _library.PlanMirror(_library.GetMirrorPairs().Single(), default, new ScanCollect(reports));

        // 元: いちばん上・同じ・新しい・新しい\中、先: いちばん上・同じ・要らない
        Assert.Equal(new BackupScanProgress(7, 5), reports[^1]);
        Assert.True(reports.Zip(reports.Skip(1)).All(p => p.First.Folders < p.Second.Folders && p.First.Files <= p.Second.Files));
    }

    private sealed class ScanCollect(List<BackupScanProgress> reports) : IProgress<BackupScanProgress>
    {
        public void Report(BackupScanProgress value) => reports.Add(value);
    }

    /// <summary>
    /// 2026-11-20 段階②: 足りないフォルダーは、先にフォルダーを作ってから中のファイルを 1 件ずつ写して確定する。途中で中止しても、写し終えたものは照合して確定してから止まり、
    /// 次に比べると確定したものは「同じ」で、残りだけを写す（前はフォルダーを 1 つの一時の名前へ丸ごと写していたので、止めると全部写し直しだった）。
    /// </summary>
    [Fact]
    public void Run_CopiesAMissingFolderFileByFile_AndContinuesWhereItStopped()
    {
        Write(Path.Combine(_source, @"作品\1.sav"), [1]);
        Write(Path.Combine(_source, @"作品\2.sav"), [2, 2]);
        Write(Path.Combine(_source, @"作品\中\3.sav"), [3, 3, 3]);
        Directory.CreateDirectory(Path.Combine(_source, @"作品\空"));
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var plan = Plan().Plan!;
        Assert.Equal([("作品", true, 3)], plan.Copies.Select(c => (c.Path, c.IsDirectory, c.Files)));
        using var cancel = new CancellationTokenSource();
        var copiedFirst = new List<string>();
        var stopping = NewLibrary(afterFileCopied: partial =>
        {
            copiedFirst.Add(Path.GetRelativePath(_target, partial));
            if (copiedFirst.Count == 2)
                cancel.Cancel();
        });

        var result = stopping.RunMirror(Plan(), null, cancel.Token);

        Assert.True(result.Cancelled);
        Assert.Equal((2, 0, 3L), (result.Copied, result.Failed, result.CopiedBytes)); // 写し終えた 2 件は照合して確定してから止まる
        Assert.Equal([@"作品\1.sav" + MoveExecutor.PartialSuffix, @"作品\2.sav" + MoveExecutor.PartialSuffix], copiedFirst); // 1 件ずつ一時の名前で写す
        Assert.Empty(Partials());
        Assert.Equal([@"作品\", @"作品\1.sav:01", @"作品\2.sav:0202", @"作品\中\", @"作品\空\"], Backup()); // フォルダーは先に作る

        var again = Plan().Plan!;
        Assert.Equal([(@"作品\中\3.sav", false)], again.Copies.Select(c => (c.Path, c.IsDirectory)));
        Assert.Equal(2, again.SameFiles); // 確定したものは「同じ」
        var copiedAgain = new List<string>();
        var rest = NewLibrary(afterFileCopied: partial => copiedAgain.Add(Path.GetRelativePath(_target, partial))).RunMirror(Plan());

        Assert.Equal((1, 0, false), (rest.Copied, rest.Failed, rest.Cancelled));
        Assert.Equal([@"作品\中\3.sav" + MoveExecutor.PartialSuffix], copiedAgain); // 写し終えたものは写し直さない
        Assert.Equal(Tree(_source), Tree(_target));
    }

    /// <summary>
    /// 2026-11-20 段階②: 足りないフォルダーの中も、比べるときと同じものだけを写す（システムのファイル・フォルダーと、途中のコピーの名前のものは写さない）。
    /// 前はフォルダーを丸ごと写していたので、属性の付かない写しが、次に比べたとき「バックアップ元にないもの」になっていた。
    /// </summary>
    [Fact]
    public void Run_CopiesOnlyWhatThePlanCounts_InsideAMissingFolder()
    {
        Write(Path.Combine(_source, @"作品\1.sav"), [1]);
        var ini = Path.Combine(_source, @"作品\desktop.ini");
        Write(ini, [9]);
        File.SetAttributes(ini, FileAttributes.Hidden | FileAttributes.System);
        Write(Path.Combine(_source, @"作品\古い.sav" + MoveExecutor.PartialSuffix), [8]);
        var system = Directory.CreateDirectory(Path.Combine(_source, @"作品\システム"));
        Write(Path.Combine(system.FullName, "x.sav"), [7]);
        system.Attributes |= FileAttributes.System;
        Assert.Null(_library.AddMirrorPair(_source, _target));
        var copy = Assert.Single(Plan().Plan!.Copies);
        Assert.Equal(("作品", 1, 1L), (copy.Path, copy.Files, copy.Bytes));

        var result = _library.RunMirror(Plan());

        Assert.Equal((1, 0, 1L), (result.Copied, result.Failed, result.CopiedBytes));
        Assert.Equal([@"作品\", @"作品\1.sav:01"], Backup());
        Assert.True(Plan().Plan!.IsInSync);
    }

    /// <summary>
    /// 2026-11-20 段階②: 1 ファイルずつのコピーは、まとめた分ごとに書き込みを確定して照合する。強制終了しても、前にまとめた分は確定したまま残り、
    /// いまの分の途中のコピーはジャーナルと照らして片付けられる。
    /// </summary>
    [Fact]
    public void CopyFiles_KeepsTheBatchesDoneBeforeACrash()
    {
        var from = Directory.CreateDirectory(_temp.Combine("元")).FullName;
        var to = _temp.Combine("先");
        var names = new[] { "1.sav", "2.sav", "3.sav", "4.sav", "5.sav" };
        foreach (var (name, i) in names.Select((n, i) => (n, i)))
            Write(Path.Combine(from, name), [(byte)i, (byte)i]);
        var moves = names.Select(n => new PlannedMove(Path.Combine(from, n), Path.Combine(to, "中", n))).ToList();
        var copied = 0;
        var executor = new MoveExecutor(_journal)
        {
            BatchFiles = 2,
            AfterFileCopied = _ =>
            {
                if (++copied == 5)
                    throw new InvalidOperationException("強制終了のまね");
            },
        };

        Assert.Throws<InvalidOperationException>(() => executor.CopyFiles(moves));

        Assert.Equal(["1.sav", "2.sav", "3.sav", "4.sav", "5.sav" + MoveExecutor.PartialSuffix],
            Directory.GetFiles(Path.Combine(to, "中")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        var interrupted = Assert.Single(_library.FindInterrupted(), o => o.CanCleanUp);
        Assert.Equal([Path.Combine(to, "中", "5.sav" + MoveExecutor.PartialSuffix)], interrupted.Partials);
        Assert.Null(JournalRecovery.CleanUp(interrupted, _journal));
        Assert.Equal(4, Directory.GetFiles(Path.Combine(to, "中")).Length);
    }

    /// <summary>2026-11-20 段階②: 写せないファイル（使用中・先にもうある）は、その 1 件だけを失敗にして、ほかは写す。上書きはしない。</summary>
    [Fact]
    public void CopyFiles_FailsOnlyTheFilesItCannotCopy()
    {
        var from = Directory.CreateDirectory(_temp.Combine("元")).FullName;
        var to = Directory.CreateDirectory(_temp.Combine("先")).FullName;
        foreach (var name in new[] { "1.sav", "使用中.sav", "ある.sav", "4.sav" })
            Write(Path.Combine(from, name), [1, 2, 3]);
        Write(Path.Combine(to, "ある.sav"), [9]);
        var moves = new[] { "1.sav", "使用中.sav", "ある.sav", "4.sav" }.Select(n => new PlannedMove(Path.Combine(from, n), Path.Combine(to, n))).ToList();
        var reports = new List<FilesCopyProgress>();

        FilesCopyResult result;
        using (new FileStream(Path.Combine(from, "使用中.sav"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            result = new MoveExecutor(_journal).CopyFiles(moves, new InlineProgress<FilesCopyProgress>(reports.Add));

        Assert.False(result.Cancelled);
        Assert.Equal([true, false, false, true], result.Outcomes.Select(o => o.Copied));
        Assert.StartsWith("コピーできませんでした", result.Outcomes[1].Error);
        Assert.Contains("上書きしません", result.Outcomes[2].Error);
        Assert.Equal([9], File.ReadAllBytes(Path.Combine(to, "ある.sav")));
        Assert.Equal(System.Security.Cryptography.SHA256.HashData(new byte[] { 1, 2, 3 }), result.Outcomes[3].Sha256);
        Assert.Equal((4, 6L, 6L), (reports[^1].Done, reports[^1].Copied, reports[^1].Verified));
        Assert.Empty(Directory.GetFiles(to, "*" + MoveExecutor.PartialSuffix));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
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

        // 消せなかった（使用中でごみ箱フォルダーへ移せなかった）ものがあるときも内訳を残す
        using var temp = new MirrorTests();
        Write(Path.Combine(temp._target, "要らない.sav"), [1]);
        Write(Path.Combine(temp._source, "a.sav"), [1]);
        Assert.Null(temp._library.AddMirrorPair(temp._source, temp._target));
        using (new FileStream(Path.Combine(temp._target, "要らない.sav"), FileMode.Open, FileAccess.Read, FileShare.Read))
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

    /// <summary>
    /// 2026-11-20 段階①: バックアップ先の空きが写すものに足りなければ、行う前に、ごみ箱フォルダーの前の回の分を古い順に消すかを聞く。
    /// 消すのは足りない分に届くまで。やめれば何も消さず写さない。消さずに行うと、入りきらないものはできなかったものになる。
    /// </summary>
    [Fact]
    public async Task Shell_AsksToEmptyOldTrashWhenTheBackupDriveIsShortOfSpace()
    {
        Write(Path.Combine(_source, "新しい.sav"), new byte[1_000]);
        var oldest = Path.Combine(TrashRoot, "2026-01-01_000000");
        var newer = Path.Combine(TrashRoot, "2026-02-01_000000");
        Write(Path.Combine(oldest, @"古い\a.sav"), new byte[300]);
        Write(Path.Combine(newer, "b.sav"), new byte[300]);
        var margin = 16L << 20;
        var free = margin + 1_000 - 200; // 200 バイト足りない（いちばん古い回を消せば足りる）
        var library = NewLibrary(environment: new FakeSpace(() => free + (Directory.Exists(oldest) ? 0 : 300)));
        Assert.Null(library.AddMirrorPair(_source, _target));
        var dialogs = new Dialogs { ConfirmResults = new Queue<bool>([true, true, true]), ChooseResults = new Queue<int>([-1, 0, 1]) };
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), dialogs));
        shell.Reload();

        // やめると何も消さず、写さない
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.Equal("完全バックアップをやめました", shell.StatusText);
        Assert.Equal("バックアップ先の空きが足りません", dialogs.ChoiceHeading);
        Assert.Equal(["古い 1 回分（300 B）を消してから行う", "消さずに行う"], dialogs.ChoiceOptions);
        Assert.Contains("古い 1 回分（2026-01-01_000000・1 件・300 B）を完全に削除", dialogs.ChoiceMessage);
        Assert.Contains(dialogs.LastDetails, d => d.StartsWith("　× バックアップ先の空きが足りないかもしれません", StringComparison.Ordinal));
        Assert.True(Directory.Exists(oldest));
        Assert.False(File.Exists(Path.Combine(_target, "新しい.sav")));

        // 古いものを消してから行う: 足りない分に届くまで（いちばん古い回だけ）
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.False(Directory.Exists(oldest));
        Assert.True(File.Exists(Path.Combine(newer, "b.sav")));
        Assert.True(File.Exists(Path.Combine(_target, "新しい.sav")));
        Assert.StartsWith("完全バックアップ: 写した 1 件", shell.StatusText);

        // 消さずに行う: 何も消さず、入りきらないものはできなかったものになる
        Write(Path.Combine(_source, "次.sav"), new byte[1_000]);
        free = margin + 900 - 300;
        await shell.BackupEverythingCommand.ExecuteAsync(null);
        Assert.True(File.Exists(Path.Combine(newer, "b.sav")));
        Assert.False(File.Exists(Path.Combine(_target, "次.sav")));
        Assert.Contains("できなかった 1 件", shell.StatusText);
        Assert.Equal(3, dialogs.Chosen);
    }

    private sealed class FakeSpace(Func<long> free) : IMoveEnvironment
    {
        public bool SameVolume(string a, string b) => false;

        public long? FreeSpace(string path) => free();
    }

    private sealed class Dialogs(params string[] folders) : IDialogService
    {
        private readonly Queue<string> _folders = new(folders);

        /// <summary>Choose で選ぶ項目の番号（-1 はキャンセル）。</summary>
        public Queue<int> ChooseResults { get; init; } = new();

        public int Chosen { get; private set; }

        public string? ChoiceHeading { get; private set; }

        public IReadOnlyList<string> ChoiceOptions { get; private set; } = [];

        public string ChoiceMessage { get; private set; } = "";

        public string? Choose(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
        {
            Chosen++;
            ChoiceHeading = heading;
            ChoiceOptions = options;
            ChoiceMessage = message;
            return ChooseResults.TryDequeue(out var index) && index >= 0 ? options[index] : null;
        }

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
