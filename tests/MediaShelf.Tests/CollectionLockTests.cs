using System.IO;
using MediaShelf.App.Services;
using MediaShelf.Core.Catalog;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>鍵付きのコレクション（docs/design/features/collections.md の C）。名前はすべて架空。</summary>
public sealed class CollectionLockTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly string _shelf;

    public CollectionLockTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _store = new(database);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _shelf = Directory.CreateDirectory(_temp.Combine("E", "絵")).FullName;
        foreach (var name in new[] { "a", "b", "c" })
            File.WriteAllText(Path.Combine(_shelf, name + ".png"), name);
        _library = new(_store, volumes, new DirectoryWalker(new ZipInspector()));
        _library.AddRoot(_shelf);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private WorkSummary Work(string name) => _library.ListWorks().Single(w => w.SourcePath == name + ".png");

    private string[] Shown() => [.. _library.WithoutLocked(_library.ListWorks()).Select(w => Path.GetFileNameWithoutExtension(w.SourcePath)).Order(StringComparer.Ordinal)];

    [Fact]
    public void LockedIds_AreFound_EvenInAListThatAlreadyLeftThemOut()
    {
        Assert.Null(_library.SetTagsForWorks([Work("a")], ["ひみつ"], []));
        var byRule = _library.CreateCollection("条件", new CollectionRule(["ひみつ"], [], []));
        var byHand = _library.CreateCollection("手で");
        _library.AddToCollection(byHand, [Work("b").Id]);
        _library.LockCollection(byRule, "1234");
        _library.LockCollection(byHand, "5678");
        Assert.Equal(new[] { Work("a").Id, Work("b").Id }.Order(), _library.LockedIds(_library.WithoutLocked(_library.ListWorks())).Order());
        Assert.True(_library.OpenLock(byRule, "1234"));
        Assert.Equal([Work("b").Id], _library.LockedIds(_library.WithoutLocked(_library.ListWorks())));
    }

    [Fact]
    public void LockedWorks_AreHidden_UntilThePinOpensThem()
    {
        var id = _library.CreateCollection("架空の書類");
        _library.AddToCollection(id, [Work("a").Id]);
        Assert.Equal(["a", "b", "c"], Shown());

        _library.LockCollection(id, "1234");
        Assert.True(Assert.Single(_library.ListCollections()).IsLocked);
        Assert.Equal(["b", "c"], Shown());
        Assert.Contains(Work("a").Id, _library.HiddenWorks);

        Assert.False(_library.OpenLock(id, "1235"));
        Assert.Equal(["b", "c"], Shown());
        Assert.True(_library.OpenLock(id, "１２３４")); // 全角で打っても同じ
        Assert.Equal(["a", "b", "c"], Shown());

        Assert.True(_library.CloseLocks());
        Assert.False(_library.CloseLocks());
        Assert.Equal(["b", "c"], Shown());
        _library.RemoveCollectionLock(id);
        Assert.Equal(["a", "b", "c"], Shown());
    }

    [Fact]
    public void LockedRule_HidesWorks_AsSoonAsTheyMatch()
    {
        _library.LockCollection(_library.CreateCollection("条件", new CollectionRule(["ひみつ"], [], [])), "1234");
        Assert.Equal(["a", "b", "c"], Shown());
        Assert.Null(_library.SetTagsForWorks([Work("b")], ["ひみつ"], []));
        Assert.Equal(["a", "c"], Shown());
    }

    [Fact]
    public void AWorkInAnOpenedAndALockedCollection_StaysHidden()
    {
        var (first, second) = (_library.CreateCollection("1"), _library.CreateCollection("2"));
        foreach (var id in new[] { first, second })
        {
            _library.AddToCollection(id, [Work("a").Id]);
            _library.LockCollection(id, "1234");
        }
        Assert.True(_library.OpenLock(first, "1234"));
        Assert.Equal(["b", "c"], Shown());
    }

    [Fact]
    public void LockedFiles_CoverWorksAndOutsideFiles_AndPhonesNeverSeeOpenedOnes()
    {
        var outside = Directory.CreateDirectory(_temp.Combine("E", "書類")).FullName;
        var id = _library.CreateCollection("架空の書類");
        _library.AddToCollection(id, [Work("a").Id]);
        Assert.Equal(1, _library.AddFilesToCollection(id, [outside]));
        _library.LockCollection(id, "1234");

        var files = _library.LockedFiles();
        Assert.True(files.Contains(Path.Combine(_shelf, "a.png")));
        Assert.True(files.Contains(Path.Combine(outside, "しおり.pdf"))); // フォルダーの中も
        Assert.False(files.Contains(Path.Combine(_shelf, "b.png")));

        Assert.True(_library.OpenLock(id, "1234"));
        Assert.False(_library.LockedFiles().Contains(Path.Combine(_shelf, "a.png")));
        Assert.True(_library.LockedFiles(evenOpened: true).Contains(Path.Combine(_shelf, "a.png")));
    }

    /// <summary>条件のタグの名前を変えても統合しても、条件が付いていき、鍵も外れない。</summary>
    [Fact]
    public void RuleCollections_FollowARenamedOrMergedTag()
    {
        _library.SetWorkTags(Work("a"), ["架空"]);
        _library.SetWorkTags(Work("b"), ["ほか"]);
        var id = _library.CreateCollection("条件", new CollectionRule(["架空"], ["m1"], ["前の名前"]));
        TagInfo Tag(string name) => _library.GetTagInfosWithoutCounts().Single(t => t.Name == name);
        CollectionRule Rule() => _library.ListCollections().Single(c => c.Id == id).Rule!;

        Assert.Null(_library.RenameTag(Tag("架空"), "空想"));
        Assert.Equal(["空想"], Rule().Tags);
        Assert.Null(_library.MergeTag(Tag("空想"), "ほか"));
        Assert.Equal(["ほか"], Rule().Tags);
        _library.AddAuthorToRules("前の名前", "新しい名前");
        _library.AddAuthorToRules("いない人", "別の人");
        _library.ReplaceMediaInRules("m1", "m2");
        Assert.Equal(["前の名前", "新しい名前"], Rule().Authors);
        Assert.Equal(["m2"], Rule().MediaIds);

        _library.UpdateCollection(_library.ListCollections().Single() with { Rule = Rule() with { Authors = [], MediaIds = [] } });
        _library.LockCollection(id, "1234");
        Assert.Equal(["c"], Shown());
        Assert.Null(_library.RenameTag(Tag("ほか"), "秘密"));
        Assert.Equal(["c"], Shown());
    }

    /// <summary>入れたライブラリの外のファイル・フォルダーは、アプリの中で名前を変えても移しても、入ったまま（鍵も外れない）。</summary>
    [Fact]
    public void OutsideFiles_StayInTheCollection_WhenRenamedOrMoved()
    {
        var folder = Directory.CreateDirectory(_temp.Combine("E", "🍓書類")).FullName;
        var file = Path.Combine(folder, "しおり.txt");
        File.WriteAllText(file, "架空");
        var id = _library.CreateCollection("架空の書類");
        _library.AddFilesToCollection(id, [folder, file]);
        _library.LockCollection(id, "1234");

        var renamed = _temp.Combine("E", "新しい書類");
        Assert.Null(_library.RenameOutside(folder, renamed));
        Assert.True(_library.LockedFiles().Contains(Path.Combine(renamed, "しおり.txt")));
        var other = Directory.CreateDirectory(_temp.Combine("E", "ほか")).FullName;
        Assert.Null(_library.MoveOutside(Path.Combine(renamed, "しおり.txt"), other).Error);
        Assert.True(_library.LockedFiles().Contains(Path.Combine(other, "しおり.txt")));
        var at = _library.CollectionFilePaths();
        Assert.Equal([renamed, Path.Combine(other, "しおり.txt")], _library.ListCollectionItems(id).Select(at));
    }

    [Fact]
    public void Delete_CanBeUndone_WithTheItemsAndTheLock()
    {
        var id = _library.CreateCollection("架空の旅");
        _library.AddToCollection(id, [Work("a").Id, Work("b").Id]);
        _library.SetCollectionNote(_library.ListCollectionItems(id)[1].Id, "2 日目");
        _library.LockCollection(id, "1234");
        var backup = _library.DeleteCollection(id);
        Assert.Empty(_library.ListCollections());
        Assert.Equal(["a", "b", "c"], Shown());

        _library.RestoreCollection(backup!);
        _library.RestoreCollection(backup!); // 2 回戻しても増えない
        var back = Assert.Single(_library.ListCollections());
        Assert.Equal(("架空の旅", 2, true), (back.Name, back.Count, back.IsLocked));
        Assert.Equal(["", "2 日目"], _library.ListCollectionItems(id).Select(i => i.Note));
        Assert.Equal(["c"], Shown());
        Assert.True(_library.OpenLock(id, "1234"));
    }

    [Fact]
    public void Reorder_ChangesTheOrderOfTheCollections()
    {
        var (a, b) = (_library.CreateCollection("あ"), _library.CreateCollection("い"));
        _library.ReorderCollections([b, a]);
        Assert.Equal([b, a], _library.ListCollections().Select(c => c.Id));
    }
}
