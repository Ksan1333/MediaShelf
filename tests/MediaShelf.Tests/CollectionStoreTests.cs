using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>コレクションと見た記録の DB（v42）。名前はすべて架空。</summary>
public sealed class CollectionStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;

    public CollectionStoreTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new(database);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var shelf = Directory.CreateDirectory(_temp.Combine("E", "絵")).FullName;
        foreach (var name in new[] { "a", "b", "c" })
            File.WriteAllText(Path.Combine(shelf, name + ".png"), name);
        _library = new(_store, volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(shelf);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private string[] WorkIds() => [.. _library.ListWorks().OrderBy(w => w.SourcePath, StringComparer.Ordinal).Select(w => w.Id)];

    [Fact]
    public void Items_KeepTheirOrderAndNotes_AndAreNotAddedTwice()
    {
        var works = WorkIds();
        var id = _store.CreateCollection(" 架空の旅 ");
        Assert.Equal(3, _store.AddToCollection(id, works));
        Assert.Equal(0, _store.AddToCollection(id, works));
        Assert.Equal(1, _store.AddFilesToCollection(id, [("vol-x", @"書類\しおり.pdf")]));
        Assert.Equal(0, _store.AddFilesToCollection(id, [("vol-x", @"書類\しおり.PDF")]));
        var items = _store.ListCollectionItems(id);
        _store.SetCollectionNote(items[0].Id, "初日");
        _store.ReorderCollection([.. items.Reverse().Select(i => i.Id)]);
        _store.RemoveFromCollection([items[1].Id]);
        Assert.Equal([(null, ""), (works[2], ""), (works[0], "初日")], _store.ListCollectionItems(id).Select(i => (i.WorkId, i.Note)));
        var summary = Assert.Single(_store.ListCollections());
        Assert.Equal(("架空の旅", 3, false), (summary.Name, summary.Count, summary.IsLocked));
        _store.DeleteCollection(id);
        Assert.Empty(_store.ListCollections());
        Assert.Equal(3, WorkIds().Length); // 作品は残る
    }

    [Fact]
    public void Details_AndRule_RoundTrip()
    {
        var rule = new CollectionRule(["架空"], [], [], new(2024, 7, 1), new(2024, 7, 31), 3);
        var id = _store.CreateCollection("条件");
        _store.UpdateCollection(id, "条件", "説明", null, new(2024, 7, 12), new(2024, 7, 15), rule);
        var read = Assert.Single(_store.ListCollections());
        Assert.Equal(("説明", new DateOnly(2024, 7, 12), new DateOnly(2024, 7, 15)), (read.Description, read.From!.Value, read.To!.Value));
        Assert.Equal((rule.From, rule.MinRating, "架空"), (read.Rule!.From, read.Rule.MinRating, Assert.Single(read.Rule.Tags)));
    }

    [Fact]
    public void ViewEvents_AreWrittenOnlyForKnownWorks_AndCanBeCleared()
    {
        _store.AddViewEvent(new(WorkIds()[0], DateTime.UtcNow, 90, ViewKind.Read, 12, true));
        _store.AddViewEvent(new("ない作品", DateTime.UtcNow, 90, ViewKind.Watch));
        Assert.Equal(1, _store.CountViewEvents());
        _store.ClearViewEvents();
        Assert.Equal(0, _store.CountViewEvents());
    }
}
