using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Jobs;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 重複ファイル（v1.12.0。2026-11-10 ユーザー希望「重複ファイルがないか探して一覧に出す機能が欲しい」「その UI 上で削除することができるようにしたい」）。
/// 探すときはファイルを変えない。ごみ箱へ移す直前に残す方と読み比べ、組の全部・保管フォルダーのファイルは移さない。
/// </summary>
public sealed class DuplicateTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly FakeRecycleBin _recycleBin = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _root;
    private readonly OperationJournal _journal;

    public DuplicateTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var journal = _journal = new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl"));
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, _volumes, new DirectoryWalker(new ZipInspector()), _recycleBin, journal);
        _root = Directory.CreateDirectory(_temp.Combine("E", "架空の写真")).FullName;
    }

    public void Dispose() => _temp.Dispose();

    private static byte[] Bytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Write(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static DuplicateCandidate Candidate(string path) =>
        new(path, path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path).Ticks.ToString());

    // ---- 探す部品 ----

    /// <summary>大きさ・先頭と末尾が同じでも、途中が違えば別。小さいファイルも大きいファイルも中身で決める。</summary>
    [Fact]
    public void Finder_GroupsOnlyFilesWithTheSameContent()
    {
        var small = Bytes(1000, 1);
        var big = Bytes(400_000, 2);
        var middleChanged = (byte[])big.Clone();
        middleChanged[200_000] ^= 0xFF; // 先頭と末尾 64 KB は同じ
        var paths = new[]
        {
            Write(_temp.Combine("f", "a.jpg"), small),
            Write(_temp.Combine("f", "a のコピー.jpg"), small),
            Write(_temp.Combine("f", "同じ大きさ.jpg"), Bytes(1000, 3)),
            Write(_temp.Combine("f", "big.mp4"), big),
            Write(_temp.Combine("g", "big.mp4"), big),
            Write(_temp.Combine("g", "途中が違う.mp4"), middleChanged),
            Write(_temp.Combine("g", "ひとつだけ.mp4"), Bytes(5000, 4)),
            Write(_temp.Combine("g", "空.txt"), []),
            Write(_temp.Combine("g", "空2.txt"), []),
        };

        var result = DuplicateFinder.Find(paths.Select(Candidate).ToList(), new Dictionary<string, ContentHash>());

        Assert.False(result.Cancelled);
        Assert.Equal(2, result.Groups.Count);
        Assert.Equal(new[] { paths[3], paths[4] }.Order(StringComparer.Ordinal), result.Groups[0].Files.Select(f => f.FullPath).Order(StringComparer.Ordinal)); // 空く大きさの大きい順
        Assert.Equal(400_000, result.Groups[0].ReclaimableBytes);
        Assert.Equal(new[] { paths[0], paths[1] }.Order(StringComparer.Ordinal), result.Groups[1].Files.Select(f => f.FullPath).Order(StringComparer.Ordinal));
        Assert.Empty(result.Unreadable);
    }

    /// <summary>読んだ結果は覚えて、大きさと更新日時が同じ間は読み直さない（止めても続きから）。変わったら読み直す。</summary>
    [Fact]
    public void Finder_ReusesWhatItReadAndRereadsChangedFiles()
    {
        var a = Write(_temp.Combine("f", "a.jpg"), Bytes(300_000, 1));
        var b = Write(_temp.Combine("f", "b.jpg"), Bytes(300_000, 1));
        var known = new Dictionary<string, ContentHash>();
        var first = DuplicateFinder.Find([Candidate(a), Candidate(b)], known, hash => known[hash.Key] = hash);
        Assert.Single(first.Groups);
        Assert.All(known.Values, h => Assert.NotNull(h.Full));

        var reread = new List<string>();
        var second = DuplicateFinder.Find([Candidate(a), Candidate(b)], known, hash => reread.Add(hash.Key));
        Assert.Single(second.Groups);
        Assert.Empty(reread);

        // b を書き換えた（更新日時が変わる）: b だけ読み直し、もう重複ではない
        Write(b, Bytes(300_000, 9));
        File.SetLastWriteTimeUtc(b, File.GetLastWriteTimeUtc(b).AddMinutes(1));
        var third = DuplicateFinder.Find([Candidate(a), Candidate(b)], known, hash => reread.Add(hash.Key));
        Assert.Empty(third.Groups);
        Assert.Equal([b], reread.Distinct());
    }

    [Fact]
    public void Finder_StopsWhenCancelled()
    {
        var a = Write(_temp.Combine("f", "a.jpg"), Bytes(1000, 1));
        var b = Write(_temp.Combine("f", "b.jpg"), Bytes(1000, 1));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var result = DuplicateFinder.Find([Candidate(a), Candidate(b)], new Dictionary<string, ContentHash>(), cancellationToken: cancel.Token);
        Assert.True(result.Cancelled);
        Assert.Empty(result.Groups);
        Assert.True(File.Exists(a) && File.Exists(b));
    }

    // ---- ライブラリ ----

    /// <summary>写真 a.jpg が「スマホの写し」と「保管」にもある。同じ大きさの別の写真は組に入れない。</summary>
    private (string Photo, string Copy, string Kept, RootStatus Root) Library()
    {
        var photo = Bytes(200_000, 7);
        var paths = (
            Write(Path.Combine(_root, "カメラ", "a.jpg"), photo),
            Write(Path.Combine(_root, "スマホの写し", "a.jpg"), photo),
            Write(Path.Combine(_root, "保管", "a.jpg"), photo));
        Write(Path.Combine(_root, "カメラ", "b.jpg"), Bytes(200_000, 8));
        var added = _library.AddRoot(_root);
        Assert.Null(added.Error);
        _library.SetFolderSetting(new FolderSetting(added.Root!.Id, "保管", FolderHandling.Keep, null));
        var root = _library.GetRoots().Single();
        _library.ScanRoot(root);
        return (paths.Item1, paths.Item2, paths.Item3, root);
    }

    [Fact]
    public void Library_FindsTheGroupAndMarksKeptFiles_WithoutChangingFiles()
    {
        var (photo, copy, kept, _) = Library();
        var before = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList();

        var scan = _library.FindDuplicates([_root]);

        var set = Assert.Single(scan.Sets);
        Assert.Equal(new[] { copy, kept, photo }.Order(), set.Files.Select(f => f.FullPath).Order());
        Assert.True(set.Files.Single(f => f.FullPath == kept).IsKept);
        Assert.False(set.Files.Single(f => f.FullPath == copy).IsKept);
        Assert.Equal(@"スマホの写し\a.jpg", set.Files.Single(f => f.FullPath == copy).RelativePath);
        Assert.Equal(before, Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(f => (f, File.GetLastWriteTimeUtc(f))).ToList());
        Assert.Empty(_recycleBin.Recycled);
    }

    /// <summary>移す直前に残す方と読み比べ、同じならごみ箱へ。ライブラリからも除き、次に探すと組から消えている。</summary>
    [Fact]
    public void Recycle_MovesTheCopyAfterComparingAndForgetsIt()
    {
        var (photo, copy, _, _) = Library();
        var set = _library.FindDuplicates([_root]).Sets.Single();
        var copyFile = set.Files.Single(f => f.FullPath == copy);

        var result = _library.RecycleDuplicates([new DuplicateRemoval(copyFile, [set.Files.Single(f => f.FullPath == photo)])]);

        Assert.Equal([copy], result.Recycled.Select(f => f.FullPath));
        Assert.Empty(result.Failed);
        Assert.Null(result.DatabaseError);
        Assert.Equal([copy], _recycleBin.Recycled);
        Assert.True(File.Exists(photo));
        Assert.Single(result.RemovedWorkIds); // 1 枚の写真の作品は作品ごと除く
        Assert.DoesNotContain(_library.ListWorks(), w => w.SourcePath.StartsWith("スマホの写し", StringComparison.Ordinal));
        Assert.Equal(2, _library.FindDuplicates([_root]).Sets.Single().Files.Count);
    }

    /// <summary>組の全部・保管フォルダーのファイル・中身が変わったものは移さない。</summary>
    [Fact]
    public void Recycle_RefusesToLoseTheLastCopy_KeptFiles_AndChangedFiles()
    {
        var (photo, copy, kept, _) = Library();
        var set = _library.FindDuplicates([_root]).Sets.Single();
        DuplicateFile At(string path) => set.Files.Single(f => f.FullPath == path);

        // 同じ回に、互いを残す側にして両方を移そうとしても、どちらも移さない
        var both = _library.RecycleDuplicates([new DuplicateRemoval(At(photo), [At(copy)]), new DuplicateRemoval(At(copy), [At(photo)])]);
        Assert.Empty(both.Recycled);
        Assert.All(both.Failed, f => Assert.StartsWith("残すファイルがないので移しません", f.Reason));

        var keptResult = _library.RecycleDuplicates([new DuplicateRemoval(At(kept), [At(photo)])]);
        Assert.Equal("保管フォルダーのファイルは移しません", Assert.Single(keptResult.Failed).Reason);

        // 探したあとで残す方が書き換わった
        var changed = File.ReadAllBytes(photo);
        changed[100_000] ^= 0xFF;
        File.WriteAllBytes(photo, changed);
        var changedResult = _library.RecycleDuplicates([new DuplicateRemoval(At(copy), [At(photo)])]);
        Assert.StartsWith("残すファイルと中身が違っていました", Assert.Single(changedResult.Failed).Reason);

        Assert.Empty(_recycleBin.Recycled);
        Assert.True(File.Exists(photo) && File.Exists(copy) && File.Exists(kept));
    }

    /// <summary>
    /// 選んだフォルダーだけを探す（2026-11-10 ユーザー希望「任意のフォルダだけを選んで探すようにしてほしい」）。
    /// ライブラリに登録していないフォルダーでもよく、フォルダーをまたいだ重複も見つける。中のフォルダーを重ねて選んでも 2 回数えない。
    /// 選んでいないフォルダーの同じファイルは組に入れない。見つからないフォルダーは知らせる。
    /// </summary>
    [Fact]
    public void Library_SearchesOnlyTheChosenFolders_EvenOutsideTheLibrary()
    {
        var photo = Bytes(5000, 11);
        var a = Write(_temp.Combine("外", "スマホ", "IMG_1.jpg"), photo);
        var b = Write(_temp.Combine("外", "スマホ", "古い", "IMG_1.jpg"), photo);
        var c = Write(_temp.Combine("外2", "IMG_1 のコピー.jpg"), photo);
        Write(_temp.Combine("選ばない", "IMG_1.jpg"), photo);
        var missing = _temp.Combine("ない");

        var scan = _library.FindDuplicates([_temp.Combine("外"), _temp.Combine("外", "スマホ"), _temp.Combine("外2"), missing]);

        var set = Assert.Single(scan.Sets);
        Assert.Equal(new[] { a, b, c }.Order(), set.Files.Select(f => f.FullPath).Order());
        Assert.All(set.Files, f => Assert.False(f.IsKept));
        Assert.Equal(@"スマホ\古い\IMG_1.jpg", set.Files.Single(f => f.FullPath == b).RelativePath);
        Assert.Equal("外", set.Files.Single(f => f.FullPath == b).BaseName);
        Assert.Equal(3, scan.Files);
        Assert.Equal([missing], scan.MissingFolders);

        // ライブラリの外のファイルも、読み比べてからごみ箱へ
        var result = _library.RecycleDuplicates([new DuplicateRemoval(set.Files.Single(f => f.FullPath == c), [set.Files.Single(f => f.FullPath == a)])]);
        Assert.Equal([c], _recycleBin.Recycled);
        Assert.Empty(result.Failed);
        Assert.Empty(result.RemovedWorkIds);
    }

    // ---- 裏の作業の列（2026-12-19。docs/design/features/background-jobs.md） ----

    private ShellViewModel PageWithCopies(out string folder)
    {
        folder = _temp.Combine("外");
        Write(Path.Combine(folder, "a.jpg"), Bytes(300_000, 1));
        Write(Path.Combine(folder, "中", "b.jpg"), Bytes(300_000, 1));
        Write(Path.Combine(folder, "c.jpg"), Bytes(300_000, 2));
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs()) { FindSimilarImages = false };
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(folder);
        return shell;
    }

    [Fact]
    public async Task Page_FindsThroughTheQueue()
    {
        var shell = PageWithCopies(out _);
        await shell.FindDuplicatesCommand.ExecuteAsync(null);
        Assert.Equal("重複 1 組（2 件）", shell.DuplicateTitle);
        var job = Assert.Single(shell.Jobs.Queue.Jobs);
        Assert.Equal(("重複を探す", JobState.Done, JobPriority.Started), (job.Name, job.State, job.Priority));
        Assert.Contains(job.Resources, r => r.Key.StartsWith("disk:", StringComparison.Ordinal));
        Assert.False(shell.Running.HasItems);
    }

    /// <summary>休ませている間は読まず、パネルに理由を出す。中止すると待つのをやめる。</summary>
    [Fact]
    public async Task Page_RestsWithTheQueue_AndCancelsWhileResting()
    {
        var shell = PageWithCopies(out _);
        shell.Jobs.Queue.RestAll(TimeSpan.MaxValue);
        var finding = shell.FindDuplicatesCommand.ExecuteAsync(null);
        Assert.True(shell.IsFindingDuplicates);
        shell.Jobs.Update();
        Assert.Equal("すべて休んでいます", Assert.Single(shell.Running.Items).Detail);
        shell.CancelDuplicatesCommand.Execute(null);
        await finding.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(shell.IsFindingDuplicates);
        Assert.StartsWith("重複を探すのを中止しました", shell.StatusText);
        Assert.Empty(shell.DuplicateGroups);
    }

    /// <summary>走査は、すべて休んでいる間も待たない。読む間はディスクを借りて、終わったら返す。</summary>
    [Fact]
    public async Task Scan_DoesNotWaitForTheQueue()
    {
        Write(Path.Combine(_root, "a.jpg"), Bytes(2000, 1));
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.Jobs.Queue.RestAll(TimeSpan.MaxValue);
        _library.AddRoot(_root);
        var borrowed = new List<string>();
        var borrow = _library.ScanTurn!;
        _library.ScanTurn = path => { borrowed.Add(path); return borrow(path); };
        var summary = await Task.Run(() => _library.ScanRoot(_library.GetRoots().Single())).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, summary!.Works);
        Assert.Equal([_root], borrowed);
        shell.Jobs.Queue.ResumeAll();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        await shell.FindDuplicatesCommand.ExecuteAsync(null).WaitAsync(TimeSpan.FromSeconds(30)); // 返してあるので待たない
    }

    [Fact]
    public async Task ClosedHalfway_SearchesAgain_NextTime()
    {
        var folder = _temp.Combine("外");
        Write(Path.Combine(folder, "a.jpg"), Bytes(2000, 1));
        Write(Path.Combine(folder, "b.jpg"), Bytes(2000, 1));
        var now = DateTime.UtcNow;
        _library.Jobs.Save(new("途中", "duplicates", "重複を探す", JobPriority.Started, JobState.Running,
            System.Text.Json.JsonSerializer.Serialize(new { Folders = new[] { folder }, Excluded = Array.Empty<string>(), FindSimilar = false }), null, now, now));
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        await shell.ResumeJobsAsync();
        Assert.Equal("重複 1 組（2 件）", shell.DuplicateTitle);
        shell.StopPlaybackForExit(); // 裏で書き終わるのを待つ
        Assert.Equal(JobState.Done, Assert.Single(_library.Jobs.Load()).State);
    }

    /// <summary>画面: フォルダーを足すと探せる。同じフォルダーは 2 回足さない。フォルダーを変えると前の結果は消す。</summary>
    [Fact]
    public void Page_FoldersCanBeAddedAndRemoved_AndChangingThemClearsTheResult()
    {
        var folder = _temp.Combine("外");
        Write(Path.Combine(folder, "a.jpg"), Bytes(2000, 1));
        Write(Path.Combine(folder, "b.jpg"), Bytes(2000, 1));
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        Assert.False(shell.HasDuplicateFolders);
        Assert.Contains("フォルダーを足す", shell.DuplicateDetail);

        shell.AddDuplicateFolderPath(folder);
        shell.AddDuplicateFolderPath(folder + @"\");
        Assert.Equal([folder], shell.DuplicateFolders.Select(f => f.Path));
        Assert.True(shell.CanFindDuplicates);
        shell.FindDuplicates();
        Assert.Equal("重複 1 組（2 件）", shell.DuplicateTitle);

        shell.RemoveDuplicateFolderCommand.Execute(folder);
        Assert.Empty(shell.DuplicateFolders);
        Assert.False(shell.HasDuplicateResult);
        Assert.Empty(shell.DuplicateGroups);
        Assert.False(shell.CanFindDuplicates);
    }

    [Fact]
    public void Recycle_LeavesFilesWhenTheRecycleBinIsUnavailable()
    {
        var bin = new FakeRecycleBin { Unavailable = "このドライブにはごみ箱がありません" };
        var database = new CatalogDatabase(_temp.Combine("data2", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), bin,
            new OperationJournal(_temp.Combine("data2", "journal.jsonl")));
        var photo = Write(Path.Combine(_root, "a.jpg"), Bytes(1000, 1));
        var copy = Write(Path.Combine(_root, "b.jpg"), Bytes(1000, 1));
        library.AddRoot(_root);
        library.ScanRoot(library.GetRoots().Single());
        var set = library.FindDuplicates([_root]).Sets.Single();

        var result = library.RecycleDuplicates([new DuplicateRemoval(set.Files.Single(f => f.FullPath == copy), [set.Files.Single(f => f.FullPath == photo)])]);

        Assert.StartsWith("このドライブにはごみ箱がありません", Assert.Single(result.Failed).Reason);
        Assert.True(File.Exists(copy));
    }

    // ---- DB が使用中のとき（2026-11-22）----

    /// <summary>DB の書き込みを 1 秒だけ待つライブラリ（使用中のまま待ちきれない場合を試す）。</summary>
    private (LibraryService Library, string DatabasePath) BusyLibrary(string name)
    {
        var path = _temp.Combine(name, "library.db");
        var database = new CatalogDatabase(path) { BusyWaitSeconds = 1 };
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()), _recycleBin,
            new OperationJournal(_temp.Combine(name, "journal", "operations.jsonl")));
        return (library, path);
    }

    /// <summary>写真が「カメラ」と「スマホの写し」に 1 枚ずつ（どちらも 1 枚だけの作品）。</summary>
    private (string Photo, string Copy) TwoCopies(LibraryService library)
    {
        var photo = Write(Path.Combine(_root, "カメラ", "a.jpg"), Bytes(5000, 3));
        var copy = Write(Path.Combine(_root, "スマホの写し", "a.jpg"), Bytes(5000, 3));
        Assert.Null(library.AddRoot(_root).Error);
        library.ScanRoot(library.GetRoots().Single());
        return (photo, copy);
    }

    /// <summary>ほかの接続（AI のタグの保存などの代わり）で DB の書き込みを押さえる。Dispose で放す。</summary>
    private static Microsoft.Data.Sqlite.SqliteConnection HoldWriteLock(string databasePath)
    {
        var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
        }.ToString());
        connection.Open();
        using var begin = connection.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        begin.ExecuteNonQuery();
        return connection;
    }

    private static bool InCopyFolder(WorkSummary work) => work.SourcePath.StartsWith("スマホの写し", StringComparison.Ordinal);

    /// <summary>
    /// 2026-11-21 22:17〜22:46 の再現（AI のタグ付けと同時に重複をごみ箱へ移し、DB がずっと使用中だった）: ファイルはごみ箱へ移し、
    /// ライブラリから外せなかった分を覚えておく。DB が空いたら、覚えた分を外す（1 枚だけの作品は作品ごと）。
    /// </summary>
    [Fact]
    public void Recycle_WhileTheDatabaseIsBusy_RemembersTheFiles_AndRemovesThemFromTheLibraryLater()
    {
        var (library, databasePath) = BusyLibrary("busy");
        var (photo, copy) = TwoCopies(library);
        var set = library.FindDuplicates([_root]).Sets.Single();
        var removal = new DuplicateRemoval(set.Files.Single(f => f.FullPath == copy), [set.Files.Single(f => f.FullPath == photo)]);

        DuplicateRecycleResult result;
        using (HoldWriteLock(databasePath))
            result = library.RecycleDuplicates([removal]);

        Assert.Equal([copy], result.Recycled.Select(f => f.FullPath));
        Assert.False(File.Exists(copy));
        Assert.Equal("DB が使用中で、まだライブラリから外せていません（あとで自動で外します）", result.DatabaseError);
        Assert.Empty(result.RemovedWorkIds);
        Assert.Equal([copy], library.PendingRecycles());
        Assert.Contains(library.ListWorks(), InCopyFolder); // まだライブラリに残っている

        var later = library.ReconcileRecycledDuplicates();

        Assert.Null(later.DatabaseError);
        Assert.Equal((1, 1, 0), (later.Checked, later.Removed, later.Waiting));
        Assert.Single(later.RemovedWorkIds);
        Assert.Empty(library.PendingRecycles());
        Assert.False(File.Exists(_temp.Combine("busy", "journal", "pending-recycle.json")));
        Assert.DoesNotContain(library.ListWorks(), InCopyFolder);
        Assert.Contains(library.ListWorks(), w => w.SourcePath.StartsWith("カメラ", StringComparison.Ordinal));
        Assert.Equal(RecycleReconcileResult.None, library.ReconcileRecycledDuplicates()); // 覚えた分はもうない
    }

    /// <summary>DB が使用中のまま試し直しても、覚えたまま（ファイルが残っている作品は外さない）。移せなかったファイルは覚えない。</summary>
    [Fact]
    public void Reconcile_WhileTheDatabaseIsStillBusy_KeepsRemembering()
    {
        var (library, databasePath) = BusyLibrary("still-busy");
        var (photo, copy) = TwoCopies(library);
        var set = library.FindDuplicates([_root]).Sets.Single();
        var removal = new DuplicateRemoval(set.Files.Single(f => f.FullPath == copy), [set.Files.Single(f => f.FullPath == photo)]);

        using (HoldWriteLock(databasePath))
        {
            library.RecycleDuplicates([removal]);
            var retry = library.ReconcileRecycledDuplicates();
            Assert.NotNull(retry.DatabaseError);
            Assert.Equal(0, retry.Removed);
        }

        Assert.Equal([copy], library.PendingRecycles());
        Assert.Contains(library.ListWorks(), InCopyFolder);
        // 移す前に読み比べて違った（移さなかった）ファイルは、覚えから外れる
        var unmoved = library.RecycleDuplicates([new DuplicateRemoval(set.Files.Single(f => f.FullPath == photo), [])]);
        Assert.Single(unmoved.Failed);
        Assert.Equal([copy], library.PendingRecycles());
    }

    /// <summary>
    /// 前の版で DB に残った分（2026-11-21 の 155 件）: 操作の記録の「ごみ箱へ移した」から一度だけ探して外す。
    /// ごみ箱から戻したファイルは外さず、つながっていないドライブのファイルは覚えて次に回す。ほかの操作の記録は見ない。
    /// </summary>
    [Fact]
    public void Reconcile_FromTheJournal_RemovesFilesRecycledByAnOlderVersion_ButNotRestoredOnes()
    {
        var (photo, copy, _, _) = Library();
        var restored = Path.Combine(_root, "カメラ", "b.jpg");
        var offline = $@"{FreeDriveLetter()}:\架空の写真\c.jpg";
        void Done(string id, string operation, string path) =>
            _journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "done", [new PlannedMove(path, "")]));
        // 前の版: ごみ箱へ移したが、DB が使用中で更新できなかった（記録だけが残る）
        _journal.Append(new JournalEntry("1", DateTime.UtcNow, LibraryService.DuplicateRecycleOperation, "planned", [new PlannedMove(copy, "")]));
        Done("1", LibraryService.DuplicateRecycleOperation, copy);
        Done("2", LibraryService.DuplicateRecycleOperation, restored); // あとでごみ箱から戻した
        Done("3", LibraryService.DuplicateRecycleOperation, offline);
        Done("4", "recycle", photo); // ほかの操作（作品をごみ箱へ）。ファイルはあるが、見ない
        File.Delete(copy);
        var works = _library.ListWorks().Count;

        var result = _library.ReconcileRecycledDuplicates(fromJournal: true);

        Assert.Null(result.DatabaseError);
        Assert.Equal((3, 1, 1), (result.Checked, result.Removed, result.Waiting));
        Assert.Single(result.RemovedWorkIds);
        Assert.Equal(works - 1, _library.ListWorks().Count);
        Assert.DoesNotContain(_library.ListWorks(), InCopyFolder);
        Assert.True(File.Exists(photo) && File.Exists(restored));
        Assert.Equal([offline], _library.PendingRecycles()); // ドライブがつながってから外す

        var again = _library.ReconcileRecycledDuplicates();
        Assert.Equal((1, 0, 1), (again.Checked, again.Removed, again.Waiting));
        Assert.Equal([offline], _library.PendingRecycles());
    }

    /// <summary>使っていないドライブ文字（Z から探す）。</summary>
    private static char FreeDriveLetter() =>
        Enumerable.Range('G', 'Z' - 'G' + 1).Select(c => (char)c).Reverse().First(c => !Directory.Exists($@"{c}:\"));

    /// <summary>
    /// 画面: DB が使用中でライブラリから外せなかったら、状態の欄にそう出して、あとで試し直す。
    /// 空いてから試すと、作品の一覧からも除き、件数を出す（試し直しの待ちはやめる）。
    /// </summary>
    [Fact]
    public async Task Page_WhenTheDatabaseIsBusy_RecyclesNow_AndRemovesFromTheLibraryLater()
    {
        var (library, databasePath) = BusyLibrary("busy-page");
        var (_, copy) = TwoCopies(library);
        var shell = TestShell.Flat(new ShellViewModel(library, new Opener(), new Dialogs()));
        shell.Reload();
        TestShell.ShowAllMedia(shell); // 写真は「すべて」に出ないので出しておく
        Assert.Contains(shell.Works, r => InCopyFolder(r.Work));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        shell.DuplicateGroups.Single().Files.Single(f => f.File.FullPath == copy).IsChecked = true;

        using (HoldWriteLock(databasePath))
            await shell.RecycleDuplicatesCommand.ExecuteAsync(null);

        Assert.Equal([copy], _recycleBin.Recycled);
        Assert.Equal("ごみ箱へ移しました: 1 件（4.9 KB）。DB が使用中で、まだライブラリから外せていません（あとで自動で外します）", shell.StatusText);
        Assert.True(shell.IsRecycleRetryScheduled);
        Assert.Empty(shell.DuplicateGroups); // 組からは消す（ファイルはもうない）

        await shell.ReconcileRecycledDuplicatesAsync();

        Assert.Equal("前にごみ箱へ移した 1 件を、ライブラリからも外しました（DB が使用中で外せていなかった分）", shell.StatusText);
        Assert.False(shell.IsRecycleRetryScheduled);
        Assert.Empty(library.PendingRecycles());
        Assert.DoesNotContain(library.ListWorks(), InCopyFolder);
    }

    // ---- 画面 ----

    /// <summary>
    /// 組の最後の 1 件と保管のファイルはチェックできない。「このフォルダーの重複をすべて選ぶ」は、組のファイルが全部そのフォルダーにある組を選ばない。
    /// 「N 件をごみ箱へ移す…」は確認のあとで移し、組から消す。
    /// </summary>
    [Fact]
    public async Task Page_GuardsTheSelectionAndRecyclesAfterConfirming()
    {
        var (photo, copy, kept, _) = Library();
        // 「スマホの写し」の中だけにある 2 つの同じファイル（どちらを残すか決められない組）
        Write(Path.Combine(_root, "スマホの写し", "c.jpg"), Bytes(3000, 5));
        Write(Path.Combine(_root, "スマホの写し", "c のコピー.jpg"), Bytes(3000, 5));
        _library.ScanRoot(_library.GetRoots().Single());
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        Assert.True(shell.IsDuplicatesPage);

        Assert.False(shell.CanFindDuplicates); // フォルダーを足すまでは探せない
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        Assert.Equal("重複 2 組（5 件）", shell.DuplicateTitle);
        var group = shell.DuplicateGroups.Single(g => g.Files.Count == 3);
        DuplicateFileRow Row(string path) => group.Files.Single(f => f.File.FullPath == path);

        Assert.Equal("保管フォルダーのファイルはごみ箱へ移しません", Try(() => Row(kept).IsChecked = true, shell));
        Assert.False(Row(kept).IsChecked);
        Row(copy).IsChecked = true;
        Assert.True(Row(copy).IsChecked);

        // 2 件の組: 片方を選ぶと、もう片方は選べない
        var pair = shell.DuplicateGroups.Single(g => g.Set.Size == 3000);
        // 2026-11-24 ユーザー指摘「重複画面では両方のサムネイルを表示してほしい。また、サイズも出してほしい」: 画像の組はファイルごとのカード
        Assert.True(pair.UsesCards);
        Assert.True(pair.IsExact);
        Assert.All(pair.Files, f => Assert.NotEmpty(f.FileSizeText));
        pair.Files[0].IsChecked = true;
        Assert.Equal("組の全部は選べません。1 件は残してください", Try(() => pair.Files[1].IsChecked = true, shell));
        Assert.False(pair.Files[1].IsChecked);
        shell.ClearDuplicateSelectionCommand.Execute(null);
        Assert.False(shell.HasDuplicateSelection);

        await shell.SelectDuplicateFolderCommand.ExecuteAsync(Row(copy)); // 2026-11-20 段階③: 安全の確かめを通すので待つ
        Assert.True(Row(copy).IsChecked);
        Assert.Contains("1 件選びました", shell.StatusText);
        Assert.Contains("1 組は選んでいません", shell.StatusText);
        Assert.Equal("選んだ 1 件（195.3 KB）", shell.DuplicateSelectionText);

        await shell.RecycleDuplicatesCommand.ExecuteAsync(null);
        Assert.Equal("重複ファイルをごみ箱へ移す", dialogs.Heading);
        // 2026-11-20 重複画面の段階①: パスの一覧ではなく、フォルダーごとの件数と作品への影響（1 枚の写真の作品は作品ごと消える。手で付けた情報はない）
        Assert.Equal(["フォルダーごと（多い順）", $"　－ {Path.Combine(_root, "スマホの写し")}　1 件（195.3 KB）", "作品ごと消える作品: 1 作品"], dialogs.Details);
        Assert.Equal("ごみ箱へ移す", dialogs.ConfirmText);
        Assert.Equal([copy], _recycleBin.Recycled);
        Assert.StartsWith("ごみ箱へ移しました: 1 件", shell.StatusText);
        Assert.Equal(2, shell.DuplicateGroups.Single(g => g.Set.Size == 200_000).Files.Count);
        Assert.False(shell.HasDuplicateSelection);
    }

    /// <summary>
    /// <summary>
    /// 行のどこを押しても選ぶ・外す（2026-11-10 ユーザー希望「チェックボックスをタップしないと選択されない」）。
    /// 続けて押しても切り替えるだけで開かない。開くのは左のサムネイルを 1 回押したとき（同日「ダブルタップでファイル開くのは要らないかも。その代わりサムネクリックで開いて」）。
    /// 保管のファイルは押しても選ばれない。
    /// </summary>
    private void Page_PressingARowToggles_AndPressingTheThumbnailOpens()
    {
        var (_, copy, kept, _) = Library();
        var opener = new Opener();
        var shell = new ShellViewModel(_library, opener, new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        var group = shell.DuplicateGroups.Single(g => g.Files.Count == 3);
        DuplicateFileRow Row(string path) => group.Files.Single(f => f.File.FullPath == path);

        StaRunner.Run(() =>
        {
            var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
            SnapshotRenderer.Render(view, 1280, 1600);
            void Press(System.Windows.UIElement target, int clickCount)
            {
                var press = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
                {
                    RoutedEvent = System.Windows.Input.Mouse.MouseDownEvent, // 実際の押し方と同じく、MouseDown から各部品の MouseLeftButtonDown が起きる
                };
                typeof(System.Windows.Input.MouseButtonEventArgs).GetProperty("ClickCount")!.SetValue(press, clickCount);
                target.RaiseEvent(press);
            }
            System.Windows.Controls.TextBlock NameOf(DuplicateFileRow row) =>
                Descendants(view).OfType<System.Windows.Controls.TextBlock>().First(t => t.Text == row.Name && t.DataContext == row);

            Press(NameOf(Row(copy)), 1);
            Assert.True(Row(copy).IsChecked);
            Press(NameOf(Row(copy)), 2); // ダブルクリックの 2 回目も、切り替えるだけ
            Assert.False(Row(copy).IsChecked);
            Press(NameOf(Row(kept)), 1);
            Assert.False(Row(kept).IsChecked);
            Assert.Empty(opener.Opened);

            var cover = Descendants(view).OfType<System.Windows.Controls.Border>().First(b => b.Name == "CoverBox" && b.DataContext == group);
            Press(cover, 1);
            Assert.Equal([group.Cover!.File.FullPath], opener.Opened);
            return 0;
        });
    }

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject node)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            yield return child;
            foreach (var inner in Descendants(child))
                yield return inner;
        }
    }

    /// <summary>
    /// 進み具合（2026-11-10 ユーザー指摘「進捗率が分からないの不便」）: 手順の番号と割合を数字で出し、3 秒たってから残り時間の見込みを出す。
    /// 数える手順は全体の数が分からないので、見つけた数だけ。
    /// </summary>
    [Fact]
    public void Progress_ShowsTheStepThePercentAndTheTimeLeft()
    {
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        var t0 = new DateTime(2026, 11, 10, 12, 0, 0, DateTimeKind.Utc);

        shell.ShowDuplicateProgress(new DuplicateProgress("ファイルを数える", 1234, 0, 0, 0, @"E:\架空", 1), t0);
        Assert.Equal("手順 1 / 3　ファイルを数える", shell.DuplicateProgressText);
        Assert.Equal("1,234 件見つけました（数え終わるまで割合は出せません）", shell.DuplicateProgressDetail);
        Assert.True(shell.IsDuplicateProgressIndeterminate);

        shell.ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 100, 400, 25 << 20, 100L << 20, @"E:\架空\a.jpg", 2), t0);
        Assert.Equal("手順 2 / 3　先頭と末尾を読む　25%", shell.DuplicateProgressText);
        Assert.False(shell.IsDuplicateProgressIndeterminate);
        Assert.Equal(25, shell.DuplicateProgressPercent);
        Assert.Equal("100 / 400 件  ・  25.0 MB / 100.0 MB", shell.DuplicateProgressDetail);

        shell.ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 101, 400, 26 << 20, 100L << 20, "", 2), t0.AddSeconds(1));
        Assert.EndsWith("残り時間を計っています", shell.DuplicateProgressDetail);

        // 2 分で 25% → 50%: 残り 50% は約 4 分
        shell.ShowDuplicateProgress(new DuplicateProgress("先頭と末尾を読む", 200, 400, 50L << 20, 100L << 20, "", 2), t0.AddMinutes(2));
        Assert.Equal("手順 2 / 3　先頭と末尾を読む　50%", shell.DuplicateProgressText);
        Assert.EndsWith("残り 約 4 分", shell.DuplicateProgressDetail);

        // 次の手順は計り直す
        shell.ShowDuplicateProgress(new DuplicateProgress("全体を読む", 0, 10, 0, 1L << 30, "", 3), t0.AddMinutes(3));
        Assert.Equal("手順 3 / 3　全体を読む　0%", shell.DuplicateProgressText);
        Assert.DoesNotContain("残り", shell.DuplicateProgressDetail);

        Assert.Equal("1 分以内", ShellViewModel.FormatRemaining(TimeSpan.FromSeconds(40)));
        Assert.Equal("約 2 時間 5 分", ShellViewModel.FormatRemaining(TimeSpan.FromMinutes(125)));
    }

    private static string Try(Action action, ShellViewModel shell)
    {
        action();
        return shell.StatusText;
    }

    /// <summary>画面: 札（重複の色）、選んだカードの赤い枠、赤い「N 件をごみ箱へ移す…」、保管の札（黄色）。</summary>
    private void Page_DrawsTheCardsTheSelectionAndTheRecycleButton()
    {
        var path = _temp.Combine("duplicates.png");
        var pixels = StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1280, 2600, 1.0, Demo: true) { Page = "重複" });
            using var stream = File.OpenRead(path);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var data = new uint[converted.PixelWidth * converted.PixelHeight];
            converted.CopyPixels(data, converted.PixelWidth * 4, 0);
            return data;
        });
        int Count(int left, int right, int top, int bottom, Func<uint, bool> match) =>
            Enumerable.Range(top, bottom - top).Sum(y => Enumerable.Range(left, right - left).Count(x => match(pixels[y * 1280 + x] & 0xFFFFFF)));
        // 2026-12-23 ユーザー指定: ツールの中の画面は紫の札（上の段と、画面の中とで少しずつ違う紫）
        static bool Violet(uint c) => ((c >> 16) & 0xFF) is > 0x90 and < 0xD0 && ((c >> 8) & 0xFF) is > 0x60 and < 0xA0 && (c & 0xFF) > 0xE0;

        // 2026-11-24: 探すフォルダーの行の下に「似ている画像も探す」が入り、帯から下が 38 ピクセルほど下がった
        // 2026-11-27: 画面の中の種類のツリーをサイドバーへ移したので、中身が 236 ピクセル左へ（左の余白はほかの画面と同じ 32）。広くなって上の説明が折り返さず、帯から下が 22 ピクセルほど上がった
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、中身が 53 下がった
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        // 2026-12-17: 種類のツリーを画面の中の左へ移し、上の段が 2 段になった
        Assert.True(Count(542, 586, 213, 257, Violet) > 500, "重複の札が描かれていない");
        Assert.True(Count(742, 896, 366, 398, c => c == 0xFF453A) > 2000, "ごみ箱へ移すボタンが赤で描かれていない");
        Assert.True(Count(524, 1258, 410, 2590, c => c == 0xFF453A) > 1500, "選んだカードの赤い枠・札が描かれていない");
        Assert.True(Count(524, 1258, 410, 2590, c => c == 0xFFD60A) > 300, "保管の札が描かれていない");
    }

    // ---- 2026-11-20 重複画面の段階① ----

    /// <summary>元の中に本当の重複（a.jpg と a のコピー.jpg）があり、完全バックアップの先はその写し。先の中のフォルダーにも重複がある。</summary>
    private (string Source, string Target) MirrorPair()
    {
        var source = _temp.Combine("E", "元");
        var target = _temp.Combine("E", "控え", "元");
        var photo = Bytes(2000, 1);
        foreach (var folder in new[] { source, target })
        {
            Write(Path.Combine(folder, "a.jpg"), photo);
            Write(Path.Combine(folder, "a のコピー.jpg"), photo);
        }
        Write(Path.Combine(target, "中", "b.jpg"), Bytes(3000, 2));
        Write(Path.Combine(target, "中", "b のコピー.jpg"), Bytes(3000, 2));
        Assert.Null(_library.AddMirrorPair(source, target));
        return (source, target);
    }

    /// <summary>
    /// 完全バックアップの先は探さない。先は元と全部同じなのですべてが重複に出て、間違えて元を消すと、次のバックアップで先も消える。
    /// 先そのもの・先の中を選んでも探さず、先を中に含むフォルダー（ドライブ全体など）を選んでも先の下はたどらない。どちらも BackupTargets で知らせる。
    /// </summary>
    [Fact]
    public void Library_DoesNotSearchCompleteBackupTargets()
    {
        var (source, target) = MirrorPair();
        Assert.Equal([target], _library.MirrorTargetFolders());

        var direct = _library.FindDuplicates([target, Path.Combine(target, "中")]);
        Assert.Empty(direct.Sets);
        Assert.Equal(0, direct.Files);
        Assert.Equal([target, Path.Combine(target, "中")], direct.BackupTargets);

        var whole = _library.FindDuplicates([_temp.Combine("E")]);
        var set = Assert.Single(whole.Sets); // 元の中の本当の重複だけ（先の写しとの組は作らない）
        Assert.Equal(2, set.Files.Count);
        Assert.All(set.Files, f => Assert.StartsWith(source + @"\", f.FullPath));
        Assert.Equal([target], whole.BackupTargets);
    }

    /// <summary>
    /// 画面: 完全バックアップの先の中は、探すフォルダーに足さずに知らせる。前に足してあったフォルダーが先になっていたら、チップに印を付けて探さない
    /// （チップは消さない）。上のカードの説明に、探さなかった先の数を出す。
    /// </summary>
    [Fact]
    public async Task Page_RefusesCompleteBackupTargets_AndMarksAnOldChip()
    {
        var target = Directory.CreateDirectory(_temp.Combine("E", "控え", "元")).FullName;
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(target); // まだ完全バックアップの先ではない（前の設定から読んだフォルダーの代わり）
        var (source, _) = MirrorPair();
        await shell.LoadDuplicateBackupTargetsAsync(); // 重複の画面に入ったときと、フォルダーを足すときに読み直す

        var chip = Assert.Single(shell.DuplicateFolders);
        Assert.True(chip.IsBackupTarget);
        Assert.Contains("完全バックアップの先なので探しません", chip.ToolTip);

        shell.AddDuplicateFolderPath(Path.Combine(target, "中"));
        Assert.Equal("完全バックアップの先なので探しません。元のフォルダーで探してください", shell.StatusText);
        shell.AddDuplicateFolderPath(source);
        Assert.Equal([target, source], shell.DuplicateFolders.Select(f => f.Path));
        Assert.Equal([true, false], shell.DuplicateFolders.Select(f => f.IsBackupTarget));

        shell.FindDuplicates();
        Assert.Equal("重複 1 組（2 件）", shell.DuplicateTitle);
        Assert.Contains("完全バックアップの先 1 か所は探していません", shell.DuplicateDetail);
    }

    /// <summary>作品への影響の数え方: 作品のファイルが全部移るなら作品ごと消え、一部なら作品は残ってファイルが外れる。どの作品にもないファイルは別に数える。</summary>
    [Fact]
    public void RemovalEffect_CountsFilesLeavingWorks_AndWorksRemovedEntirely()
    {
        var partly = new LinkedWork("w1", "三つのうち二つ", 3, ManualWorkInfo.None);
        var wholly = new LinkedWork("w2", "全部", 2, ManualWorkInfo.Tags | ManualWorkInfo.Progress);
        var links = new DuplicateWorkLinks(new Dictionary<string, IReadOnlyList<LinkedWork>>(StringComparer.OrdinalIgnoreCase)
        {
            [@"E:\x\1.jpg"] = [partly],
            [@"E:\x\2.jpg"] = [partly],
            [@"E:\y\1.jpg"] = [wholly],
            [@"E:\y\2.jpg"] = [wholly],
        });

        var effect = DuplicateRemovalEffect.Of([@"E:\x\1.jpg", @"e:\X\2.JPG", @"E:\y\1.jpg", @"E:\y\2.jpg", @"E:\外\3.jpg"], links);

        Assert.Equal(2, effect.FilesLeavingWorks);
        Assert.Equal(1, effect.WorksLosingFiles);
        Assert.Equal([wholly], effect.RemovedWorks);
        Assert.Equal(1, effect.FilesOutsideWorks);
        Assert.True(effect.RemovesManualInfo);
        Assert.False(DuplicateRemovalEffect.Of([@"E:\y\1.jpg"], links).RemovesManualInfo); // 1 つだけなら作品は残る
    }

    /// <summary>
    /// 手で付けた情報の見分け。手で付けたタグ・続きから・しおり・お気に入り・手で直した題名は数え、自動タグ（統合で別名になったものも）と
    /// AI が付けたタグは数えない（走査や AI の分析でもう一度付く）。ファイルとのつながりはまとめて 1 回で読み、ライブラリの外のファイルはつながりなし。
    /// </summary>
    [Fact]
    public void WorkLinks_TellManualInfoFromAutomaticTags()
    {
        string[] names = ["手のタグ", "自動", "統合した自動", "AI", "続き", "しおり", "お気に入り", "題名", "なし"];
        var paths = names.Select((name, i) => Write(Path.Combine(_root, name, name + ".jpg"), Bytes(1000 + i, i))).ToList();
        var outside = Write(_temp.Combine("E", "外", "x.jpg"), Bytes(10, 1));
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
        var works = _library.ListWorks().ToDictionary(w => Path.GetFileNameWithoutExtension(w.SourcePath));
        string Id(string name) => works[name].Id;
        _store.SetWorkTags(Id("手のタグ"), ["架空のタグ", "統合先"]);
        _store.ApplyAutoTags(new Dictionary<string, IReadOnlyList<string>> { [Id("自動")] = ["自動のタグ"], [Id("統合した自動")] = ["前の名前"] });
        var tags = _store.GetTagInfos(withCounts: false);
        _store.MergeTag(tags.Single(t => t.Name == "前の名前").Id, tags.Single(t => t.Name == "統合先").Id); // 自動タグの名前が統合先の別名になる
        _store.ApplyAiTags(new Dictionary<string, IReadOnlyList<(string Name, double Score)>> { [Id("AI")] = [("架空の AI のタグ", 0.9)] });
        _store.SaveProgress(Id("続き"), 3, null);
        _store.SetBookmark(Id("しおり"), 2, true);
        _store.SetFavorite([Id("お気に入り")], true);
        _store.SetTitleManually(Id("題名"), "直した題名");

        var links = _library.ReadDuplicateWorkLinks([.. paths, outside]);

        ManualWorkInfo Manual(string name) => Assert.Single(links.WorksOf[paths[Array.IndexOf(names, name)]]).Manual;
        Assert.Equal(ManualWorkInfo.Tags, Manual("手のタグ"));
        Assert.Equal(ManualWorkInfo.None, Manual("自動"));
        Assert.Equal(ManualWorkInfo.None, Manual("統合した自動"));
        Assert.Equal(ManualWorkInfo.None, Manual("AI"));
        Assert.Equal(ManualWorkInfo.Progress, Manual("続き"));
        Assert.Equal(ManualWorkInfo.Bookmarks, Manual("しおり"));
        Assert.Equal(ManualWorkInfo.Favorite, Manual("お気に入り"));
        Assert.Equal(ManualWorkInfo.EditedFields, Manual("題名"));
        Assert.Equal(ManualWorkInfo.None, Manual("なし"));
        Assert.All(links.WorksOf.Values, linked => Assert.Equal(1, Assert.Single(linked).FileCount));
        Assert.False(links.WorksOf.ContainsKey(outside));
    }

    /// <summary>
    /// ごみ箱へ移す確認には、フォルダーごとの件数と大きさ（多い順）・作品から外れるファイル・作品ごと消える作品（手で付けた情報のある作品は名前と
    /// 消える情報）・作品に入っていないファイルを出す。手で付けた情報のある作品が作品ごと消えるときは、ボタンを「作品ごとごみ箱へ移す」にする。
    /// </summary>
    [Fact]
    public async Task Page_ConfirmSummarizesFoldersAndWhatHappensToWorks()
    {
        var movie = Bytes(50_000, 3);
        var photo = Bytes(20_000, 7);
        var movieCopy = Write(Path.Combine(_root, "動画", "映画.mp4"), movie);
        Write(Path.Combine(_root, "動画", "映画.srt"), Bytes(100, 4)); // 字幕は同じ作品に入る（動画を移しても作品は残る）
        Write(Path.Combine(_root, "写し", "映画.mp4"), movie);
        Write(Path.Combine(_root, "カメラ", "a.jpg"), photo);
        var tagged = Write(Path.Combine(_root, "スマホの写し", "a.jpg"), photo);
        var autoTagged = Write(Path.Combine(_root, "スマホの写し", "a2.jpg"), photo);
        var outside = Write(_temp.Combine("E", "外", "a.jpg"), photo);
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
        var works = _library.ListWorks();
        string WorkOf(string relative) => works.Single(w => w.SourcePath == relative).Id;
        _store.SetWorkTags(WorkOf(@"スマホの写し\a.jpg"), ["架空のタグ"]);
        _store.SaveProgress(WorkOf(@"スマホの写し\a.jpg"), 3, null);
        _store.ApplyAutoTags(new Dictionary<string, IReadOnlyList<string>> { [WorkOf(@"スマホの写し\a2.jpg")] = ["スマホの写し"] });
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.AddDuplicateFolderPath(_temp.Combine("E", "外"));
        shell.FindDuplicates();
        string[] removing = [movieCopy, tagged, autoTagged, outside];
        foreach (var row in shell.DuplicateGroups.SelectMany(g => g.Files).Where(r => removing.Contains(r.File.FullPath)))
            row.IsChecked = true;

        await shell.RecycleDuplicatesCommand.ExecuteAsync(null);

        Assert.Equal(
        [
            "フォルダーごと（多い順）",
            $"　－ {Path.Combine(_root, "スマホの写し")}　2 件（39.1 KB）",
            $"　－ {Path.Combine(_root, "動画")}　1 件（48.8 KB）",
            $"　－ {_temp.Combine("E", "外")}　1 件（19.5 KB）",
            "作品から外れるファイル: 1 件（1 作品。作品は残ります）",
            "作品ごと消える作品: 2 作品",
            "　－ a（タグ・続きからが消えます）",
            "作品に入っていないファイル（ライブラリの外など）: 1 件",
        ], dialogs.Details);
        Assert.Equal("作品ごとごみ箱へ移す", dialogs.ConfirmText);
        Assert.Equal(removing.Order(), _recycleBin.Recycled.Order());
    }

    /// <summary>確認画面では、多いフォルダーから 15 か所までを出し、残りはまとめる。手で付けた情報のある作品の名前は 10 件まで。</summary>
    [Fact]
    public void ConfirmDetails_LimitTheFoldersAndTheWorkNames()
    {
        var removals = Enumerable.Range(1, 20).SelectMany(i => Enumerable.Range(0, i).Select(j =>
            new DuplicateRemoval(new DuplicateFile($@"E:\架空\{i:00}\{j}.jpg", "架空", $@"{i:00}\{j}.jpg", 1000, "0", false, DateTime.UnixEpoch), []))).ToList();
        var manual = Enumerable.Range(1, 12).Select(i => new LinkedWork($"w{i}", $"作品{i}", 1, ManualWorkInfo.Bookmarks | ManualWorkInfo.Favorite)).ToList();
        var effect = new DuplicateRemovalEffect(0, 0, manual, 0);

        var details = ShellViewModel.DuplicateConfirmDetails(removals, effect);

        Assert.Equal(@"　－ E:\架空\20　20 件（19.5 KB）", details[1]);
        Assert.Equal(@"　－ E:\架空\06　6 件（5.9 KB）", details[15]);
        Assert.Equal("　ほか 5 フォルダー 15 件", details[16]);
        Assert.Equal("作品ごと消える作品: 12 作品", details[17]);
        Assert.Equal("　－ 作品1（しおり・お気に入りが消えます）", details[18]);
        Assert.Equal("　ほか手で付けた情報のある作品 2 作品", details[^1]);
        Assert.Equal(1 + 15 + 1 + 1 + 10 + 1, details.Count);
    }

    /// <summary>ごみ箱へ移している途中で、右下のパネルの「中止」を押すとやめる。移し終えたものは組から外す。</summary>
    [Fact]
    public async Task Page_RecyclingCanBeCancelledFromTheActivityPanel()
    {
        var photo = Bytes(3000, 9);
        foreach (var i in Enumerable.Range(0, 4))
            Write(Path.Combine(_root, $"写し{i}", "a.jpg"), photo);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        foreach (var row in Assert.Single(shell.DuplicateGroups).Files.Skip(1))
            row.IsChecked = true;
        _recycleBin.BeforeMove = _ =>
            shell.Activities.Single(a => a.Text.StartsWith("重複ファイルをごみ箱へ移しています", StringComparison.Ordinal)).Cancel!.Execute(null);

        await shell.RecycleDuplicatesCommand.ExecuteAsync(null);

        Assert.Single(_recycleBin.Recycled); // 1 件目を移しているときに中止した
        Assert.Contains("途中でやめました", shell.StatusText);
        Assert.Equal(3, Assert.Single(shell.DuplicateGroups).Files.Count);
        Assert.Empty(shell.Activities);
        Assert.False(shell.IsRecyclingDuplicates);
    }

    /// <summary>列で待っている間に止めると、1 件も移さず、選んだまま残る。すべて休ませている間も、ほかの操作は待たせない。</summary>
    [Fact]
    public async Task Page_RecyclingWaitsInTheQueue_WithoutHoldingTheLibrary()
    {
        var photo = Bytes(3000, 9);
        foreach (var i in Enumerable.Range(0, 2))
            Write(Path.Combine(_root, $"写し{i}", "a.jpg"), photo);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        Assert.Single(shell.DuplicateGroups).Files[1].IsChecked = true;
        shell.Jobs.Queue.RestAll(TimeSpan.FromHours(1));

        var recycling = shell.RecycleDuplicatesCommand.ExecuteAsync(null);
        for (var i = 0; i < 500 && shell.Jobs.Queue.Jobs is not [{ State: JobState.Resting }]; i++)
            await Task.Delay(20);
        var job = Assert.Single(shell.Jobs.Queue.Jobs);
        Assert.Equal((JobState.Resting, "すべて休んでいます"), (job.State, job.Reason));
        await Task.Run(() => _library.ReconcileRecycledDuplicates()).WaitAsync(TimeSpan.FromSeconds(20)); // 鍵を使うほかの操作
        Assert.False(recycling.IsCompleted);

        shell.Jobs.Queue.Stop(job);
        await recycling.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Empty(_recycleBin.Recycled);
        Assert.Contains("ごみ箱へ移すのをやめました", shell.StatusText);
        Assert.True(Assert.Single(shell.DuplicateGroups).Files[1].IsChecked);
        Assert.Empty(shell.Activities);
        Assert.False(shell.IsRecyclingDuplicates);
    }

    /// <summary>重複のファイルは作成日時も持つ（段階②の「日時（作成）」で、コピーより先にあったほうを残すのに使う）。</summary>
    [Fact]
    public void Library_ReadsTheCreationTime()
    {
        var photo = Bytes(1500, 5);
        var older = Write(Path.Combine(_root, "a.jpg"), photo);
        var newer = Write(Path.Combine(_root, "a のコピー.jpg"), photo);
        File.SetCreationTimeUtc(older, new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        File.SetCreationTimeUtc(newer, new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(older, new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var files = Assert.Single(_library.FindDuplicates([_root]).Sets).Files;

        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), files.Single(f => f.FullPath == older).CreatedUtc);
        Assert.Equal(new DateTime(2024, 6, 7, 8, 9, 10, DateTimeKind.Utc), files.Single(f => f.FullPath == newer).CreatedUtc);
        Assert.Equal(new DateTime(2019, 1, 1, 0, 0, 0, DateTimeKind.Utc), files.Single(f => f.FullPath == older).ModifiedUtc);
    }

    // ---- 自動で選ぶ（2026-11-20 重複画面の操作改善の仕様書の段階②） ----

    private static readonly DateTime Old = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static DuplicateFile Dup(string path, DuplicatePlace place = DuplicatePlace.Organize, DateTime? modified = null, DateTime? created = null, bool kept = false) =>
        new(path, "架空", Path.GetFileName(path), 1000, (modified ?? Old).Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), kept, created ?? Old) { Place = place };

    /// <summary>
    /// 名前にコピーの印（「 (1)」「 - コピー」）がないものを残す。印を外した名前が組のほかのファイルの名前と同じときだけ印つきにするので、
    /// 「Track (1)」「Track (2)」だけの組では印にせず、日時の規則へ進む。印は重なっていても外す。「_数字」は印にしない。
    /// </summary>
    [Fact]
    public void Rules_KeepTheFileWithoutACopyMark()
    {
        DuplicateFile[] files = [Dup(@"E:\架空\IMG - コピー.jpg"), Dup(@"E:\架空\IMG (1).jpg"), Dup(@"E:\架空\IMG.jpg")];
        var choice = DuplicateRules.Decide(files, DuplicateRuleSet.All);
        Assert.True(choice.IsDecided);
        Assert.Equal(@"E:\架空\IMG.jpg", Assert.Single(choice.Keep).FullPath);
        Assert.Equal("名前", choice.Reason);

        DuplicateFile[] tracks = [Dup(@"E:\架空\Track (2).mp3", modified: Old), Dup(@"E:\架空\Track (1).mp3", modified: Old.AddDays(1))];
        Assert.All(tracks, t => Assert.False(DuplicateRules.HasCopyMark(t, tracks)));
        var trackChoice = DuplicateRules.Decide(tracks, DuplicateRuleSet.All);
        Assert.Equal(@"E:\架空\Track (2).mp3", Assert.Single(trackChoice.Keep).FullPath);
        Assert.Equal("日時（更新）", trackChoice.Reason);

        DuplicateFile[] stacked = [Dup(@"E:\架空\A.jpg"), Dup(@"E:\架空\a (1) - コピー (2).png")];
        Assert.True(DuplicateRules.HasCopyMark(stacked[1], stacked)); // 大文字・小文字と拡張子は問わない
        DuplicateFile[] camera = [Dup(@"E:\架空\IMG_0001.jpg"), Dup(@"E:\架空\IMG_0001_1.jpg")];
        Assert.False(DuplicateRules.HasCopyMark(camera[1], camera));
    }

    /// <summary>
    /// 日時は更新日時で比べ、同じなら作成日時で比べる（2 秒以内は同じ）。場所の種類・名前・日時が全部同じなら決まらない。
    /// 保管のファイルだけが候補に残ったら、ほかを選んで決まった組にする。日時の規則を外すと「規則で決まらない」。
    /// </summary>
    [Fact]
    public void Rules_CompareTheModifiedTimeThenTheCreatedTime()
    {
        var copy = Dup(@"E:\架空\写し\a.jpg", created: Old.AddYears(3)); // エクスプローラーでコピーした: 更新日時は同じで、作成日時がコピーした時刻
        var original = Dup(@"E:\架空\元\a.jpg", created: Old.AddYears(1));
        var choice = DuplicateRules.Decide([copy, original], DuplicateRuleSet.All);
        Assert.Equal(original, Assert.Single(choice.Keep));
        Assert.Equal("日時（作成）", choice.Reason);

        var oneSecond = DuplicateRules.Decide(
            [Dup(@"E:\架空\写し\a.jpg", modified: Old, created: Old.AddYears(3)), Dup(@"E:\架空\元\a.jpg", modified: Old.AddSeconds(1), created: Old.AddYears(1))],
            DuplicateRuleSet.All);
        Assert.Equal(@"E:\架空\元\a.jpg", Assert.Single(oneSecond.Keep).FullPath);
        Assert.Equal("日時（作成）", oneSecond.Reason);

        var same = DuplicateRules.Decide([Dup(@"E:\架空\1\a.jpg"), Dup(@"E:\架空\2\a.jpg")], DuplicateRuleSet.All);
        Assert.False(same.IsDecided);
        Assert.Equal(2, same.Keep.Count);
        Assert.Equal("同じ日時", same.Reason);

        var kept = DuplicateRules.Decide(
            [Dup(@"E:\架空\保管\a.jpg", kept: true, created: Old.AddYears(2)), Dup(@"E:\架空\保管2\a.jpg", kept: true), Dup(@"E:\架空\写し\a.jpg", DuplicatePlace.Outside)],
            DuplicateRuleSet.All);
        Assert.True(kept.IsDecided);
        Assert.Equal(2, kept.Keep.Count);
        Assert.Equal("保管", kept.Reason);

        var noDate = DuplicateRules.Decide([Dup(@"E:\架空\1\a.jpg", modified: Old), Dup(@"E:\架空\2\a.jpg", modified: Old.AddDays(1))], new DuplicateRuleSet(Date: false));
        Assert.False(noDate.IsDecided);
        Assert.Equal("規則で決まらない", noDate.Reason);
    }

    /// <summary>
    /// 画面の「自動で選ぶ」: ライブラリの外（ダウンロード）とライブラリにあればライブラリを、新着の整理（@tmp）と整理対象にあれば整理対象を残し、
    /// ほかを選ぶ。見出しに理由、残すファイルに「残す」の札を出し、残すファイルを組の一番上にする。行のツールチップに作成日時を出す。
    /// </summary>
    [Fact]
    public async Task Page_AutoSelectKeepsTheLibraryFile_AndTheOrganizedOne()
    {
        var photo = Bytes(4000, 21);
        var note = Bytes(4100, 22);
        var downloads = Write(_temp.Combine("E", "ダウンロード", "p.jpg"), photo);
        var library = Write(Path.Combine(_root, "カメラ", "p.jpg"), photo);
        var inbox = Write(Path.Combine(_root, "@tmp", "q.jpg"), note);
        var organized = Write(Path.Combine(_root, "整理", "q.jpg"), note);
        Assert.Null(_library.AddRoot(_root).Error);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.AddDuplicateFolderPath(_temp.Combine("E", "ダウンロード"));
        shell.FindDuplicates();

        await shell.AutoSelectDuplicatesAsync();

        var rows = shell.DuplicateGroups.SelectMany(g => g.Files).ToDictionary(r => r.File.FullPath);
        Assert.True(rows[downloads].IsChecked);
        Assert.False(rows[library].IsChecked);
        Assert.True(rows[inbox].IsChecked);
        Assert.False(rows[organized].IsChecked);
        Assert.All(shell.DuplicateGroups, g => Assert.EndsWith(" ・ 理由: ライブラリ（整理対象）", g.HeaderText));
        Assert.True(rows[library].ShowKeepBadge);
        Assert.False(rows[downloads].ShowKeepBadge);
        Assert.Same(rows[library], rows[library].Group.Files[0]);
        Assert.Same(rows[organized], rows[organized].Group.Files[0]);
        Assert.Equal("2 組で決まりました。2 件を選びました", shell.StatusText);
        Assert.StartsWith(library + "\n更新 ", rows[library].ToolTipText);
        Assert.Contains("　作成 ", rows[library].ToolTipText);
    }

    /// <summary>
    /// 手で選んだ組と「この組は全部残す」にした組は、自動で選ぶで上書きしない。「選択を外す」は全部の組を未定に戻す。
    /// </summary>
    [Fact]
    public async Task Page_AutoSelectLeavesGroupsDecidedByHand()
    {
        foreach (var (name, seed) in new[] { ("a", 31), ("b", 32), ("c", 33) })
        {
            var bytes = Bytes(3000 + seed, seed);
            Write(Path.Combine(_root, "写真", name + ".jpg"), bytes);
            Write(Path.Combine(_root, "写真", name + " (1).jpg"), bytes);
        }
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        DuplicateGroupRow Group(string name) => shell.DuplicateGroups.Single(g => g.Files.Any(f => f.Name == name + ".jpg"));
        DuplicateFileRow Row(string name) => shell.DuplicateGroups.SelectMany(g => g.Files).Single(f => f.Name == name);
        Row("a.jpg").IsChecked = true; // 名前の規則とは逆のほうを手で選んだ
        shell.KeepAllDuplicatesCommand.Execute(Row("b.jpg"));
        Assert.Equal(["すべて 3", "決まっていない 1", "決まった 2"], shell.DuplicateDecisionOptions.Select(o => o.Text));

        await shell.AutoSelectDuplicatesAsync();

        Assert.True(Row("a.jpg").IsChecked);
        Assert.False(Row("a (1).jpg").IsChecked);
        Assert.All(Group("b").Files, f => Assert.False(f.IsChecked));
        Assert.True(Row("c (1).jpg").IsChecked);
        Assert.EndsWith(" ・ 手で選んだ", Group("a").HeaderText); // 2026-11-21 まで「手で決めた」
        Assert.EndsWith(" ・ 全部残す", Group("b").HeaderText);
        Assert.EndsWith(" ・ 理由: 名前", Group("c").HeaderText);
        Assert.Equal("1 組で決まりました。1 件を選びました（手で決めた 2 組はそのまま）", shell.StatusText);

        shell.ClearDuplicateSelectionCommand.Execute(null);
        Assert.All(shell.DuplicateGroups, g => Assert.Equal(DuplicateDecision.Open, g.Decision));
        Assert.Equal(["すべて 3", "決まっていない 3", "決まった 0"], shell.DuplicateDecisionOptions.Select(o => o.Text));
    }

    /// <summary>
    /// 安全の確かめ: 消すと作品ごと消え、その作品に手で付けたタグがあるファイルは選ばない（理由「手で付けた情報」）。2 つの作品が同じ表紙を持つとき、
    /// 表紙を選ぶと作品の一部だけが外れるので選ばない（理由「作品の一部」）。同じ作品の中の「a.jpg」と「a (1).jpg」は、中身が作品の中に残るので選ぶ。
    /// </summary>
    [Fact]
    public async Task Page_AutoSelectDoesNotTakeManualInfoOrPartsOfWorks()
    {
        var photo = Bytes(2500, 51);
        Write(Path.Combine(_root, "写真", "IMG.jpg"), photo);
        var taggedCopy = Write(Path.Combine(_root, "写真", "IMG (1).jpg"), photo);
        var cover = Bytes(2600, 52);
        Write(Path.Combine(_root, "動画1", "x.mp4"), Bytes(5000, 53)); // 動画と同じ名前の絵は、動画の作品の表紙
        var olderCover = Write(Path.Combine(_root, "動画1", "x.jpg"), cover);
        Write(Path.Combine(_root, "動画2", "y.mp4"), Bytes(5100, 54));
        var newerCover = Write(Path.Combine(_root, "動画2", "y.jpg"), cover);
        File.SetLastWriteTimeUtc(olderCover, Old);
        File.SetLastWriteTimeUtc(newerCover, Old.AddDays(1));
        var art = Bytes(2700, 55);
        Write(Path.Combine(_root, "作者^架空", "作品", "本編", "01.mp3"), Bytes(6000, 56)); // 作者のフォルダーの中の音声作品は、中のファイルが全部 1 つの作品
        Write(Path.Combine(_root, "作者^架空", "作品", "a.jpg"), art);
        var inWork = Write(Path.Combine(_root, "作者^架空", "作品", "a (1).jpg"), art);
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
        var works = _library.ListWorks();
        _store.SetWorkTags(works.Single(w => w.SourcePath == @"写真\IMG (1).jpg").Id, ["架空のタグ"]);
        var links = _library.ReadDuplicateWorkLinks([newerCover, inWork]);
        Assert.Equal(2, Assert.Single(links.WorksOf[newerCover]).FileCount); // 作りの確かめ: 表紙は動画の作品の中
        Assert.Equal(3, Assert.Single(links.WorksOf[inWork]).FileCount);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();

        await shell.AutoSelectDuplicatesAsync();

        var rows = shell.DuplicateGroups.SelectMany(g => g.Files).ToDictionary(r => r.File.FullPath);
        Assert.Equal(6, rows.Count);
        Assert.Equal([inWork], rows.Values.Where(r => r.IsChecked).Select(r => r.File.FullPath));
        Assert.EndsWith(" ・ 決まっていない: 手で付けた情報", rows[taggedCopy].Group.HeaderText);
        Assert.EndsWith(" ・ 決まっていない: 作品の一部", rows[newerCover].Group.HeaderText);
        Assert.EndsWith(" ・ 理由: 名前", rows[inWork].Group.HeaderText);
        Assert.StartsWith("1 組で決まりました・2 組は決まっていません（", shell.StatusText);
        Assert.Contains("手で付けた情報 1", shell.StatusText);
        Assert.Contains("作品の一部 1", shell.StatusText);
        Assert.EndsWith("）。1 件を選びました", shell.StatusText);
    }

    /// <summary>
    /// 「決まっていない」の絞り込み: 決めた組はその場では消さずに薄く出し、絞り込みを選び直すと外す。「この組は全部残す」は決まった組にする。
    /// ページを送るときは、まだ見ていない組を飛ばさない（1 ページ目を全部決めてから「次へ」を押すと、前の 2 ページ目の組が出る）。
    /// </summary>
    [Fact]
    public void Page_UndecidedFilterDimsDecidedGroups_AndPagesDoNotSkipGroups()
    {
        foreach (var i in Enumerable.Range(0, 65))
        {
            var bytes = Bytes(1000 + i, 100 + i);
            Write(Path.Combine(_root, "元", $"{i:00}.jpg"), bytes);
            Write(Path.Combine(_root, "写し", $"{i:00}.jpg"), bytes);
        }
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();

        shell.SetDuplicateDecisionFilterCommand.Execute("決まっていない");
        var first = shell.DuplicateGroups[0];
        first.Files[1].IsChecked = true;
        Assert.True(first.IsDimmed);
        Assert.Same(first, shell.DuplicateGroups[0]);
        Assert.Equal(["すべて 65", "決まっていない 64", "決まった 1"], shell.DuplicateDecisionOptions.Select(o => o.Text));
        shell.SetDuplicateDecisionFilterCommand.Execute("決まっていない"); // 選び直すと外す
        Assert.DoesNotContain(first, shell.DuplicateGroups);
        Assert.Equal("1 / 3 ページ（64 組）", shell.DuplicatePageText);

        var pageOne = shell.DuplicateGroups.ToList();
        foreach (var group in pageOne)
            shell.KeepAllDuplicatesCommand.Execute(group.Files[0]);
        Assert.All(pageOne, g => Assert.True(g.IsDimmed));
        var stillShown = shell.DuplicateGroups.Count; // 薄くしただけで、まだ外さない
        Assert.Equal(30, stillShown);
        shell.NextDuplicatePageCommand.Execute(null);
        Assert.Equal("1 / 2 ページ（34 組）", shell.DuplicatePageText);
        Assert.All(shell.DuplicateGroups, g => Assert.DoesNotContain(g, pageOne));
        Assert.Equal(30, shell.DuplicateGroups.Count);

        shell.SetDuplicateDecisionFilterCommand.Execute("決まった");
        Assert.Equal("1 / 2 ページ（31 組）", shell.DuplicatePageText);
        Assert.All(shell.DuplicateGroups, g => Assert.False(g.IsDimmed));
    }

    /// <summary>自動で選ぶ規則の有効・無効は設定に覚え、次に開いたときも同じ。</summary>
    [Fact]
    public void Page_RemembersTheRulesThatWereTurnedOff()
    {
        var path = _temp.Combine("data", "settings.json");
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path));
        Assert.True(shell.DuplicateRuleLibrary && shell.DuplicateRuleCopyName && shell.DuplicateRuleDate);

        shell.DuplicateRuleCopyName = false;

        Assert.Equal(["copy-name"], new ViewSettingsStore(path).Load().DuplicateRulesOff);
        var again = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path));
        Assert.False(again.DuplicateRuleCopyName);
        Assert.True(again.DuplicateRuleLibrary && again.DuplicateRuleDate);
    }

    // ---- フォルダーで決める（2026-11-20 重複画面の操作改善の仕様書の段階③） ----

    /// <summary>規則 2: 残す側のフォルダーの中のファイルを、ライブラリの中のファイルより先に残す。規則 2 を外すとライブラリの規則で決まる。保管はいつも先。</summary>
    [Fact]
    public void Rules_KeepTheFileInAKeepSideFolder()
    {
        var keepSide = Dup(@"E:\整理済み\a.jpg", DuplicatePlace.Outside);
        var library = Dup(@"E:\架空\写真\a.jpg");
        static bool IsKeepSide(DuplicateFile f) => f.FullPath.StartsWith(@"E:\整理済み\", StringComparison.Ordinal);

        var choice = DuplicateRules.Decide([library, keepSide], DuplicateRuleSet.All, IsKeepSide);
        Assert.Equal(keepSide, Assert.Single(choice.Keep));
        Assert.Equal("残す側", choice.Reason);

        var off = DuplicateRules.Decide([library, keepSide], new DuplicateRuleSet(KeepSide: false), IsKeepSide);
        Assert.Equal(library, Assert.Single(off.Keep));
        Assert.Equal("ライブラリ（整理対象）", off.Reason);

        var kept = Dup(@"E:\架空\保管\a.jpg", kept: true);
        var withKept = DuplicateRules.Decide([library, keepSide, kept], DuplicateRuleSet.All, IsKeepSide);
        Assert.Equal(kept, Assert.Single(withKept.Keep));
        Assert.Equal("保管", withKept.Reason);
    }

    /// <summary>
    /// フォルダーの組の数え方: X\作品\Disc1 と Y\作品\Disc1 のように末尾の名前が同じ間は 1 つ上どうしにまとめ、探したフォルダーで止める。
    /// D:\Downloads\作品X\Disc1 と E:\Lib\作者^A\作品X\Disc1 は D:\Downloads と E:\Lib\作者^A に。片方がもう片方の中になるところでは止める。
    /// フォルダーが 1 つだけの組は「同じフォルダーの中」。2026-11-21 から、3 つのフォルダーにまたがる組は 3 つの組み合わせ「X ⇔ Y ⇔ Z」1 つに入る
    /// （全部の名前が同じ間だけ 1 つ上にする。1 つでも違えば、その場所のまま）。大きさの大きい順に並べる。
    /// 2 つ以上の組み合わせに出てくるフォルダーは「フォルダー」として、組み合わせの数と組の数を足す。
    /// </summary>
    [Fact]
    public void FolderPairs_GroupCopiedFoldersIntoOnePair()
    {
        string[] roots = [@"E:\架空\X", @"E:\架空\Y", @"E:\架空\Z", @"D:\Downloads", @"E:\Lib", @"E:\架空\P"];
        (IReadOnlyList<string> Files, long Size)[] groups =
        [
            ([@"E:\架空\X\作品\Disc1\01.mp3", @"E:\架空\Y\作品\Disc1\01.mp3"], 100),
            ([@"E:\架空\X\作品\Disc2\02.mp3", @"E:\架空\Y\作品\Disc2\02.mp3"], 200),
            ([@"E:\架空\X\作品\Disc1\03.mp3", @"E:\架空\Y\作品\Disc1\03.mp3", @"E:\架空\Z\作品\Disc1\03.mp3"], 50),
            ([@"D:\Downloads\作品X\Disc1\a.mp3", @"E:\Lib\作者^A\作品X\Disc1\a.mp3"], 1000),
            ([@"E:\架空\Z\a.jpg", @"E:\架空\Z\a (1).jpg"], 30),
            ([@"E:\架空\P\写真\b.jpg", @"E:\架空\P\写真\写真\b.jpg"], 10),
            ([@"E:\架空\X\作品\Disc1\05.mp3", @"E:\架空\Y\作品\Disc1\05.mp3", @"E:\架空\Z\別\05.mp3"], 5),
        ];

        var index = DuplicateFolderPairs.Of(groups, roots);

        Assert.Equal(
            [
                ((string[])[@"D:\Downloads", @"E:\Lib\作者^A"], 1, 1000L),
                ([@"E:\架空\X", @"E:\架空\Y"], 2, 300L),
                ([@"E:\架空\X", @"E:\架空\Y", @"E:\架空\Z"], 1, 50L),
                ([@"E:\架空\P\写真", @"E:\架空\P\写真\写真"], 1, 10L),
                ([@"E:\架空\X\作品\Disc1", @"E:\架空\Y\作品\Disc1", @"E:\架空\Z\別"], 1, 5L),
            ],
            index.Pairs.Select(p => (p.Sides.ToArray(), p.Groups, p.Size)));
        Assert.Equal(1, index.SameFolderGroups);
        Assert.Equal(30, index.SameFolderSize);
        var (xy, xyz) = (index.Pairs[1], index.Pairs[2]);
        Assert.Equal(xy.Key, index.KeysOf[0]);
        Assert.Equal(xyz.Key, index.KeysOf[2]); // 組はちょうど 1 つの組み合わせに入る
        Assert.Equal(DuplicateFolderPairs.SameFolderKey, index.KeysOf[4]);
        Assert.Same(xyz, index.PairOf(xyz.Key));
        Assert.Equal(1, DuplicateFolderPairs.SideOf(@"E:\架空\Y\作品\Disc1\03.mp3", xy));
        Assert.Equal(-1, DuplicateFolderPairs.SideOf(@"E:\架空\Z\作品\Disc1\03.mp3", xy));
        Assert.Equal(2, DuplicateFolderPairs.SideOf(@"E:\架空\Z\作品\Disc1\03.mp3", xyz));
        var nested = index.Pairs[3];
        Assert.Equal(0, DuplicateFolderPairs.SideOf(@"E:\架空\P\写真\b.jpg", nested));
        Assert.Equal(1, DuplicateFolderPairs.SideOf(@"E:\架空\P\写真\写真\b.jpg", nested)); // 両方の中なら深いほう
        Assert.Equal("作者^A", DuplicateFolderPairs.NameOf(@"E:\Lib\作者^A"));
        Assert.Equal(@"D:\", DuplicateFolderPairs.NameOf(@"D:\"));

        // X と Y は「X ⇔ Y」と「X ⇔ Y ⇔ Z」に出てくる（Z は 1 つだけなので出さない）
        Assert.Equal([(@"E:\架空\X", 2, 3, 350L), (@"E:\架空\Y", 2, 3, 350L)], index.Folders.Select(f => (f.Path, f.Pairs, f.Groups, f.Size)));
        Assert.Same(index.Folders[0], index.FolderOf(DuplicateFolderPairs.FolderKeyOf(@"E:\架空\X")));
        Assert.Null(index.FolderOf(DuplicateFolderPairs.FolderKeyOf(@"E:\架空\Z")));
    }

    /// <summary>
    /// 残す側のフォルダー: 探すフォルダーのチップで切り替え、その中で選んでいたファイルの選択を外す。自動で選ぶときは、残す側のファイルを
    /// ライブラリのファイルより先に残し、残す側のファイルは選ばない（残す側どうしの重複は決まっていない組）。1 件ずつ手でなら選べるが、
    /// 右クリックでまとめては選ばない。設定に覚え、チップを外すと印も消える。
    /// </summary>
    [Fact]
    public async Task Page_KeepSideFolderIsKept_AndNotSelectedInBulk()
    {
        var keepFolder = _temp.Combine("E", "整理済み");
        var p = Bytes(3100, 61);
        var q = Bytes(3200, 62);
        var keepP = Write(Path.Combine(keepFolder, "p.jpg"), p);
        var libraryP = Write(Path.Combine(_root, "写真", "p.jpg"), p);
        var keepQ = Write(Path.Combine(keepFolder, "q.jpg"), q);
        var keepQCopy = Write(Path.Combine(keepFolder, "q (1).jpg"), q);
        var libraryQ = Write(Path.Combine(_root, "写真", "q.jpg"), q);
        Assert.Null(_library.AddRoot(_root).Error);
        var settings = _temp.Combine("data", "settings.json");
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(settings));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.AddDuplicateFolderPath(keepFolder);
        shell.FindDuplicates();
        DuplicateFileRow Row(string file) => shell.DuplicateGroups.SelectMany(g => g.Files).Single(f => f.File.FullPath == file);
        Row(keepP).IsChecked = true;

        shell.ToggleDuplicateKeepFolderCommand.Execute(keepFolder);

        Assert.False(Row(keepP).IsChecked);
        Assert.Equal("「整理済み」を残す側にしました（この中で選んでいた 1 件の選択を外しました）", shell.StatusText);
        Assert.Equal(DuplicateDecision.Open, Row(keepP).Group.Decision);
        Assert.True(Row(keepP).IsKeepSide);
        Assert.True(Row(keepP).ShowKeepSideBadge);
        Assert.False(Row(libraryP).IsKeepSide);
        Assert.True(shell.DuplicateFolders.Single(c => c.Path == keepFolder).IsKeepSide);
        Assert.Equal([keepFolder], new ViewSettingsStore(settings).Load().DuplicateKeepFolders!);

        await shell.AutoSelectDuplicatesAsync();

        Assert.True(Row(libraryP).IsChecked);
        Assert.False(Row(keepP).IsChecked);
        Assert.EndsWith(" ・ 理由: 残す側", Row(keepP).Group.HeaderText);
        Assert.True(Row(keepP).ShowKeepSideBadge);
        Assert.False(Row(keepP).ShowKeepBadge); // 札は 1 つだけ（「残す側」が先）
        Assert.True(Row(libraryQ).IsChecked);
        Assert.False(Row(keepQCopy).IsChecked); // 残す側どうしの重複は、まとめては選ばない
        Assert.EndsWith(" ・ 決まっていない: 残す側", Row(keepQ).Group.HeaderText);

        await shell.SelectDuplicateFolderCommand.ExecuteAsync(Row(keepQ));
        Assert.Equal("残す側のフォルダーのファイルは、まとめては選びません（1 件ずつなら選べます）", shell.StatusText);
        Assert.False(Row(keepQCopy).IsChecked);
        Row(keepQCopy).IsChecked = true; // 1 件ずつなら選べる
        Assert.True(Row(keepQCopy).IsChecked);

        var again = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(settings));
        Assert.True(again.DuplicateFolders.Single(c => c.Path == keepFolder).IsKeepSide);
        again.RemoveDuplicateFolderCommand.Execute(keepFolder);
        Assert.Null(new ViewSettingsStore(settings).Load().DuplicateKeepFolders);
    }

    /// <summary>
    /// フォルダーの組: 左のツリーの「フォルダーの組」に、X\作品\Disc1 と Y\作品\Disc1 をまとめた「X ⇔ Y」を出す。選ぶとその組み合わせの組に絞り、
    /// 「『X』を残す」で Y の側を選ぶ。2026-11-21 から、Z にもある組は「X ⇔ Y」に出さず「X ⇔ Y ⇔ Z」に出し（ユーザー指摘「2025⇔2016なのに
    /// 2025と2016以外のフォルダのファイルもあるのいやだな」）、帯には側の数だけ「残す」を出す。「すべての種類」を選ぶと絞り込みを外す。
    /// 「同じフォルダーの中」は、組のファイルが全部同じフォルダーにある組。
    /// </summary>
    [Fact]
    public async Task Page_FolderPairsFilterTheGroups_AndKeepOneSide()
    {
        string In(string root, params string[] names) => _temp.Combine(["E", root, .. names]);
        var one = Bytes(4000, 71);
        var two = Bytes(4100, 72);
        var three = Bytes(4200, 73);
        var same = Bytes(4300, 74);
        foreach (var root in new[] { "X", "Y" })
        {
            Write(In(root, "作品", "Disc1", "01.mp3"), one);
            Write(In(root, "作品", "Disc2", "02.mp3"), two);
        }
        foreach (var root in new[] { "X", "Y", "Z" })
            Write(In(root, "作品", "Disc1", "03.mp3"), three);
        Write(In("Z", "a.jpg"), same);
        Write(In("Z", "a (1).jpg"), same);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        foreach (var root in new[] { "X", "Y", "Z" })
            shell.AddDuplicateFolderPath(In(root));
        shell.FindDuplicates();
        Assert.Equal(4, shell.DuplicateGroups.Count);

        var pairs = shell.DuplicateTree.Single(n => n.Header == "フォルダーの組");
        Assert.Equal(["同じフォルダーの中", "X ⇔ Y", "X ⇔ Y ⇔ Z"], pairs.Children.Select(n => n.Header));
        var (xy, xyz) = (pairs.Children[1], pairs.Children[2]);
        Assert.StartsWith("2 組・", xy.SubHeader);
        Assert.Contains(In("X"), xy.ToolTip!);

        shell.OpenSideNode(xy);

        Assert.Equal(2, shell.DuplicateGroups.Count);
        Assert.DoesNotContain(shell.DuplicateGroups.SelectMany(g => g.Files), f => f.File.FullPath.StartsWith(In("Z"), StringComparison.OrdinalIgnoreCase));
        Assert.True(xy.IsSelected);
        Assert.False(shell.DuplicateTree[0].IsSelected);
        Assert.True(shell.HasDuplicatePairSides);
        Assert.Equal(["『X』を残す", "『Y』を残す", "この 2 組を無視する"], shell.DuplicatePairActions.Select(a => a.Text)); // 無視は 2026-11-24

        await shell.DuplicatePairActionCommand.ExecuteAsync(shell.DuplicatePairActions[0].Parameter);

        var rows = shell.DuplicateGroups.SelectMany(g => g.Files).ToList();
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal(r.File.FullPath.StartsWith(In("Y"), StringComparison.OrdinalIgnoreCase), r.IsChecked));
        Assert.Equal("『Y』の 2 件を選びました", shell.StatusText);
        Assert.All(shell.DuplicateGroups, g => Assert.EndsWith(" ・ 理由: フォルダーの組", g.HeaderText));

        // 3 か所の組み合わせ: 側の数だけ「残す」。Z を残すと X と Y の両方を選ぶ
        shell.OpenSideNode(xyz);
        var spanning = Assert.Single(shell.DuplicateGroups);
        Assert.Equal(3, spanning.Files.Count);
        Assert.Equal(["『X』を残す", "『Y』を残す", "『Z』を残す", "この 1 組を無視する"], shell.DuplicatePairActions.Select(a => a.Text));
        Assert.StartsWith($"フォルダーの組: {In("X")} ⇔ {In("Y")} ⇔ {In("Z")}（1 組）", shell.DuplicatePairText);

        await shell.DuplicatePairActionCommand.ExecuteAsync(shell.DuplicatePairActions[2].Parameter);

        Assert.All(spanning.Files, f => Assert.Equal(!f.File.FullPath.StartsWith(In("Z"), StringComparison.OrdinalIgnoreCase), f.IsChecked));
        Assert.Equal("『Z』を残し、ほかの 2 か所の 2 件を選びました", shell.StatusText);
        Assert.EndsWith(" ・ 理由: フォルダーの組", spanning.HeaderText);

        shell.OpenSideNode(shell.DuplicateTree[0]); // 「すべての種類」
        Assert.Equal(4, shell.DuplicateGroups.Count);
        Assert.False(shell.HasDuplicatePairSides);
        Assert.False(xy.IsSelected);

        shell.OpenSideNode(pairs.Children[0]); // 「同じフォルダーの中」
        Assert.Equal(["a (1).jpg", "a.jpg"], Assert.Single(shell.DuplicateGroups).Files.Select(f => f.Name).Order());
        Assert.False(shell.HasDuplicatePairSides);
    }

    /// <summary>
    /// フォルダー（2026-11-21 ユーザー希望「2016というフォルダが色んな組にあってめんどい。まとめてやりたい」）: いくつもの組み合わせに出てくるフォルダーを
    /// 左のツリーの「フォルダー」に出し、選ぶとそのフォルダーが入る全部の組み合わせの組に絞る。「『整理』を残す」はほかの場所のファイルを、
    /// 「『写しA』の重複を選ぶ」はそのフォルダーのファイルを選ぶ（ほかの場所に 2 件以上残る組は決まっていない）。
    /// </summary>
    [Fact]
    public async Task Page_FolderView_DecidesAFolderAcrossCombinations()
    {
        string In(params string[] names) => _temp.Combine(["E", .. names]);
        (string Name, byte[] Bytes, string[] Folders)[] files =
        [
            ("p.jpg", Bytes(3000, 91), ["整理", "写しA"]),
            ("q.jpg", Bytes(3100, 92), ["整理", "写しB"]),
            ("r.jpg", Bytes(3200, 93), ["整理", "写しA", "写しB"]),
            ("s.jpg", Bytes(3300, 94), ["写しA", "写しB"]),
        ];
        foreach (var (name, bytes, folders) in files)
        {
            foreach (var folder in folders)
                Write(In(folder, name), bytes);
        }
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        foreach (var folder in new[] { "整理", "写しA", "写しB" })
            shell.AddDuplicateFolderPath(In(folder));
        shell.FindDuplicates();
        Assert.Equal(4, shell.DuplicateGroups.Count);
        DuplicateFileRow Row(string folder, string name) => shell.DuplicateGroups.SelectMany(g => g.Files).Single(f => f.File.FullPath == In(folder, name));

        var tree = shell.DuplicateTree.Single(n => n.Header == "フォルダー");
        Assert.Equal(["写しB", "写しA", "整理"], tree.Children.Select(n => n.Header)); // 大きい順
        var organized = tree.Children[2];
        Assert.StartsWith("3 組・", organized.SubHeader);
        Assert.EndsWith("・3 の組み合わせ", organized.SubHeader);

        shell.OpenSideNode(organized);

        Assert.Equal(3, shell.DuplicateGroups.Count); // 写しA と 写しB だけの組は出さない
        Assert.True(organized.IsSelected);
        Assert.Equal(In("整理"), shell.DuplicateCrumbText);
        Assert.StartsWith($"フォルダー: {In("整理")}（3 の組み合わせ・3 組）", shell.DuplicatePairText);
        Assert.Equal(["『整理』を残す", "『整理』の重複を選ぶ", "この 3 組を無視する"], shell.DuplicatePairActions.Select(a => a.Text)); // 無視は 2026-11-24

        await shell.DuplicatePairActionCommand.ExecuteAsync(ShellViewModel.DuplicateFolderKeepAction);

        Assert.All(shell.DuplicateGroups.SelectMany(g => g.Files),
            f => Assert.Equal(!f.File.FullPath.StartsWith(In("整理"), StringComparison.OrdinalIgnoreCase), f.IsChecked));
        Assert.Equal("『整理』を残し、ほかの場所の 4 件を選びました", shell.StatusText);
        Assert.All(shell.DuplicateGroups, g => Assert.EndsWith(" ・ 理由: フォルダーを残す", g.HeaderText));

        shell.ClearDuplicateSelectionCommand.Execute(null);
        shell.OpenSideNode(tree.Children[1]); // 写しA
        Assert.Equal(3, shell.DuplicateGroups.Count);

        await shell.DuplicatePairActionCommand.ExecuteAsync(ShellViewModel.DuplicateFolderPickAction);

        Assert.True(Row("写しA", "p.jpg").IsChecked);
        Assert.True(Row("写しA", "r.jpg").IsChecked);
        Assert.True(Row("写しA", "s.jpg").IsChecked);
        Assert.False(Row("整理", "p.jpg").IsChecked);
        Assert.False(Row("写しB", "s.jpg").IsChecked);
        Assert.Equal("『写しA』の重複を 3 件選びました（ほかの場所に残します）", shell.StatusText);
        Assert.EndsWith(" ・ 理由: フォルダーの重複を選ぶ", Row("写しA", "p.jpg").Group.HeaderText);
        Assert.EndsWith(" ・ 決まっていない: ほかの場所に 2 件以上ある", Row("写しA", "r.jpg").Group.HeaderText);
    }

    /// <summary>
    /// 右クリック「このフォルダーを残す（ほかの場所を選ぶ）」: このフォルダーにファイルがある全部の組で、ほかのフォルダーのファイルを選ぶ。
    /// このフォルダーにファイルのない組と、「この組は全部残す」にした組は変えない。
    /// </summary>
    [Fact]
    public async Task Page_KeepThisFolderSelectsTheOtherPlaces()
    {
        var a = Bytes(3300, 81);
        var b = Bytes(3400, 82);
        var c = Bytes(3500, 83);
        var d = Bytes(3600, 84);
        var keepA = Write(_temp.Combine("E", "残す", "a.jpg"), a);
        var otherA = Write(_temp.Combine("E", "写し", "a.jpg"), a);
        Write(_temp.Combine("E", "残す", "b.jpg"), b);
        var otherB = Write(_temp.Combine("E", "写し", "b.jpg"), b);
        var olderB = Write(_temp.Combine("E", "写し", "古い", "b.jpg"), b);
        var otherC = Write(_temp.Combine("E", "写し", "c.jpg"), c);
        Write(_temp.Combine("E", "写し", "古い", "c.jpg"), c);
        Write(_temp.Combine("E", "残す", "d.jpg"), d);
        var otherD = Write(_temp.Combine("E", "写し", "d.jpg"), d);
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_temp.Combine("E", "残す"));
        shell.AddDuplicateFolderPath(_temp.Combine("E", "写し"));
        shell.FindDuplicates();
        DuplicateFileRow Row(string file) => shell.DuplicateGroups.SelectMany(g => g.Files).Single(f => f.File.FullPath == file);
        shell.KeepAllDuplicatesCommand.Execute(Row(otherD));

        await shell.KeepDuplicateFolderCommand.ExecuteAsync(Row(keepA));

        Assert.False(Row(keepA).IsChecked);
        Assert.True(Row(otherA).IsChecked);
        Assert.True(Row(otherB).IsChecked);
        Assert.True(Row(olderB).IsChecked);
        Assert.All(Row(otherC).Group.Files, f => Assert.False(f.IsChecked)); // このフォルダーにない組
        Assert.All(Row(otherD).Group.Files, f => Assert.False(f.IsChecked)); // 全部残すにした組
        Assert.EndsWith(" ・ 理由: フォルダーを残す", Row(keepA).Group.HeaderText);
        Assert.EndsWith(" ・ 全部残す", Row(otherD).Group.HeaderText);
        Assert.Equal($"「{_temp.Combine("E", "残す")}」を残し、ほかの場所の 3 件を選びました（「全部残す」にした 1 組はそのまま）", shell.StatusText);
    }

    /// <summary>
    /// 2026-11-21 ユーザー指摘「〇を残すを選んでるのに手で決めたとかいう謎の理由で選択されない画像がある」: 先に残すほうのファイルを選んでいた組
    /// （右クリックの「このフォルダーの重複をすべて選ぶ」・行を押した）でも、「『X』を残す」は X のファイルを外してほかの側を選ぶ（前は飛ばしていた）。
    /// 見出しは操作の名前（「理由: フォルダーの重複を選ぶ」「理由: これだけ残す」）か「手で選んだ」にする。
    /// </summary>
    [Fact]
    public async Task Page_KeepSideOverridesEarlierSelections()
    {
        string In(params string[] names) => _temp.Combine(["E", .. names]);
        foreach (var (name, seed) in new[] { ("a.jpg", 101), ("b.jpg", 102), ("c.jpg", 103) })
        {
            var bytes = Bytes(3000 + seed, seed);
            Write(In("X", name), bytes);
            Write(In("Y", name), bytes);
        }
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs());
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(In("X"));
        shell.AddDuplicateFolderPath(In("Y"));
        shell.FindDuplicates();
        DuplicateFileRow Row(string folder, string name) => shell.DuplicateGroups.SelectMany(g => g.Files).Single(f => f.File.FullPath == In(folder, name));

        await shell.SelectDuplicateFolderCommand.ExecuteAsync(Row("X", "a.jpg"));
        Assert.Equal($"「{In("X")}」の重複を 3 件選びました", shell.StatusText);
        Assert.EndsWith(" ・ 理由: フォルダーの重複を選ぶ", Row("X", "a.jpg").Group.HeaderText);
        Row("X", "c.jpg").IsChecked = false;
        Row("X", "c.jpg").IsChecked = true; // 行を押して選び直した
        Assert.EndsWith(" ・ 手で選んだ", Row("X", "c.jpg").Group.HeaderText);

        shell.OpenSideNode(shell.DuplicateTree.Single(n => n.Header == "フォルダーの組").Children.Single(n => n.Header == "X ⇔ Y"));
        await shell.DuplicatePairActionCommand.ExecuteAsync(shell.DuplicatePairActions.Single(a => a.Text == "『X』を残す").Parameter);

        Assert.All(shell.DuplicateGroups.SelectMany(g => g.Files),
            f => Assert.Equal(f.File.FullPath.StartsWith(In("Y"), StringComparison.OrdinalIgnoreCase), f.IsChecked));
        Assert.Equal("『Y』の 3 件を選びました（残すほうで選んでいた 3 件は外しました）", shell.StatusText);
        Assert.All(shell.DuplicateGroups, g => Assert.EndsWith(" ・ 理由: フォルダーの組", g.HeaderText));

        // 右クリックの「このフォルダーの重複をすべて選ぶ」も、ほかの場所を全部選んでいた組で 1 件外して選ぶ
        await shell.SelectDuplicateFolderCommand.ExecuteAsync(Row("X", "a.jpg"));
        Assert.All(shell.DuplicateGroups.SelectMany(g => g.Files),
            f => Assert.Equal(f.File.FullPath.StartsWith(In("X"), StringComparison.OrdinalIgnoreCase), f.IsChecked));
        Assert.Equal($"「{In("X")}」の重複を 3 件選びました（残すほうで選んでいた 3 件は外しました）", shell.StatusText);

        shell.KeepOnlyDuplicateCommand.Execute(Row("Y", "b.jpg"));
        Assert.True(Row("X", "b.jpg").IsChecked);
        Assert.EndsWith(" ・ 理由: これだけ残す", Row("Y", "b.jpg").Group.HeaderText);
    }

    // ---- 除外するフォルダー・無視する組・移している間に選ぶ（2026-11-21 ユーザー希望） ----

    /// <summary>
    /// 「＋ フォルダーを足す…」はいくつも選べる。除外するフォルダーは探すフォルダーの中だけ足せ、その中は探さない。設定に覚え、探すフォルダーを外すと消える。
    /// </summary>
    [Fact]
    public async Task Page_ExcludedFoldersAreNotSearched()
    {
        var (photo, copy, kept, _) = Library();
        var outside = Directory.CreateDirectory(_temp.Combine("E", "外")).FullName;
        var path = _temp.Combine("data", "settings.json");
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs, settings: new ViewSettingsStore(path));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");

        dialogs.Picks = [_root, outside];
        await shell.AddDuplicateFolderCommand.ExecuteAsync(null);
        Assert.Equal([_root, outside], shell.DuplicateFolders.Select(c => c.Path));

        dialogs.Picks = [_temp.Combine("E")]; // 探すフォルダーの外
        Assert.Equal("除外するフォルダーは、探すフォルダーの中のフォルダーを選んでください", Try(() => shell.AddDuplicateExcludedFolderCommand.Execute(null), shell));
        Assert.False(shell.HasDuplicateExcludedFolders);

        var phone = Path.GetDirectoryName(copy)!;
        dialogs.Picks = [phone];
        shell.AddDuplicateExcludedFolderCommand.Execute(null);
        Assert.Equal([phone], shell.DuplicateExcludedFolders.Select(c => c.Path));
        Assert.Equal([phone], new ViewSettingsStore(path).Load().DuplicateExcludedFolders);

        shell.FindDuplicates();
        var group = Assert.Single(shell.DuplicateGroups);
        Assert.Equal(new[] { photo, kept }.Order(StringComparer.Ordinal), group.Files.Select(f => f.File.FullPath).Order(StringComparer.Ordinal));
        Assert.Contains("除外したフォルダー 1 か所の中は探していません", shell.DuplicateDetail);

        // 次に開いたときも同じ
        var again = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path));
        Assert.Equal([phone], again.DuplicateExcludedFolders.Select(c => c.Path));

        // 探すフォルダーを外すと、その中の除外も消える
        shell.RemoveDuplicateFolderCommand.Execute(_root);
        Assert.False(shell.HasDuplicateExcludedFolders);
        Assert.Null(new ViewSettingsStore(path).Load().DuplicateExcludedFolders);
    }

    /// <summary>探すフォルダーの中に選んだ別の探すフォルダーは、除外に足さない（足しても、そこは探すので）。</summary>
    [Fact]
    public async Task Page_ASearchFolderIsNotAddedAsAnExclusion()
    {
        var (_, copy, _, _) = Library();
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        var phone = Path.GetDirectoryName(copy)!;
        dialogs.Picks = [_root, phone];
        await shell.AddDuplicateFolderCommand.ExecuteAsync(null);
        Assert.Equal([_root, phone], shell.DuplicateFolders.Select(c => c.Path));

        dialogs.Picks = [phone + Path.DirectorySeparatorChar];
        Assert.Equal("除外するフォルダーは、探すフォルダーの中のフォルダーを選んでください", Try(() => shell.AddDuplicateExcludedFolderCommand.Execute(null), shell));
        Assert.False(shell.HasDuplicateExcludedFolders);
    }

    /// <summary>除外したフォルダーの中でも、探すフォルダーにわざわざ選んだフォルダーは探す（外側からはたどらないので 2 度は数えない）。</summary>
    [Fact]
    public void Finder_SearchesAChosenFolderInsideAnExcludedOne()
    {
        var bytes = Bytes(5000, 31);
        var a = Write(Path.Combine(_root, "A", "x.jpg"), bytes);
        Write(Path.Combine(_root, "A", "B", "x.jpg"), bytes);
        var c = Write(Path.Combine(_root, "A", "B", "C", "x.jpg"), bytes);

        var scan = _library.FindDuplicates([Path.Combine(_root, "A"), Path.Combine(_root, "A", "B", "C")], [Path.Combine(_root, "A", "B")]);

        var set = Assert.Single(scan.Sets);
        Assert.Equal(new[] { a, c }.Order(StringComparer.Ordinal), set.Files.Select(f => f.FullPath).Order(StringComparer.Ordinal));
        Assert.Equal(2, scan.Files);
    }

    /// <summary>
    /// 右クリックの「この組を無視する」: 選びを外して薄く出し、選べなくする。覚えておき、次に探しても出さず（「無視した」で見られる）、
    /// 「無視をやめる」で元の並びに戻る。同じ中身のコピーが新しく増えたら、また出す。
    /// </summary>
    [Fact]
    public void Page_IgnoredGroupsAreRememberedAndCanBeRestored()
    {
        Library();
        var small = Bytes(3000, 5);
        var c1 = Write(Path.Combine(_root, "x", "c.jpg"), small);
        var c2 = Write(Path.Combine(_root, "y", "c.jpg"), small);
        var path = _temp.Combine("data", "settings.json");
        var shell = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path));
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        Assert.Equal("重複 2 組（5 件）", shell.DuplicateTitle);
        var pair = shell.DuplicateGroups.Single(g => g.Set.Size == 3000);
        pair.Files[0].IsChecked = true;

        shell.IgnoreDuplicateGroupCommand.Execute(pair.Files[1]);

        Assert.True(pair.IsIgnored);
        Assert.All(pair.Files, f => Assert.False(f.IsChecked));
        Assert.True(pair.IsDimmed); // ページを送るまでは薄く出す
        Assert.EndsWith(" ・ 無視している", pair.HeaderText);
        Assert.Equal("重複 1 組（3 件）", shell.DuplicateTitle);
        Assert.Equal("無視した組です。右クリックの「無視をやめる」で戻してから選んでください", Try(() => pair.Files[0].IsChecked = true, shell));
        Assert.False(pair.Files[0].IsChecked);
        var saved = Assert.Single(new ViewSettingsStore(path).Load().IgnoredDuplicates!);
        Assert.Equal(new[] { c1, c2 }.Order(StringComparer.OrdinalIgnoreCase), saved.Paths);

        // 次に開いて探しても出さない（「無視した」で見られる）
        var again = new ShellViewModel(_library, new Opener(), new Dialogs(), settings: new ViewSettingsStore(path));
        again.SelectedNav = again.NavItems.Single(n => n.Label == "重複");
        again.FindDuplicates();
        Assert.Equal("重複 1 組（3 件）", again.DuplicateTitle);
        Assert.Contains("無視した 1 組は出していません", again.DuplicateDetail);
        Assert.Contains(again.DuplicateDecisionOptions, o => o.Label == ShellViewModel.DuplicateIgnoredFilter && o.Count == 1);
        Assert.DoesNotContain(again.DuplicateGroups, g => g.Set.Size == 3000);
        again.SetDuplicateDecisionFilterCommand.Execute(ShellViewModel.DuplicateIgnoredFilter);
        var ignored = Assert.Single(again.DuplicateGroups);
        Assert.True(ignored.IsIgnored);

        // 無視をやめると、探したときの並び（大きい順）に戻り、設定からも消える
        again.UnignoreDuplicateGroupCommand.Execute(ignored.Files[0]);
        Assert.False(ignored.IsIgnored);
        Assert.Null(new ViewSettingsStore(path).Load().IgnoredDuplicates);
        again.SetDuplicateDecisionFilterCommand.Execute("すべて");
        Assert.Equal("重複 2 組（5 件）", again.DuplicateTitle);
        Assert.Same(ignored, again.DuplicateGroups[1]);

        // もう一度無視してから、同じ中身のコピーが増えると、また出す
        again.IgnoreDuplicateGroupCommand.Execute(ignored.Files[0]);
        Write(Path.Combine(_root, "z", "c.jpg"), small);
        again.FindDuplicates();
        Assert.Equal("重複 2 組（6 件）", again.DuplicateTitle);
    }

    /// <summary>
    /// 2026-11-24 ユーザー希望「重複で、全てのフォルダを表示し、そのフォルダをタップするとすべての対応してる重複を確認できる構成にして。…あと無視も出来るようにしたい」:
    /// 左のツリーの「すべてのフォルダー」に、組のファイルがあるフォルダーを全部、階層で出す（1 つしかない中のフォルダーは 1 行にまとめる）。
    /// フォルダーを選ぶと、その中（下も含む）にファイルがある組を全部出し、帯の「この N 組を無視する」でまとめて無視できる。
    /// </summary>
    [Fact]
    public void Page_ShowsEveryFolder_AndIgnoresTheGroupsOfAFolder()
    {
        Library();
        var one = Bytes(3072, 31);
        var two = Bytes(4096, 32);
        var three = Bytes(5120, 33);
        Write(Path.Combine(_root, "組", "写真", "2016", "旅行", "a.jpg"), one);
        Write(Path.Combine(_root, "組", "写真", "2016", "旅行", "b.jpg"), two);
        Write(Path.Combine(_root, "組", "控え", "a.jpg"), one);
        Write(Path.Combine(_root, "組", "控え", "b.jpg"), two);
        Write(Path.Combine(_root, "組", "控え", "c.jpg"), three);
        Write(Path.Combine(_root, "組", "別", "c.jpg"), three);
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(Path.Combine(_root, "組"));
        shell.FindDuplicates();
        var all = Assert.Single(shell.DuplicateTree, n => n.Key == ShellViewModel.DuplicateDirsKey);
        Assert.Equal(3, all.Count);
        var top = Assert.Single(all.Children); // 探したフォルダー
        Assert.Equal("3 組・12.0 KB", top.SubHeader);
        Assert.Equal([@"写真\2016\旅行", "別", "控え"], top.Children.Select(c => c.Header).Order(StringComparer.Ordinal));
        var photo = top.Children.Single(c => c.Header.StartsWith("写真", StringComparison.Ordinal));
        Assert.Equal("2 組・7.0 KB", photo.SubHeader);

        shell.OpenSideNode(photo);

        Assert.Equal(2, shell.DuplicateGroups.Count);
        Assert.True(photo.IsSelected);
        Assert.Equal("旅行", shell.DuplicateCrumbText);
        Assert.True(shell.HasDuplicatePairSides);
        var ignore = Assert.Single(shell.DuplicatePairActions);
        Assert.Equal("この 2 組を無視する", ignore.Text);

        shell.DuplicatePairActionCommand.Execute(ignore.Parameter);

        Assert.Equal("組を無視する", dialogs.Heading);
        Assert.Empty(shell.DuplicateGroups);
        Assert.Equal("重複 1 組（2 件）", shell.DuplicateTitle);
        // 種類を選ぶとフォルダーの絞り込みは外れる
        shell.SetDuplicateKindCommand.Execute("すべて");
        Assert.Single(shell.DuplicateGroups);
        Assert.Equal(5120, shell.DuplicateGroups[0].Set.Size);
    }

    /// <summary>
    /// ごみ箱へ移している間も、ほかの組は選べ、もう一度「ごみ箱へ移す」を押せる（2026-11-21 ユーザー指摘「重複削除中に新たな重複削除ができない」）。
    /// 移している組は選びを変えられず、あとから押した分は確認のあと、前の分が終わってから移す。探し直し・フォルダーの変更は終わるまでできない。
    /// </summary>
    [Fact]
    public void Page_CanSelectAndRecycleMoreWhileRecycling() => UiThread.Run(async () =>
    {
        var photoA = Bytes(3000, 21);
        var photoB = Bytes(4000, 22);
        var a1 = Write(Path.Combine(_root, "一", "a.jpg"), photoA);
        var a2 = Write(Path.Combine(_root, "二", "a.jpg"), photoA);
        var b1 = Write(Path.Combine(_root, "一", "b.jpg"), photoB);
        var b2 = Write(Path.Combine(_root, "二", "b.jpg"), photoB);
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(_library, new Opener(), dialogs);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "重複");
        shell.AddDuplicateFolderPath(_root);
        shell.FindDuplicates();
        var groupA = shell.DuplicateGroups.Single(g => g.Set.Size == 3000);
        var groupB = shell.DuplicateGroups.Single(g => g.Set.Size == 4000);
        static DuplicateFileRow Row(DuplicateGroupRow group, string path) => group.Files.Single(f => f.File.FullPath == path);
        Row(groupA, a2).IsChecked = true;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        _recycleBin.BeforeMove = path =>
        {
            if (path == a2)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(30));
            }
        };

        var first = shell.RecycleDuplicatesCommand.ExecuteAsync(null);
        Assert.True(await Task.Run(() => entered.Wait(TimeSpan.FromSeconds(30))));

        Assert.True(shell.IsRecyclingDuplicates);
        Assert.True(groupA.IsBusy);
        Assert.EndsWith(" ・ ごみ箱へ移しています", groupA.HeaderText);
        Assert.True(shell.CanSelectDuplicates);
        Assert.False(shell.CanFindDuplicates);
        Assert.False(shell.CanChangeDuplicateFolders);
        Assert.False(shell.HasDuplicateSelection); // 移している分は数えない
        Assert.Equal("この組はごみ箱へ移しています。終わってから選んでください", Try(() => Row(groupA, a2).IsChecked = false, shell));
        Assert.True(Row(groupA, a2).IsChecked);

        Row(groupB, b2).IsChecked = true;
        Assert.True(shell.HasDuplicateSelection);
        var second = shell.RecycleDuplicatesCommand.ExecuteAsync(null);
        Assert.True(groupB.IsBusy);
        for (var i = 0; i < 500 && !shell.Activities.Any(a => a.Text.Contains("順番を待っています", StringComparison.Ordinal)); i++)
            await Task.Delay(20);
        Assert.Contains(shell.Activities, a => a.Text.Contains("順番を待っています", StringComparison.Ordinal));
        // 2026-12-22: どちらも「裏の作業」の列に入る（右下のパネルの、列の外に出さない）
        Assert.All(shell.Activities, a => Assert.True(a.IsQueued));
        var jobs = shell.Jobs.Queue.Jobs;
        Assert.Equal(["重複ファイル 1 件をごみ箱へ移す", "重複ファイル 1 件をごみ箱へ移す"], jobs.Select(j => j.Name));
        for (var i = 0; i < 500 && jobs[1].State != JobState.Waiting; i++)
            await Task.Delay(20);
        Assert.Equal((JobState.Running, JobState.Waiting, "ごみ箱を使っている作業のあと"), (jobs[0].State, jobs[1].State, jobs[1].Reason));

        Assert.Equal([$"　－ {Path.Combine(_root, "二")}　1 件（3.9 KB）"], dialogs.Details!.Skip(1).Take(1)); // あとから押した分の確認

        release.Set();
        await Task.WhenAll(first, second);

        Assert.Equal([a2, b2], _recycleBin.Recycled);
        Assert.True(File.Exists(a1) && File.Exists(b1));
        Assert.False(shell.IsRecyclingDuplicates);
        Assert.Empty(shell.Activities);
        Assert.Equal("重複はありません", shell.DuplicateTitle);
    });

    /// <summary>先に確かめて移している最中のファイルも、作品のファイルの数から引く（同じ作品の残りを両方で移すと、作品ごと消える）。</summary>
    [Fact]
    public void RemovalEffect_CountsFilesThatAreAlreadyBeingRecycled()
    {
        var work = new LinkedWork("w1", "架空の作品", 2, ManualWorkInfo.None);
        var links = new DuplicateWorkLinks(new Dictionary<string, IReadOnlyList<LinkedWork>>(StringComparer.OrdinalIgnoreCase)
        {
            [@"E:\作品\1.jpg"] = [work],
            [@"E:\作品\2.jpg"] = [work],
        });

        var alone = DuplicateRemovalEffect.Of([@"E:\作品\2.jpg"], links);
        Assert.Empty(alone.RemovedWorks);
        Assert.Equal(1, alone.FilesLeavingWorks);

        var after = DuplicateRemovalEffect.Of([@"E:\作品\2.jpg"], links, [@"E:\作品\1.jpg"]);
        Assert.Equal(["w1"], after.RemovedWorks.Select(w => w.Id));
        Assert.Equal(0, after.FilesLeavingWorks);
    }

    /// <summary>ライブラリに追加するフォルダーも、いくつも選べる（選んだものをまとめて走査する）。</summary>
    [Fact]
    public void AddRoot_RegistersEveryPickedFolder() => UiThread.Run(async () =>
    {
        var first = Directory.CreateDirectory(_temp.Combine("E", "一つ目")).FullName;
        var second = Directory.CreateDirectory(_temp.Combine("E", "二つ目")).FullName;
        Write(Path.Combine(first, "a.jpg"), Bytes(1000, 41));
        Write(Path.Combine(second, "b.jpg"), Bytes(1000, 42));
        var dialogs = new Dialogs { Picks = [first, second] };
        var shell = new ShellViewModel(_library, new Opener(), dialogs);

        await shell.AddRootCommand.ExecuteAsync(null);

        Assert.Equal(new[] { first, second }.Order(StringComparer.OrdinalIgnoreCase),
            _library.GetRoots().Select(r => Path.TrimEndingDirectorySeparator(r.CurrentPath!)).Order(StringComparer.OrdinalIgnoreCase));
    });

    private sealed class Opener : IFileOpener
    {
        public List<string> Opened { get; } = [];

        public OpenResult Open(string fullPath)
        {
            Opened.Add(fullPath);
            return OpenResult.Opened;
        }

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? Heading { get; private set; }
        public IReadOnlyList<string>? Details { get; private set; }
        public string? ConfirmText { get; private set; }

        public string? PickFolder(string title) => null;

        /// <summary>フォルダーを選ぶ画面で選んだことにするフォルダー（2026-11-21: 複数選べる）。</summary>
        public IReadOnlyList<string> Picks { get; set; } = [];

        public IReadOnlyList<string> PickFolders(string title) => Picks;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            (Heading, Details, ConfirmText) = (heading, details, confirmText);
            return true;
        }
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly DuplicateTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void Page_PressingARowToggles_AndPressingTheThumbnailOpens() => _tests.Page_PressingARowToggles_AndPressingTheThumbnailOpens();

        [Fact]
        public void Page_DrawsTheCardsTheSelectionAndTheRecycleButton() => _tests.Page_DrawsTheCardsTheSelectionAndTheRecycleButton();
    }
}
