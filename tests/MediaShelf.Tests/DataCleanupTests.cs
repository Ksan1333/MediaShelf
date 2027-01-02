using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>データの掃除（2026-12-15）: 使っていないサムネイル・見つからない作品の記録・DB の中の空き。</summary>
public sealed class DataCleanupTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogDatabase _database;
    private readonly CatalogStore _store;
    private readonly string _rootId;

    public DataCleanupTests()
    {
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _store = new CatalogStore(_database);
        _rootId = _store.AddRoot(new VolumeInfo("vol-1", 1, "TEST", @"X:\"), "lib", "lib").Id;
    }

    public void Dispose() => _temp.Dispose();

    private static CandidateAsset Asset(string path, int order = 0) =>
        new(path, 100, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), AssetRole.Video, order);

    private static WorkCandidate Video(string path, params string[] more) =>
        new(path, WorkUnit.File, MediaKind.Video, Path.GetFileNameWithoutExtension(path), "動画ファイル", false, [Asset(path), .. more.Select((p, i) => Asset(p, i + 1))]);

    private void Scan(params WorkCandidate[] found) => _store.ApplyScan(_rootId, found, [], DateTime.UtcNow);

    private Dictionary<string, string> Ids() => _store.ListWorks(includeMissing: true).ToDictionary(w => w.SourcePath, w => w.Id);

    private string[] Paths() => [.. _store.ListWorks(includeMissing: true).Select(w => w.SourcePath).Order(StringComparer.Ordinal)];

    private long Count(string sql)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar());
    }

    /// <summary>手で付けた情報のある記録は残し、AI のタグだけの記録は消す。「手で付けたものも」を選ぶと全部消す。ファイルのある作品は変えない。</summary>
    [Fact]
    public void Remove_KeepsRecordsWithManualInfo_UnlessAskedFor()
    {
        string[] marked = ["favorite.mp4", "rating.mp4", "label.mp4", "age.mp4", "tag.mp4", "progress.mp4", "bookmark.mp4", "played.mp4", "game.mp4"];
        Scan([.. marked.Select(p => Video(p)), Video("ai.mp4"), Video("plain.mp4"), Video("here.mp4")]);
        var ids = Ids();
        _store.SetFavorite([ids["favorite.mp4"]], true);
        _store.SetRating([ids["rating.mp4"]], 3);
        _store.SetColorLabel([ids["label.mp4"]], ColorLabel.Red);
        _store.SetAgeRatingManually(ids["age.mp4"], AgeRating.R15);
        _store.SetWorkTags(ids["tag.mp4"], ["手で付けたタグ"]);
        _store.SaveProgress(ids["progress.mp4"], null, 12_000);
        _store.SetBookmark(ids["bookmark.mp4"], 2, true);
        _store.AddPlayTime(ids["played.mp4"], TimeSpan.FromMinutes(3));
        _store.SaveGameSettings(ids["game.mp4"], new GameSettings("game.exe", []));
        _store.ApplyAiTags(new Dictionary<string, IReadOnlyList<(string, double)>> { [ids["ai.mp4"]] = [("AI のタグ", 0.9)], [ids["here.mp4"]] = [("AI のタグ", 0.9)] });
        Scan(Video("here.mp4")); // ほかのファイルはなくなった

        Assert.Equal(new MissingRecords(11, 9, 12), _store.CountMissingWorks());
        Assert.Equal(2, _store.RemoveMissingWorks(includeMarked: false));
        Assert.Equal([.. marked.Append("here.mp4").Order(StringComparer.Ordinal)], Paths());
        Assert.Equal(new MissingRecords(9, 9, 10), _store.CountMissingWorks());
        Assert.Equal(["AI のタグ"], Assert.Single(_store.ListWorks(includeMissing: false)).Tags);

        Assert.Equal(9, _store.RemoveMissingWorks(includeMarked: true));
        Assert.Equal(["here.mp4"], Paths());
        Assert.Equal(new MissingRecords(0, 0, 1), _store.CountMissingWorks());
        // 消した作品のものは、どの表にも残らない
        foreach (var table in new[] { "work_tags", "ai_tags", "work_assets", "work_progress", "bookmarks", "play_time", "game_settings", "field_locks", "name_history" })
            Assert.Equal(0, Count($"SELECT COUNT(*) FROM {table} WHERE work_id NOT IN (SELECT id FROM works)"));
        Assert.Equal(1, Count("SELECT COUNT(*) FROM assets"));
    }

    /// <summary>スマホから見るサーバーが足す表（読み終えた印・シリーズの手直し）は、使ったことがなければない。あるときは、手で付けた情報として扱う。</summary>
    [Fact]
    public void Remove_HandlesTheTablesOfTheRemoteServer()
    {
        Scan(Video("read.mp4"), Video("series.mp4"), Video("plain.mp4"));
        var ids = Ids();
        Count($"""
            CREATE TABLE remote_progress (work_id TEXT PRIMARY KEY, finished INTEGER NOT NULL DEFAULT 0, updated_at TEXT NOT NULL);
            CREATE TABLE remote_series (work_id TEXT PRIMARY KEY, series_id TEXT, series_title TEXT, volume REAL, excluded INTEGER NOT NULL DEFAULT 0);
            INSERT INTO remote_progress VALUES ('{ids["read.mp4"]}', 1, '2024-01-01T00:00:00Z');
            INSERT INTO remote_series VALUES ('{ids["series.mp4"]}', 's', 'シリーズ', 1, 0);
            SELECT 0;
            """);
        Scan();
        Assert.Equal(new MissingRecords(3, 2, 3), _store.CountMissingWorks());
        Assert.Equal(1, _store.RemoveMissingWorks(includeMarked: false));
        Assert.Equal(["read.mp4", "series.mp4"], Paths());
        Assert.Equal(2, _store.RemoveMissingWorks(includeMarked: true));
        Assert.Equal(0, Count("SELECT (SELECT COUNT(*) FROM remote_progress) + (SELECT COUNT(*) FROM remote_series)"));
    }

    /// <summary>ほかの作品も使っているファイルの記録は残す。</summary>
    [Fact]
    public void Remove_KeepsFilesThatOtherWorksUse()
    {
        Scan(Video("a.mp4", "shared.srt"), Video("b.mp4", "shared.srt"));
        Assert.Equal(3, Count("SELECT COUNT(*) FROM assets"));
        _store.SetWorksMissing([Ids()["a.mp4"]], missing: true);

        Assert.Equal(1, _store.RemoveMissingWorks(includeMarked: false));
        Assert.Equal(["b.mp4"], Paths());
        Assert.Equal(2, Count("SELECT COUNT(*) FROM assets"));
        Assert.Equal(2, Count("SELECT COUNT(*) FROM work_assets"));
    }

    /// <summary>まだ「元に戻す」で戻せる作品は、数えず・消さない。</summary>
    [Fact]
    public void Remove_KeepsWorksThatCanStillBeUndone()
    {
        Scan(Video("a.mp4"), Video("b.mp4"));
        var ids = Ids();
        _store.SetWorksMissing([.. ids.Values], missing: true);
        Assert.Equal(new MissingRecords(1, 0, 2), _store.CountMissingWorks([ids["a.mp4"]]));
        Assert.Equal(1, _store.RemoveMissingWorks(includeMarked: true, [ids["a.mp4"]]));
        Assert.Equal(["a.mp4"], Paths());
    }

    /// <summary>途中で中止したら、1 件も消えない。</summary>
    [Fact]
    public void Remove_WhenCancelled_RemovesNothing()
    {
        Scan([.. Enumerable.Range(0, 50).Select(i => Video($"{i:000}.mp4"))]);
        Scan();
        using var cancel = new CancellationTokenSource();
        var seen = new List<(int Done, int Total)>();
        var progress = new Direct<(int, int)>(p => { seen.Add(p); cancel.Cancel(); });
        Assert.Throws<OperationCanceledException>(() => _store.RemoveMissingWorks(false, null, progress, cancel.Token));
        Assert.Single(seen);
        Assert.Equal(new MissingRecords(50, 0, 50), _store.CountMissingWorks());
        Assert.Equal(50, Count("SELECT COUNT(*) FROM work_assets"));

        seen.Clear();
        Assert.Equal(50, _store.RemoveMissingWorks(false, null, new Direct<(int, int)>(seen.Add)));
        Assert.Equal(seen[^1].Total, seen[^1].Done); // 最後は 100%
    }

    /// <summary>消した分は DB の中に空きとして残り、詰めるとファイルが小さくなる。残した作品は同じ順・同じ中身。</summary>
    [Fact]
    public void Compact_ReturnsTheFreeSpaceToTheDisk()
    {
        var all = Enumerable.Range(0, 3000).Select(i => Video($@"フォルダー{i % 7}\{i:0000}.mp4")).ToArray();
        Scan(all);
        Scan([.. all.Where((_, i) => i % 10 == 0)]);
        Assert.Equal(2700, _store.RemoveMissingWorks(includeMarked: false));
        var before = _store.ListWorks().ToList();
        var size = _store.GetDatabaseSize();
        Assert.True(size.Free > size.Total / 2, size.ToString());

        _store.CompactDatabase();

        var after = _store.GetDatabaseSize();
        Assert.Equal(0, after.Free);
        Assert.True(after.Total < size.Total / 2, $"{size} → {after}");
        Assert.Equal(after.Total, new FileInfo(_database.DatabasePath).Length);
        Assert.Equal(before.Select(w => (w.Id, w.SourcePath, w.UpdatedAt)), _store.ListWorks().Select(w => (w.Id, w.SourcePath, w.UpdatedAt)));
        Assert.Equal("ok", CheckDatabase());
    }

    /// <summary>
    /// ほかのプログラム（ウイルス対策の検査など）が DB のファイルをメモリに写している間は、SQLite は短くするのを黙って飛ばす。
    /// 離すのを待って短くし、空いた分をディスクに返す。
    /// </summary>
    [Fact]
    public void Compact_WaitsWhileAnotherProgramHasTheFileMapped()
    {
        var all = Enumerable.Range(0, 1500).Select(i => Video($"{i:0000}.mp4")).ToArray();
        Scan(all);
        Scan(all[0]);
        _store.RemoveMissingWorks(includeMarked: false);
        var large = new FileInfo(_database.DatabasePath).Length;

        using var file = new FileStream(_database.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var map = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateFromFile(file, null, 0,
            System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
        var view = map.CreateViewAccessor(0, 0, System.IO.MemoryMappedFiles.MemoryMappedFileAccess.Read);
        long whileMapped = 0;
        var release = new Thread(() =>
        {
            Thread.Sleep(1000);
            whileMapped = new FileInfo(_database.DatabasePath).Length;
            view.Dispose();
            map.Dispose();
        });
        release.Start();
        _store.CompactDatabase();
        release.Join();

        Assert.Equal(large, whileMapped); // 写している間は短くできない
        var size = _store.GetDatabaseSize();
        Assert.True(size.Total < large / 2, $"{large} → {size}");
        Assert.Equal(size.Total, new FileInfo(_database.DatabasePath).Length);
        Assert.Equal(["0000.mp4"], Paths());
        Assert.Equal("ok", CheckDatabase());
    }

    [Fact]
    public void Compact_WhenCancelled_LeavesTheDatabase()
    {
        Scan(Video("a.mp4"));
        var size = _store.GetDatabaseSize();
        Assert.Throws<OperationCanceledException>(() => _store.CompactDatabase(new CancellationToken(canceled: true)));
        Assert.Equal(size, _store.GetDatabaseSize());
        Assert.Equal(["a.mp4"], Paths());
    }

    private string? CheckDatabase()
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        return command.ExecuteScalar() as string;
    }

    // ---- サムネイルと、まとめて消すところ（LibraryService） ----

    private sealed class Lib
    {
        public required LibraryService Library { get; init; }
        public required ThumbnailService Thumbnails { get; init; }
        public required string Folder { get; init; }
        public required string Cache { get; init; }
        public string[] Cached => Directory.Exists(Cache) ? [.. Directory.GetFiles(Cache, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)] : [];
        public WorkSummary Work(string name) => Library.ListWorks(includeMissing: false).Single(w => Path.GetFileName(w.SourcePath) == name);
        public void Scan()
        {
            foreach (var root in Library.GetRoots())
                Library.ScanRoot(root);
        }
    }

    /// <summary>本物の画像 2 枚（a.png・b.png）のライブラリ。サムネイルも作ってある。</summary>
    private Lib Images()
    {
        var folder = _temp.Combine("E", "画像");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.png", "b.png" })
            WritePng(Path.Combine(folder, name));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("images", "library.db"));
        database.Migrate();
        var library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()),
            new FakeRecycleBin { Holding = _temp.Combine("ごみ箱") }, new OperationJournal(_temp.Combine("images", "journal", "operations.jsonl")));
        Assert.Null(library.AddRoot(folder).Error);
        var cache = _temp.Combine("images", "thumbs");
        var lib = new Lib { Library = library, Thumbnails = new ThumbnailService(cache, new FakeShell()), Folder = folder, Cache = cache };
        lib.Scan();
        foreach (var work in library.ListWorks())
            Assert.NotNull(lib.Thumbnails.Load(work, folder));
        Assert.Equal(2, lib.Cached.Length);
        return lib;
    }

    private static void WritePng(string path)
    {
        var pixels = new byte[40 * 30 * 4];
        Array.Fill(pixels, (byte)120);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(40, 30, 96, 96, PixelFormats.Bgra32, null, pixels, 40 * 4)));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    /// <summary>
    /// 消すのは、今の作品に使っていないサムネイルだけ。キャッシュの形でないファイル・書いている途中の一時ファイル・作品のファイルには触らない。
    /// </summary>
    [Fact]
    public void Thumbnails_RemovesOnlyThoseNoCurrentWorkUses()
    {
        var lib = Images();
        var used = lib.Cached;
        var other = Path.GetDirectoryName(used[0])!;
        string Write(string name, DateTime? time = null)
        {
            var path = Path.Combine(other, name);
            File.WriteAllText(path, "12345");
            File.SetLastWriteTimeUtc(path, time ?? DateTime.UtcNow);
            return path;
        }
        var key = new string('a', 32);
        var old = Write(key + ".jpg");
        var icon = Write(new string('b', 32) + ".png");
        var leftover = Write($"{key}.{Guid.NewGuid():N}.tmp", DateTime.UtcNow.AddHours(-3));
        string[] keep = [Write($"{key}.{Guid.NewGuid():N}.tmp"), Write("メモ.txt"), Write(new string('z', 32) + ".jpg"), Write(key + ".jpg.txt")];
        File.WriteAllText(Path.Combine(lib.Cache, key + ".jpg"), "2 文字のフォルダーの外");

        var report = lib.Library.MeasureCleanup(lib.Thumbnails, []);
        Assert.Equal((3, 15L), (report.Thumbnails, report.ThumbnailBytes));
        var result = lib.Library.Clean(new CleanupChoice(true, false, false, false), lib.Thumbnails, []);
        Assert.Equal(new CleanupResult(3, 0, 15), result);
        Assert.All([old, icon, leftover], path => Assert.False(File.Exists(path), path));
        Assert.All([.. used, .. keep, Path.Combine(lib.Cache, key + ".jpg")], path => Assert.True(File.Exists(path), path));
        Assert.Equal(["a.png", "b.png"], Directory.GetFiles(lib.Folder).Select(Path.GetFileName));
        Assert.Equal((0, 0L), (lib.Library.MeasureCleanup(lib.Thumbnails, []) is var again ? (again.Thumbnails, again.ThumbnailBytes) : default));
    }

    /// <summary>見つからなくなった作品のサムネイルと記録を消して詰める。残した作品は変わらず、次の走査でも増えない。</summary>
    [Fact]
    public void Clean_RemovesWhatWasChosen()
    {
        var lib = Images();
        File.Delete(Path.Combine(lib.Folder, "a.png"));
        lib.Scan();
        var kept = lib.Work("b.png");
        var report = lib.Library.MeasureCleanup(lib.Thumbnails, []);
        Assert.Equal(1, report.Thumbnails);
        Assert.Equal(new MissingRecords(1, 0, 2), report.Missing);
        Assert.Equal(report.Database.Used / 2, report.EstimateRecordBytes(false));

        var stages = new List<CleanupStage>();
        var result = lib.Library.Clean(new CleanupChoice(true, true, false, true), lib.Thumbnails, [], new Direct<CleanupProgress>(p => stages.Add(p.Stage)));
        Assert.Equal((1, 1, false, null), (result.Thumbnails, result.Records, result.Cancelled, result.Error));
        Assert.Equal([CleanupStage.Thumbnails, CleanupStage.Records, CleanupStage.Compact], stages.Distinct());
        Assert.Single(lib.Cached);
        Assert.Equal(new MissingRecords(0, 0, 1), lib.Library.MeasureCleanup(lib.Thumbnails, []).Missing);

        lib.Scan();
        Assert.Equal(WorksCache.Serialize([kept]), WorksCache.Serialize([Assert.Single(lib.Library.ListWorks())])); // 見つからない作品も含めて 1 件だけ
    }

    /// <summary>中止したら、それまでに消したサムネイルの数だけが結果に入り、記録は残る。</summary>
    [Fact]
    public void Clean_WhenCancelled_TellsWhatWasDone()
    {
        var lib = Images();
        File.Delete(Path.Combine(lib.Folder, "a.png"));
        File.Delete(Path.Combine(lib.Folder, "b.png"));
        lib.Scan();
        using var cancel = new CancellationTokenSource();
        var result = lib.Library.Clean(new CleanupChoice(true, true, true, true), lib.Thumbnails, [],
            new Direct<CleanupProgress>(p => { if (p.Done == 1) cancel.Cancel(); }), cancel.Token);
        Assert.Equal((1, 0, true, null), (result.Thumbnails, result.Records, result.Cancelled, result.Error));
        Assert.True(result.FreedBytes > 0);
        Assert.Single(lib.Cached);
        Assert.Equal(2, lib.Library.MeasureCleanup(lib.Thumbnails, []).Missing.Total);
    }

    // ---- 設定の画面（設定 › データ › データの掃除） ----

    /// <summary>調べると量が出て、選んだものだけを、確かめてから消す。記録は自分で選ぶまで消さない。</summary>
    [Fact]
    public void Page_CleansOnlyWhatIsChosen_AfterAsking() => UiThread.Run(async () =>
    {
        var lib = Images();
        File.Delete(Path.Combine(lib.Folder, "a.png"));
        lib.Scan();
        var dialogs = new Dialogs();
        var shell = new ShellViewModel(lib.Library, new NullOpener(), dialogs, lib.Thumbnails);
        await shell.ReloadAsync();
        Assert.False(shell.HasCleanup);
        Assert.False(shell.RunCleanupCommand.CanExecute(null));

        await shell.MeasureCleanupCommand.ExecuteAsync(null);
        Assert.StartsWith("1 枚・", shell.CleanupThumbnailText);
        Assert.StartsWith("1 件・約 ", shell.CleanupRecordText);
        Assert.Equal((true, false, false), (shell.CleanThumbnails, shell.CleanRecords, shell.CleanMarkedRecords));

        // キャンセルすると何も変わらない
        await shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.Asked);
        Assert.Equal(2, lib.Cached.Length);
        Assert.True(shell.HasCleanup);

        // 選んだサムネイルだけを消す
        dialogs.Answer = true;
        await shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Contains(dialogs.Details, line => line.StartsWith("使っていないサムネイル 1 枚", StringComparison.Ordinal));
        Assert.DoesNotContain(dialogs.Details, line => line.Contains("記録", StringComparison.Ordinal));
        Assert.Single(lib.Cached);
        Assert.Contains("使っていないサムネイル 1 枚を消しました", shell.CleanupNote);
        Assert.False(shell.HasCleanup); // 量が変わったので、もう一度調べるところから

        // 記録を選ぶと、DB も詰める（外せない）
        await shell.MeasureCleanupCommand.ExecuteAsync(null);
        Assert.Equal("ありません", shell.CleanupThumbnailText);
        Assert.False(shell.HasUnusedThumbnails);
        shell.CleanDatabase = false;
        Assert.False(shell.RunCleanupCommand.CanExecute(null)); // 何も選んでいない
        Assert.Equal("消すものを選んでください", shell.CleanupTotalText);
        shell.CleanRecords = true;
        Assert.Equal((true, false), (shell.CleanDatabase, shell.CanChooseCleanDatabase));
        await shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Contains("見つからない作品の記録 1 件を消しました", shell.CleanupNote);
        Assert.Equal(["b.png"], lib.Library.ListWorks().Select(w => Path.GetFileName(w.SourcePath)));
    });

    /// <summary>ごみ箱へ移して、まだ「元に戻す」で戻せる作品の記録は消さない。</summary>
    [Fact]
    public void Page_KeepsWhatCanStillBeUndone() => UiThread.Run(async () =>
    {
        var lib = Images();
        var shell = TestShell.ShowAllMedia(TestShell.Flat(new ShellViewModel(lib.Library, new NullOpener(), new Dialogs { Answer = true }, lib.Thumbnails)));
        await shell.ReloadAsync();
        TestShell.ShowAllMedia(shell);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        while (shell.IsScanning) // 隠していたメディアを出すと走査する
            await Task.Delay(20);
        await shell.DeleteCommand.ExecuteAsync(shell.Works.Single(w => Path.GetFileName(w.Work.SourcePath) == "a.png"));
        Assert.True(shell.CanUndo, shell.StatusText);
        Assert.Equal(2, lib.Library.ListWorks().Count);

        await shell.MeasureCleanupCommand.ExecuteAsync(null);
        Assert.Equal(0, shell.Cleanup!.Missing.Total);
        shell.CleanRecords = shell.CleanMarkedRecords = true;
        await shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Equal(2, lib.Library.ListWorks().Count);

        await shell.UndoCommand.ExecuteAsync(null);
        Assert.Equal(2, lib.Library.ListWorks(includeMissing: false).Count);
        Assert.True(File.Exists(Path.Combine(lib.Folder, "a.png")));
    });

    /// <summary>走査などの途中では始めない（確かめる画面も出さない）。</summary>
    [Fact]
    public void Page_WaitsForOtherWork() => UiThread.Run(async () =>
    {
        var lib = Images();
        File.Delete(Path.Combine(lib.Folder, "a.png"));
        lib.Scan();
        var dialogs = new Dialogs { Answer = true };
        var shell = new ShellViewModel(lib.Library, new NullOpener(), dialogs, lib.Thumbnails);
        await shell.MeasureCleanupCommand.ExecuteAsync(null);
        var activity = shell.BeginActivity("ファイルを調べています… 12 / 40");
        await shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Equal((0, 2), (dialogs.Asked, lib.Cached.Length));
        Assert.Equal("「ファイルを調べています」が終わるか、左の一覧の下の「動いている」から中止してから、もう一度押してください。", shell.CleanupNote); // 何を待っているかを言う
        shell.EndActivity(activity);
        shell.BeginActivity("新しく使える機能があります").IsNotice = true; // 閉じるまで残る知らせは、作業ではない
        await shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Equal((1, 1), (dialogs.Asked, lib.Cached.Length));
    });

    /// <summary>走査の間は、断らずに待ち、終わったら始める。待っている間はやめられる（2027-01-02）。</summary>
    [Fact]
    public void Page_StartsByItself_WhenTheScanEnds() => UiThread.Run(async () =>
    {
        var lib = Images();
        File.Delete(Path.Combine(lib.Folder, "a.png"));
        lib.Scan();
        var dialogs = new Dialogs { Answer = true };
        var shell = new ShellViewModel(lib.Library, new NullOpener(), dialogs, lib.Thumbnails);
        await shell.MeasureCleanupCommand.ExecuteAsync(null);
        void Scanning(bool on) => typeof(ShellViewModel).GetProperty(nameof(ShellViewModel.IsScanning))!.SetValue(shell, on);

        Scanning(true);
        var stopped = shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Equal((true, 1), (shell.IsCleanupWaiting, dialogs.Asked));
        Assert.StartsWith("走査が終わるのを待っています", shell.CleanupNote);
        shell.RunCleanupCancelCommand.Execute(null);
        await stopped;
        Assert.Equal((false, 2), (shell.IsCleanupWaiting, lib.Cached.Length));
        Assert.Equal("掃除をやめました。何も消していません。", shell.CleanupNote);

        var run = shell.RunCleanupCommand.ExecuteAsync(null);
        Assert.Equal(2, lib.Cached.Length);
        Scanning(false);
        await run;
        Assert.Equal((false, 2, 1), (shell.IsCleanupWaiting, dialogs.Asked, lib.Cached.Length));
    });

    [Theory]
    [InlineData(3, 0, 2048, false, null, "2.0 KB 空きました。使っていないサムネイル 3 枚を消しました。")]
    [InlineData(3, 4, 0, true, null, "途中で中止しました。使っていないサムネイル 3 枚と見つからない作品の記録 4 件を消しました。")]
    [InlineData(0, 0, 0, true, null, "途中で中止しました。")]
    [InlineData(0, 4, 0, false, "空きが足りません", "終わりまでできませんでした（空きが足りません）。見つからない作品の記録 4 件を消しました。")]
    [InlineData(0, 0, 0, false, null, "減らせるものはありませんでした。")]
    public void Note_TellsWhatWasDone(int thumbnails, int records, long freed, bool cancelled, string? error, string expected) =>
        Assert.Equal(expected, ShellViewModel.DescribeCleanup(new CleanupResult(thumbnails, records, freed, cancelled, error)));

    /// <summary>進み具合の窓: 作業が終わると閉じ、× を押したら中止を頼んで、止まるまで閉じない。作業の例外はそのまま届く。</summary>
    private void Window_ClosesWhenTheWorkIsDone_AndAsksToStopFirst() => UiThread.Run(async () =>
    {
        System.Windows.Window? window = null;
        void OffScreen(System.Windows.Window w)
        {
            (window, w.WindowStartupLocation, w.Left, w.Top, w.ShowActivated) = (w, System.Windows.WindowStartupLocation.Manual, -10000, -10000, false);
        }
        var done = false;
        await App.Views.BlockingWorkWindow.RunAsync(null, "見出し", "説明", (_, _) => { Thread.Sleep(50); done = true; }, OffScreen);
        Assert.True(done);
        Assert.False(window!.IsVisible);

        var stopped = false;
        await App.Views.BlockingWorkWindow.RunAsync(null, "見出し", "説明", (_, cancel) =>
        {
            stopped = cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            Thread.Sleep(50); // 止まるまでの間も、窓は残る
        }, w =>
        {
            OffScreen(w);
            w.Loaded += (_, _) =>
            {
                w.Close();
                Assert.True(w.IsVisible);
            };
        });
        Assert.True(stopped);

        await Assert.ThrowsAsync<IOException>(() =>
            App.Views.BlockingWorkWindow.RunAsync(null, "見出し", "説明", (_, _) => throw new IOException("失敗"), OffScreen));
    });

    private sealed class Dialogs : IDialogService
    {
        public bool Answer { get; set; }
        public int Asked { get; private set; }
        public IReadOnlyList<string> Details { get; private set; } = [];
        public string? PickFolder(string title) => null;
        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;
        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Asked++;
            Details = details;
            return Answer;
        }
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;
        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    /// <summary>その場で知らせる（Progress&lt;T&gt; は後回しにする）。</summary>
    private sealed class Direct<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private sealed class FakeShell : IShellThumbnailProvider
    {
        public RawImage? GetThumbnail(string fullPath, int size, bool iconOnly) => null;
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly DataCleanupTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void Window_ClosesWhenTheWorkIsDone_AndAsksToStopFirst() => _tests.Window_ClosesWhenTheWorkIsDone_AndAsksToStopFirst();
    }
}
