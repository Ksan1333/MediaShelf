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
        Assert.Equal(Availability.Missing, works[@"作品\data\b.mp4"].Availability); // お気に入りは消さない
        Assert.Equal(Availability.Missing, works[@"作品\data\c.mp4"].Availability); // 手で直した値も消さない
        Assert.Equal(Availability.Missing, works["作品X.mp4"].Availability); // 名前が似ているだけの別の場所
        Assert.Equal(3, summary.Missing);
        Assert.Equal(Availability.Online, works["作品"].Availability);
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
        Assert.Equal(17, database.SchemaVersion);
    }
}
