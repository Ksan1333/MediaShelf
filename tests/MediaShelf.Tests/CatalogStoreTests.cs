using System.IO;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;

namespace MediaShelf.Tests;

public sealed class CatalogStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly string _rootId;

    public CatalogStoreTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _rootId = _store.AddRoot(new VolumeInfo("vol-1", 1, "TEST", @"X:\"), "lib", "lib").Id;
    }

    public void Dispose() => _temp.Dispose();

    private static WorkCandidate Video(string path, string? title = null, long size = 100) =>
        new(path, WorkUnit.File, MediaKind.Video, title ?? Path.GetFileNameWithoutExtension(path), "動画ファイル", false,
            [new CandidateAsset(path, size, new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc), AssetRole.Video, 0)]);

    /// <summary>
    /// 開いている DB のつなぎ（2026-11-22。「DB が使用中」で書けなかったとき、何が開いたままかを crash.log に残す）。
    /// 開いた処理の名前・スレッド・開いている秒数。決めた長さより短いもの・閉じたものは出さない。
    /// </summary>
    [Fact]
    public void DescribeOpenConnections_ListsOnlyConnectionsOpenLongerThanTheLimit()
    {
        var database = new CatalogDatabase(_temp.Combine("open", "library.db"));
        database.Migrate();
        Assert.Empty(database.DescribeOpenConnections(TimeSpan.Zero)); // 移行で開いたつなぎは閉じている

        using (database.Open("走査の代わり"))
        {
            var open = Assert.Single(database.DescribeOpenConnections(TimeSpan.Zero));
            Assert.StartsWith($"走査の代わり（スレッド {Environment.CurrentManagedThreadId}・この処理・", open);
            Assert.EndsWith(" 秒）", open);
            Assert.Empty(database.DescribeOpenConnections(TimeSpan.FromMinutes(1)));
            string? other = null;
            var thread = new Thread(() => other = database.DescribeOpenConnections(TimeSpan.Zero).Single());
            thread.Start();
            thread.Join();
            Assert.StartsWith($"走査の代わり（スレッド {Environment.CurrentManagedThreadId}・", other);
            Assert.DoesNotContain("この処理", other); // 別のスレッドから見ると、開いた処理のスレッドだけ
        }
        Assert.Empty(database.DescribeOpenConnections(TimeSpan.Zero));
    }

    [Fact]
    public void Rescan_KeepsIdsAndDoesNotDuplicate()
    {
        _store.ApplyScan(_rootId, [Video(@"a.mp4"), Video(@"b.mp4")], [], DateTime.UtcNow);
        var first = _store.ListWorks().ToDictionary(w => w.SourcePath, w => w.Id);

        var summary = _store.ApplyScan(_rootId, [Video(@"A.MP4"), Video(@"b.mp4")], [], DateTime.UtcNow);
        var second = _store.ListWorks();

        Assert.Equal(2, second.Count);
        Assert.Equal(0, summary.Added);
        Assert.Equal(first["a.mp4"], second.Single(w => w.SourcePath == "A.MP4").Id);
    }

    [Fact]
    public void ManualTitleAndKind_SurviveRescan()
    {
        _store.ApplyScan(_rootId, [Video(@"a.mp4")], [], DateTime.UtcNow);
        var id = Assert.Single(_store.ListWorks()).Id;
        _store.SetTitleManually(id, "手動タイトル");
        _store.SetKindManually(id, MediaKind.Audio);

        _store.ApplyScan(_rootId, [Video(@"a.mp4", "自動タイトル", size: 200)], [], DateTime.UtcNow);

        var work = Assert.Single(_store.ListWorks());
        Assert.Equal(("手動タイトル", MediaKind.Audio, 200L), (work.Title, work.Kind, work.SizeBytes));
    }

    [Fact]
    public void Vanished_IsMarkedMissing_NotDeleted_AndComesBack()
    {
        _store.ApplyScan(_rootId, [Video(@"a.mp4"), Video(@"b.mp4")], [], DateTime.UtcNow);

        var summary = _store.ApplyScan(_rootId, [Video(@"a.mp4")], [], DateTime.UtcNow);
        Assert.Equal(1, summary.Missing);
        Assert.Equal(Availability.Missing, _store.ListWorks().Single(w => w.SourcePath == "b.mp4").Availability);

        _store.ApplyScan(_rootId, [Video(@"a.mp4"), Video(@"b.mp4")], [], DateTime.UtcNow);
        Assert.All(_store.ListWorks(), w => Assert.Equal(Availability.Online, w.Availability));
    }

    [Fact]
    public void WorksMergedIntoAFolderWork_AreRemoved_UnlessTheUserMarkedThem()
    {
        // 規則の変更で「作品\data\voice\A_01.mp3」などが 1 つずつの作品から「作品」フォルダーの中身になった
        _store.ApplyScan(_rootId, [Video(@"作品\data\a.mp4"), Video(@"作品\data\b.mp4"), Video(@"作品\data\c.mp4"), Video(@"作品X.mp4")], [], DateTime.UtcNow);
        var old = _store.ListWorks().ToDictionary(w => w.SourcePath);
        _store.SetFavorite([old[@"作品\data\b.mp4"].Id], true);
        _store.SetTitleManually(old[@"作品\data\c.mp4"].Id, "手で直した");
        var folder = new WorkCandidate("作品", WorkUnit.Folder, MediaKind.Video, "作品", "フォルダー", false,
            [.. new[] { "a", "b", "c" }.Select((n, i) => new CandidateAsset($@"作品\data\{n}.mp4", 100, DateTime.UtcNow, AssetRole.Video, i))]);

        var summary = _store.ApplyScan(_rootId, [folder], [], DateTime.UtcNow);

        var works = _store.ListWorks().ToDictionary(w => w.SourcePath);
        Assert.False(works.ContainsKey(@"作品\data\a.mp4")); // ファイルはあるので「見つからない」にせず外す
        Assert.False(works.ContainsKey(@"作品\data\b.mp4")); // v0.55.0: お気に入りは新しい作品に引き継いで外す（設計 §6.3 の 5）
        Assert.True(works["作品"].IsFavorite);
        Assert.Equal(Availability.Missing, works[@"作品\data\c.mp4"].Availability); // 手で直した値も消さない
        Assert.Equal(Availability.Missing, works["作品X.mp4"].Availability); // 名前が似ているだけの別の場所
        Assert.Equal(2, summary.Missing);
        Assert.Equal(Availability.Online, works["作品"].Availability);
    }

    /// <summary>1 つの作品が 1 つに置き換わったら（まとめ方が変わった）、続き・しおり・遊んだ時間も付いていく。</summary>
    [Fact]
    public void OneWorkReplacedByOne_KeepsWhereYouWere()
    {
        _store.ApplyScan(_rootId, [Video(@"作品\a.mp4")], [], DateTime.UtcNow);
        var old = Assert.Single(_store.ListWorks()).Id;
        _store.SaveProgress(old, 7, 12_000);
        _store.SetBookmark(old, 3, true);
        _store.AddPlayTime(old, TimeSpan.FromMinutes(5));

        _store.ApplyScan(_rootId, [new WorkCandidate("作品", WorkUnit.Folder, MediaKind.Video, "作品", "フォルダー", false,
            [new CandidateAsset(@"作品\a.mp4", 100, DateTime.UtcNow, AssetRole.Video, 0)])], [], DateTime.UtcNow);

        var work = Assert.Single(_store.ListWorks());
        Assert.NotEqual(old, work.Id);
        Assert.Equal((7, 12_000L), (_store.GetProgress(work.Id)?.Page, _store.GetProgress(work.Id)?.PositionMs));
        Assert.Equal([3], _store.GetBookmarks(work.Id));
        Assert.Equal(TimeSpan.FromMinutes(5), work.PlayTime);
    }

    /// <summary>いくつかの作品が 1 つにまとまると、しおりはページの数え方が変わるので引き継げない。消さずに元の作品に残し、戻したら使える。</summary>
    [Fact]
    public void WorksMergedIntoOne_KeepTheirBookmarks()
    {
        _store.ApplyScan(_rootId, [Video(@"作品\a.mp4"), Video(@"作品\b.mp4")], [], DateTime.UtcNow);
        var old = _store.ListWorks().Single(w => w.SourcePath == @"作品\b.mp4").Id;
        _store.SetBookmark(old, 3, true);

        _store.ApplyScan(_rootId, [new WorkCandidate("作品", WorkUnit.Folder, MediaKind.Video, "作品", "フォルダー", false,
            [.. new[] { "a", "b" }.Select((n, i) => new CandidateAsset($@"作品\{n}.mp4", 100, DateTime.UtcNow, AssetRole.Video, i))])], [], DateTime.UtcNow);
        Assert.Equal(Availability.Missing, _store.ListWorks().Single(w => w.Id == old).Availability);

        _store.ApplyScan(_rootId, [Video(@"作品\a.mp4"), Video(@"作品\b.mp4")], [], DateTime.UtcNow);
        Assert.Equal(Availability.Online, _store.ListWorks().Single(w => w.Id == old).Availability);
        Assert.Equal([3], _store.GetBookmarks(old));
    }

    /// <summary>名前を変えた先に、前に消えたフォルダーの設定が残っていても止まらない。</summary>
    [Fact]
    public void FolderSettings_MoveOntoALeftover_AndMergeVolumesStays()
    {
        _store.SetFolderSetting(new(_rootId, "新しい", null, AgeRating.General));
        _store.SetFolderSetting(new(_rootId, "前の", null, AgeRating.R18, MergeVolumes: true));
        _store.RelocateFolderSettings(_rootId, "前の", "新しい");
        var setting = Assert.Single(_store.GetFolderSettings());
        Assert.Equal(("新しい", AgeRating.R18, true), (setting.RelativePath, setting.AgeRating, setting.MergeVolumes));

        _store.SetFolderSetting(new(_rootId, "巻だけ", null, null, MergeVolumes: true));
        _store.DeleteFolderFormat("ない形式"); // ほかの設定まで消さない
        Assert.Equal(2, _store.GetFolderSettings().Count);
    }

    /// <summary>★評価・色ラベル（2026-11-22）: 読み書きでき、作品がまとまっても引き継ぎ、付けた作品は見つからなくても消さない。</summary>
    [Fact]
    public void RatingAndColorLabel_AreStored_CarriedOver_AndKept()
    {
        _store.ApplyScan(_rootId, [Video(@"作品\data\a.mp4"), Video(@"作品\data\b.mp4"), Video(@"単体.mp4")], [], DateTime.UtcNow);
        var old = _store.ListWorks().ToDictionary(w => w.SourcePath);
        _store.SetRating([old[@"作品\data\a.mp4"].Id], 2);
        _store.SetRating([old[@"作品\data\b.mp4"].Id], 4);
        _store.SetColorLabel([old[@"作品\data\b.mp4"].Id], ColorLabel.Green);
        _store.SetRating([old["単体.mp4"].Id], 9); // 5 までにそろえる
        _store.SetColorLabel([old["単体.mp4"].Id], ColorLabel.Purple);
        Assert.Equal(5, _store.ListWorks().Single(w => w.SourcePath == "単体.mp4").Rating);
        Assert.Equal(ColorLabel.Purple, _store.ListWorks().Single(w => w.SourcePath == "単体.mp4").ColorLabel);

        var folder = new WorkCandidate("作品", WorkUnit.Folder, MediaKind.Video, "作品", "フォルダー", false,
            [.. new[] { "a", "b" }.Select((n, i) => new CandidateAsset($@"作品\data\{n}.mp4", 100, DateTime.UtcNow, AssetRole.Video, i))]);
        _store.ApplyScan(_rootId, [folder], [], DateTime.UtcNow); // 単体.mp4 は見つからなくなる

        var works = _store.ListWorks().ToDictionary(w => w.SourcePath);
        Assert.False(works.ContainsKey(@"作品\data\a.mp4"));
        Assert.Equal(4, works["作品"].Rating); // 高いほう
        Assert.Equal(ColorLabel.Green, works["作品"].ColorLabel);
        Assert.Equal(Availability.Missing, works["単体.mp4"].Availability); // 評価を付けた作品は消さない

        _store.SetColorLabel([works["作品"].Id], ColorLabel.None);
        _store.SetRating([works["作品"].Id], 0);
        var cleared = _store.ListWorks().Single(w => w.SourcePath == "作品");
        Assert.Equal((0, ColorLabel.None), (cleared.Rating, cleared.ColorLabel));
    }

    private static WorkCandidate Bundle(string path, WorkUnit unit, params string[] files) =>
        new(path, unit, MediaKind.Manga, path, "束", false,
            [.. files.Select((f, i) => new CandidateAsset(f, 100, DateTime.UtcNow, AssetRole.Image, i))]);

    [Fact]
    public void FolderWorkSplitIntoFiles_IsRemoved()
    {
        // 逆向き: フォルダーの作品が中の 1 つずつの作品に分かれた（音楽フォルダーにした など）
        _store.ApplyScan(_rootId, [Bundle("集", WorkUnit.Folder, @"集\a.mp4", @"集\b.mp4"), Bundle("集X", WorkUnit.Folder, @"集X\c.mp4")], [], DateTime.UtcNow);

        _store.ApplyScan(_rootId, [Video(@"集\a.mp4"), Video(@"集\b.mp4")], [], DateTime.UtcNow);

        var works = _store.ListWorks().ToDictionary(w => w.SourcePath);
        Assert.False(works.ContainsKey("集"));
        Assert.Equal(Availability.Missing, works["集X"].Availability); // 名前が似ているだけの別の場所
    }

    /// <summary>何枚かある投稿は、覚えているのが 1 枚目の場所だけでも、まとめた作品が見つかる。フォルダーの作品の中のファイルは、その作品のものとは言えない。</summary>
    [Fact]
    public void FindWorkOfFile_FindsTheWork_OfOneFileOrOfAPost()
    {
        _store.ApplyScan(_rootId, [Bundle(@"投稿\束", WorkUnit.Group, @"投稿\p0.png", @"投稿\p1.png"), Bundle(@"本", WorkUnit.Folder, @"本\1.png", @"本\2.png"), Video(@"別\q.mp4")], [], DateTime.UtcNow);
        string? Found(string path) => _store.FindWorkOfFile(_rootId, path) is { } id ? _store.ListWorks().Single(w => w.Id == id).SourcePath : null;
        Assert.Equal([@"投稿\束", @"投稿\束", null, @"別\q.mp4", null], new[] { @"投稿\p0.png", @"投稿\P1.png", @"本\1.png", @"別\q.mp4", @"ない.png" }.Select(Found));
    }

    [Fact]
    public void FilesJoinedIntoAGroup_AndGroupSplitBack_AreRemoved()
    {
        // ファイルの束（v0.44.0）: 1 つずつだったファイルが束の作品に入った
        _store.ApplyScan(_rootId, [Video(@"投稿\p1.png"), Video(@"投稿\p2.png"), Video(@"別\q.png")], [], DateTime.UtcNow);
        _store.ApplyScan(_rootId, [Bundle(@"投稿\束", WorkUnit.Group, @"投稿\p1.png", @"投稿\p2.png"), Video(@"別\q.png")], [], DateTime.UtcNow);

        var works = _store.ListWorks().ToDictionary(w => w.SourcePath);
        Assert.False(works.ContainsKey(@"投稿\p1.png"));
        Assert.False(works.ContainsKey(@"投稿\p2.png"));
        Assert.Equal(Availability.Online, works[@"別\q.png"].Availability);

        // 逆向き: 束の作品が 1 つずつの作品に分かれた（形式をやめた など）
        _store.ApplyScan(_rootId, [Video(@"投稿\p1.png"), Video(@"投稿\p2.png"), Video(@"別\q.png")], [], DateTime.UtcNow);
        Assert.DoesNotContain(_store.ListWorks(), w => w.SourcePath == @"投稿\束");
    }

    [Fact]
    public void Rescan_OfALargeRootWithManyMissingWorks_IsFast()
    {
        // v0.53.3: 外す作品を探す SQL が「見えなかった作品 × ルートの全作品」を突き合わせていて、
        // 数万件のルートで走査が何十分も終わらず、その間 AI のタグなどの保存も待たされていた
        var all = Enumerable.Range(0, 20_000).Select(i => Video($@"d{i % 200}\f{i}.mp4")).ToList();
        _store.ApplyScan(_rootId, all, [], DateTime.UtcNow);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        var summary = _store.ApplyScan(_rootId, all.Take(15_000).ToList(), [], DateTime.UtcNow);
        watch.Stop();

        Assert.Equal(5_000, summary.Missing);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30), $"走査の保存に {watch.Elapsed.TotalSeconds:N1} 秒かかった");
    }

    [Fact]
    public void UnreadableFolder_DoesNotMarkWorksMissing()
    {
        _store.ApplyScan(_rootId, [Video(@"locked\a.mp4"), Video(@"open\b.mp4")], [], DateTime.UtcNow);

        _store.ApplyScan(_rootId, [], [new ScanIssue("locked", ScanIssueCodes.DirectoryUnreadable, "denied")], DateTime.UtcNow, ["locked"]);

        var works = _store.ListWorks();
        Assert.Equal(Availability.Online, works.Single(w => w.SourcePath == @"locked\a.mp4").Availability);
        Assert.Equal(Availability.Missing, works.Single(w => w.SourcePath == @"open\b.mp4").Availability);
    }

    [Fact]
    public void WorkAssets_AreReplacedOnRescan()
    {
        var withSub = Video(@"a.mp4") with
        {
            Assets = [.. Video(@"a.mp4").Assets, new CandidateAsset(@"a.srt", 1, DateTime.UtcNow, AssetRole.Subtitle, 1)],
        };
        _store.ApplyScan(_rootId, [withSub], [], DateTime.UtcNow);
        var id = Assert.Single(_store.ListWorks()).Id;
        Assert.Equal(2, _store.GetWorkAssets(id).Count);

        _store.ApplyScan(_rootId, [Video(@"a.mp4")], [], DateTime.UtcNow);
        Assert.Equal(AssetRole.Video, Assert.Single(_store.GetWorkAssets(id)).Role);
    }

    [Fact]
    public void ThumbnailSource_IsStoredAndUpdated()
    {
        _store.ApplyScan(_rootId, [Video(@"a.mp4") with { ThumbnailPath = "a.mp4", ThumbnailMode = ThumbnailMode.Shell }], [], DateTime.UtcNow);
        var first = Assert.Single(_store.ListWorks());
        Assert.Equal(("a.mp4", ThumbnailMode.Shell), (first.ThumbnailPath, first.ThumbnailMode));

        _store.ApplyScan(_rootId, [Video(@"a.mp4") with { ThumbnailPath = "a.jpg", ThumbnailMode = ThumbnailMode.Image }], [], DateTime.UtcNow);
        var second = Assert.Single(_store.ListWorks());
        Assert.Equal(("a.jpg", ThumbnailMode.Image), (second.ThumbnailPath, second.ThumbnailMode));
        Assert.True(second.UpdatedAt >= first.UpdatedAt);
    }

    [Fact]
    public void Facts_AreReplacedOnRescan_ButManualValuesSurvive()
    {
        WorkCandidate WithFacts(params NameFact[] facts) => Video(@"a.mp4") with { Facts = facts };
        _store.ApplyScan(_rootId, [WithFacts(new(NameFields.Author, "自動", "P5"), new(NameFields.Date, "2024-01-01", "P8"))], [], DateTime.UtcNow);
        var id = Assert.Single(_store.ListWorks()).Id;
        Assert.Equal(["自動", "2024-01-01"], Assert.Single(_store.ListWorks()).Facts.Select(f => f.Value));

        _store.SetFactsManually(id, NameFields.Author, ["手動の作者"]);
        _store.ApplyScan(_rootId, [WithFacts(new(NameFields.Author, "別の自動", "P5"), new(NameFields.Date, "2025-02-02", "P8"))], [], DateTime.UtcNow);

        var facts = Assert.Single(_store.ListWorks()).Facts;
        Assert.Equal(["手動の作者"], facts.Where(f => f.Field == NameFields.Author).Select(f => f.Value));
        Assert.Equal(NameFields.ManualPattern, facts.Single(f => f.Field == NameFields.Author).Pattern);
        Assert.Equal(["2025-02-02"], facts.Where(f => f.Field == NameFields.Date).Select(f => f.Value));
    }

    [Fact]
    public void NamingPatterns_AreStored()
    {
        _store.SetBuiltinPatternEnabled("P5", false);
        _store.SetBuiltinPatternEnabled("P10", false);
        _store.SetBuiltinPatternEnabled("P10", true);
        _store.AddUserPattern("配信", "^(?<author>.+?)】");

        var (disabled, user) = _store.GetNamingPatterns();
        Assert.Equal(["P5"], disabled);
        Assert.Equal(("配信", "^(?<author>.+?)】", true), (Assert.Single(user).Name, user[0].Regex, user[0].Enabled));
    }

    [Fact]
    public void Bookmarks_AreStoredInOrder_AndIgnoreUnknownWorks()
    {
        _store.ApplyScan(_rootId, [Video(@"a.mp4")], [], DateTime.UtcNow);
        var id = Assert.Single(_store.ListWorks()).Id;
        _store.SetBookmark(id, 9, true);
        _store.SetBookmark(id, 2, true);
        _store.SetBookmark(id, 2, true);
        Assert.Equal([2, 9], _store.GetBookmarks(id));

        _store.SetBookmark(id, 9, false);
        _store.SetBookmark("no-such-work", 1, true);
        Assert.Equal([2], _store.GetBookmarks(id));
        Assert.Empty(_store.GetBookmarks("no-such-work"));
    }

    [Fact]
    public void Volume_IsKeyedByGuid()
    {
        var a = _store.UpsertVolume(new VolumeInfo("vol-1", 1, "TEST", @"Y:\"));
        Assert.Equal(@"Y:\", Assert.Single(_store.GetRoots()).LastMountPath);
        Assert.Equal(a, _store.UpsertVolume(new VolumeInfo("vol-1", 1, "RENAMED", @"Z:\")));
    }
}

public sealed class CatalogDatabaseTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Migrate_FromSeveralAtOnce_RunsOneAtATime()
    {
        // 2026-11-15: 版を上げる途中でもう一度起動すると、2 つ目が「attempt to write a readonly database」で落ちていた
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);"]).Migrate();
        string[] migrations = ["CREATE TABLE t1 (x INTEGER);", "CREATE TABLE t2 (y INTEGER);",
            "CREATE TABLE t3 (z INTEGER); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 20000) INSERT INTO t3 SELECT i FROM n;"];
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var threads = Enumerable.Range(0, 4).Select(_ => new Thread(() =>
        {
            try { new CatalogDatabase(path, migrations).Migrate(); }
            catch (Exception ex) { errors.Add(ex); }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Empty(errors);
        Assert.Single(Directory.GetFiles(_temp.Path, "library.db.v1.*.bak")); // 複製も 1 回だけ
        Assert.NotEqual(CatalogDatabase.MigrationMutexName(path), CatalogDatabase.MigrationMutexName(_temp.Combine("other.db")));
        Assert.Equal(CatalogDatabase.MigrationMutexName(path), CatalogDatabase.MigrationMutexName(path.ToUpperInvariant()));
    }

    [Fact]
    public void Migrate_IsIdempotent_AndBacksUpBeforeUpgrade()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);"]).Migrate();
        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);"]).Migrate();
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.bak"));

        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);", "CREATE TABLE t2 (y INTEGER);"]).Migrate();

        var backup = Assert.Single(Directory.GetFiles(_temp.Path, "library.db.v1.*.bak"));
        Assert.True(new FileInfo(backup).Length > 0);
    }

    [Fact]
    public void Migrate_KeepsOnlyNewestBackups()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);"]).Migrate();
        // 前の版で作った複製（古い順）と、手で置いた複製
        foreach (var name in new[] { "library.db.v1.20261001000000.bak", "library.db.v2.20261002000000.bak", "library.db.v3.20261003000000.bak", "library.db.before-photo-tags.bak" })
            File.WriteAllText(_temp.Combine(name), "old");

        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);", "CREATE TABLE t2 (y INTEGER);"]).Migrate();

        // 日時の新しい 2 つ（いま作った v1 の複製と v3）が残る。古い v1・v2 は消し、形の違うものは残す
        var left = Directory.GetFiles(_temp.Path, "*.bak").Select(Path.GetFileName).ToArray();
        Assert.Equal(3, left.Length);
        Assert.Contains("library.db.before-photo-tags.bak", left);
        Assert.Contains("library.db.v3.20261003000000.bak", left);
        Assert.Single(left, n => n!.StartsWith("library.db.v1.", StringComparison.Ordinal) && n != "library.db.v1.20261001000000.bak");
    }

    [Fact]
    public void Migrate_PutsBackupsInTheBackupDirectory_AndMovesOldOnes()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);"]).Migrate();
        File.WriteAllText(_temp.Combine("library.db.v1.20261001000000.bak"), "old");
        File.WriteAllText(_temp.Combine("library.db.before-photo-tags.bak"), "hand");
        var backups = _temp.Combine("hub-backups", "mediashelf", "app-backups");

        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);", "CREATE TABLE t2 (y INTEGER);"]) { BackupDirectory = backups }.Migrate();

        // 前の複製は新しい置き場へ移り、今回の複製もそこに作る。手で置いたものは動かさない
        Assert.Equal(["library.db.before-photo-tags.bak"], Directory.GetFiles(_temp.Path, "*.bak").Select(Path.GetFileName));
        var moved = Directory.GetFiles(backups, "*.bak").Select(Path.GetFileName).ToArray();
        Assert.Equal(2, moved.Length);
        Assert.Contains("library.db.v1.20261001000000.bak", moved);
    }

    // ---- 版を上げている間の進み具合と中止（2026-11-22 ユーザー指摘「なんか起動しないんだけど」）----

    /// <summary>移す段（1 つ目は 5 万行を入れて、複製が何回かに分かれる大きさにする）。</summary>
    private static readonly string[] ProgressMigrations =
    [
        "CREATE TABLE t1 (x INTEGER, s TEXT); WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 50000) INSERT INTO t1 SELECT i, printf('%0200d', i) FROM n;",
        "CREATE TABLE t2 (y INTEGER);",
        "CREATE TABLE t3 (z INTEGER);",
    ];

    [Fact]
    public void Migrate_ReportsTheBackupCopy_ThenTheUpgrade()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ProgressMigrations[..1]).Migrate();
        var reports = new List<MigrationProgress>();

        new CatalogDatabase(path, ProgressMigrations).Migrate(new SyncProgress<MigrationProgress>(reports.Add));

        // 準備（WAL を書き戻す）→ 複製（バイト）→ 移す段（2 つ）の順。どれも版 1 → 3
        Assert.Equal((MigrationStage.BackingUp, 0L, 0L), (reports[0].Stage, reports[0].Done, reports[0].Total));
        Assert.Equal(_temp.Path, reports[0].BackupDirectory);
        var copy = reports.Where(r => r.Stage == MigrationStage.BackingUp && r.Total > 0).ToList();
        var backup = Assert.Single(Directory.GetFiles(_temp.Path, "library.db.v1.*.bak"));
        Assert.True(copy.Count >= 3, $"複製の知らせが {copy.Count} 回"); // 写し始め・途中・写し終わり
        Assert.Equal(0, copy[0].Done);
        Assert.All(copy, r => Assert.Equal(new FileInfo(backup).Length, r.Total));
        Assert.Equal(copy[^1].Total, copy[^1].Done);
        Assert.Equal(copy.Select(r => r.Done).Order(), copy.Select(r => r.Done));
        Assert.Equal([(0L, 2L), (1L, 2L)], reports.Where(r => r.Stage == MigrationStage.Upgrading).Select(r => (r.Done, r.Total)));
        Assert.Equal(MigrationStage.Upgrading, reports[^1].Stage);
        Assert.All(reports, r => Assert.Equal((1, 3), (r.FromVersion, r.ToVersion)));
        // 複製は移す前の DB（版 1・5 万行）そのもので、写している途中の名前は残らない
        Assert.Equal((1L, 50000L), ReadVersionAndRows(backup));
        Assert.Empty(Directory.GetFiles(_temp.Path, "*" + CatalogDatabase.CopyingSuffix));
        Assert.Equal(3L, ReadVersionAndRows(path).Version);
    }

    [Fact]
    public void Migrate_NewDatabaseOrUpToDate_ReportsNothing()
    {
        var path = _temp.Combine("library.db");
        var reports = new List<MigrationProgress>();
        new CatalogDatabase(path, ProgressMigrations).Migrate(new SyncProgress<MigrationProgress>(reports.Add)); // 新しい DB（複製しない）
        new CatalogDatabase(path, ProgressMigrations).Migrate(new SyncProgress<MigrationProgress>(reports.Add)); // 上げなくてよい
        Assert.Empty(reports);
    }

    [Fact]
    public void Migrate_StoppedWhileCopying_LeavesTheDatabaseAsItWas()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ProgressMigrations[..1]).Migrate();
        using var cancel = new CancellationTokenSource();
        var progress = new SyncProgress<MigrationProgress>(p =>
        {
            if (p.Stage == MigrationStage.BackingUp && p.Done > 0)
                cancel.Cancel(); // 写している途中で「やめて閉じる」
        });

        Assert.Throws<OperationCanceledException>(() => new CatalogDatabase(path, ProgressMigrations).Migrate(progress, cancel.Token));

        // DB は版 1 のまま、半端な複製は残さない
        Assert.Equal((1L, 50000L), ReadVersionAndRows(path));
        Assert.Empty(Directory.GetFiles(_temp.Path, "*.bak*"));
        // 次の起動では、もう一度複製を取ってから上げる
        new CatalogDatabase(path, ProgressMigrations).Migrate();
        Assert.Equal(3L, ReadVersionAndRows(path).Version);
        Assert.Single(Directory.GetFiles(_temp.Path, "library.db.v1.*.bak"));
    }

    [Fact]
    public void Migrate_RemovesAHalfCopyLeftByAnEarlierStart()
    {
        // 前の起動が複製を写す途中で終わった（落ちた・終わらされた）
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ProgressMigrations[..1]).Migrate();
        File.WriteAllText(_temp.Combine("library.db.v1.20261001000000.bak" + CatalogDatabase.CopyingSuffix), "途中まで");
        File.WriteAllText(_temp.Combine("other.db.v1.20261001000000.bak" + CatalogDatabase.CopyingSuffix), "ほかの DB"); // ほかの DB のものは消さない

        new CatalogDatabase(path, ProgressMigrations).Migrate();

        Assert.Equal(["other.db.v1.20261001000000.bak" + CatalogDatabase.CopyingSuffix],
            Directory.GetFiles(_temp.Path, "*" + CatalogDatabase.CopyingSuffix).Select(Path.GetFileName));
        Assert.Single(Directory.GetFiles(_temp.Path, "library.db.v1.*.bak"));
    }

    [Fact]
    public void Migrate_WaitsForAnotherMigration_AndCanBeStoppedWhileWaiting()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ProgressMigrations[..1]).Migrate();
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        // ほかの MediaShelf が同じ DB を移している（移す処理のミューテックスを持っている）
        var other = new Thread(() =>
        {
            using var mutex = new Mutex(false, CatalogDatabase.MigrationMutexName(path));
            mutex.WaitOne();
            held.Set();
            release.Wait();
            mutex.ReleaseMutex();
        });
        other.Start();
        held.Wait();
        try
        {
            // 待っている間に「やめて閉じる」: DB は変えない
            using (var cancel = new CancellationTokenSource())
            {
                var stopped = new SyncProgress<MigrationProgress>(p =>
                {
                    if (p.Stage == MigrationStage.Waiting)
                        cancel.Cancel();
                });
                Assert.Throws<OperationCanceledException>(() => new CatalogDatabase(path, ProgressMigrations).Migrate(stopped, cancel.Token));
            }
            Assert.Equal(1L, ReadVersionAndRows(path).Version);

            // 待ち続ければ、移し終わったあとで上げる
            var reports = new System.Collections.Concurrent.ConcurrentQueue<MigrationProgress>();
            Exception? failed = null;
            var waiting = new Thread(() =>
            {
                try { new CatalogDatabase(path, ProgressMigrations).Migrate(new SyncProgress<MigrationProgress>(reports.Enqueue)); }
                catch (Exception ex) { failed = ex; }
            });
            waiting.Start();
            Assert.True(SpinWait.SpinUntil(() => !reports.IsEmpty, TimeSpan.FromSeconds(10)));
            Assert.Equal(MigrationStage.Waiting, Assert.Single(reports).Stage);
            Assert.True(waiting.IsAlive);
            release.Set();
            Assert.True(waiting.Join(TimeSpan.FromSeconds(30)));
            Assert.Null(failed);
            Assert.Equal(3L, ReadVersionAndRows(path).Version);
            Assert.Equal([MigrationStage.Waiting, MigrationStage.BackingUp, MigrationStage.Upgrading], reports.Select(r => r.Stage).Distinct());
        }
        finally
        {
            release.Set();
            other.Join();
        }
    }

    private static (long Version, long Rows) ReadVersionAndRows(string databasePath)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = databasePath, Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var version = connection.CreateCommand();
        version.CommandText = "PRAGMA user_version;";
        using var rows = connection.CreateCommand();
        rows.CommandText = "SELECT COUNT(*) FROM t1;";
        return ((long)version.ExecuteScalar()!, (long)rows.ExecuteScalar()!);
    }

    /// <summary>知らせを呼んだスレッドですぐ受け取る（Progress&lt;T&gt; は別のスレッドで遅れて受け取る）。</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    [Fact]
    public void Migrate_RefusesNewerSchema()
    {
        var path = _temp.Combine("library.db");
        new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);", "CREATE TABLE t2 (y INTEGER);"]).Migrate();
        Assert.Throws<InvalidOperationException>(() => new CatalogDatabase(path, ["CREATE TABLE t1 (x INTEGER);"]).Migrate());
    }

    [Fact]
    public void RealSchema_Migrates()
    {
        var database = new CatalogDatabase(_temp.Combine("library.db"));
        database.Migrate();
        Assert.Equal(46, database.SchemaVersion);
    }

    /// <summary>
    /// 2026-11-22（Schema v37）: ライブラリの外のファイルの AI の結果。ボリュームと相対パス（大文字・小文字と / は同じ場所）で残し、同じファイルは置き換える。
    /// フォルダーの直下・フォルダーの下（名前が前で同じ隣のフォルダーは入れない）・すべてを消せる。大きさと更新日時が読んだときのままかを見分ける。
    /// </summary>
    [Fact]
    public void FileAiResults_RoundTrip_AndRemoveByFolder()
    {
        var database = new CatalogDatabase(_temp.Combine("ai", "library.db"));
        database.Migrate();
        var store = new CatalogStore(database);
        var modified = new DateTime(2026, 11, 22, 1, 2, 3, DateTimeKind.Utc).AddTicks(1234567);
        Assert.False(store.HasFileAiResults());
        store.SaveFileAiResults([
            new FileAiResult("vol-x", @"架空\一.png", 10, modified, AgeRating.R18, [("長い髪", 0.9), ("笑顔", 0.65)]),
            new FileAiResult("vol-x", @"架空\下\二.png", 20, modified, AgeRating.General, []),
            new FileAiResult("vol-x", @"架空の別\三.png", 30, modified, AgeRating.R15, [("帽子", 0.7)]),
            new FileAiResult("", @"C:\架空\四.png", 40, modified, AgeRating.General, [("空", 0.8)]),
        ]);

        var one = Assert.Single(store.GetFileAiResultsIn("vol-x", "架空"));
        Assert.Equal(("vol-x", @"架空\一.png", 10L, AgeRating.R18), (one.VolumeId, one.Path, one.SizeBytes, one.Rating));
        Assert.Equal([("長い髪", 0.9), ("笑顔", 0.65)], one.Tags);
        Assert.True(one.Matches(10, modified) && one.Matches(10, modified.ToLocalTime()));
        Assert.False(one.Matches(11, modified) || one.Matches(10, modified.AddSeconds(1)));
        Assert.Empty(store.GetFileAiResultsIn("vol-y", "架空")); // ほかのボリューム
        Assert.Single(store.GetFileAiResults([("vol-x", "架空/下/二.PNG")]));
        Assert.Single(store.GetFileAiResultsIn("", @"c:\架空"));

        store.SaveFileAiResults([new FileAiResult("vol-x", @"架空\一.png", 11, modified, AgeRating.General, [])]);
        var replaced = Assert.Single(store.GetFileAiResultsIn("vol-x", "架空"));
        Assert.Equal((11L, AgeRating.General, 0), (replaced.SizeBytes, replaced.Rating, replaced.Tags.Count));
        Assert.Equal(4, store.GetFileAiPaths().Count);

        Assert.Equal(2, store.RemoveFileAiResultsUnder("vol-x", "架空")); // 「架空の別」は「架空」の下ではない
        Assert.Equal([@"C:\架空\四.png", @"架空の別\三.png"], store.GetFileAiPaths().Select(p => p.Path).Order(StringComparer.Ordinal));
        Assert.Equal(1, store.RemoveFileAiResults([("", @"c:\架空\四.png")]));
        Assert.True(store.HasFileAiResults());
        store.RelocateOutsideFiles([(("vol-x", "架空の別"), ("vol-y", "🍓島"))]);
        store.RelocateOutsideFiles([(("vol-y", "🍓島"), ("vol-y", @"上\新しい島"))]);
        store.RelocateOutsideFiles([(("vol-y", @"上\新しい島\三.png"), ("vol-y", @"上\新しい島\参.png"))]);
        Assert.Equal((@"上\新しい島\参.png", 30L), (Assert.Single(store.GetFileAiResultsIn("vol-y", @"上\新しい島")) is var moved ? moved.Path : "", moved.SizeBytes));
        Assert.Equal(1, store.RemoveAllFileAiResults());
        Assert.False(store.HasFileAiResults());
    }

    /// <summary>v0.81.0: v25 の DB（移動先プリセット・計画・タグの規則があった）を移すと、表と列が消える。</summary>
    [Fact]
    public void Migrate_V26_DropsMovePresetsPlansAndTagRules()
    {
        var path = _temp.Combine("old.db");
        new CatalogDatabase(path, Schema.Migrations.Take(25).ToList()).Migrate();
        using (var old = new CatalogDatabase(path, Schema.Migrations.Take(25).ToList()).Open())
            Assert.Equal(1L, CatalogDatabase.Scalar(old, "SELECT COUNT(*) FROM pragma_table_info('works') WHERE name = 'planned_preset';"));

        var database = new CatalogDatabase(path);
        database.Migrate();
        using var connection = database.Open();
        Assert.Equal(0L, CatalogDatabase.Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name IN ('move_presets', 'tag_move_rules');"));
        Assert.Equal(0L, CatalogDatabase.Scalar(connection, "SELECT COUNT(*) FROM pragma_table_info('works') WHERE name IN ('planned_preset', 'planned_at');"));
    }
}
