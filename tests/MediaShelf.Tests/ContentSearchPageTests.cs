using System.IO;
using MediaShelf.App;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.SemanticSearch;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Data;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>検索の 3 つの段と、その索引を裏で作る部分（docs/design/features/search.md）。書類は架空。</summary>
[Collection(ViewCollection.Name)]
public sealed class ContentSearchPageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogDatabase _database;
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly FakeSemanticModel _model = new();
    private readonly List<string> _opened = [];
    private readonly string _root;

    public ContentSearchPageTests()
    {
        _database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        _database.Migrate();
        _store = new CatalogStore(_database);
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        _root = DemoLibrary.Create(_temp.Combine("E"));
        Directory.CreateDirectory(Path.Combine(_root, "00_書類"));
        File.WriteAllText(Path.Combine(_root, "00_書類", "架空の旅の覚え書き.txt"), "二日目の夕方は島へ。海に沈む夕日を見てから宿へ戻る。");
        File.WriteAllText(Path.Combine(_root, "00_書類", "架空の買い物.csv"), "りんご,3\nみかん,5\n");
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector())) { PictureTextFactory = () => null, SemanticModelFactory = _ => _model };
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    /// <summary>緑の多さを 1 つ目、赤の多さを 2 つ目の数にする。「緑」「赤」という言葉と近くなる。</summary>
    private sealed class FakeSemanticModel : ISemanticModel
    {
        public int Images { get; private set; }

        public string ModelName => "fake";

        public float[] EmbedImage(string path)
        {
            Images++;
            return path.Contains("002", StringComparison.Ordinal) ? [1, 0] : [0, 1];
        }

        public float[] EmbedText(string text) => text.Contains('緑') ? [1, 0] : [0, 1];

        public void Dispose() { }
    }

    private ShellViewModel Shell(bool semantic = false)
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new ShellFileOpener(p => { _opened.Add(p.FileName); return null; }), new WpfDialogService(),
            settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.SetFeature(Feature.ContentSearch, true);
        shell.SetFeature(Feature.SemanticSearch, semantic);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return shell;
    }

    private static async Task Search(ShellViewModel shell, string text)
    {
        shell.SearchText = text;
        await shell.ContentSearching;
    }

    /// <summary>「すべて休む」の間は、何が新しいかを調べることも始めない。</summary>
    [Fact]
    public async Task Resting_DoesNotEvenLookForNewFiles()
    {
        var shell = Shell();
        await shell.ResumeJobsAsync();
        shell.Jobs.Queue.RestAll(TimeSpan.MaxValue);
        var later = DateTime.UtcNow.AddMinutes(5);
        shell.UpdateContentIndex(later);
        Assert.True(shell.ContentIndexing.IsCompleted);
        Assert.Equal(0, _library.CountIndexed().Item1);
        shell.Jobs.Queue.ResumeAll();
        shell.UpdateContentIndex(later);
        await shell.ContentIndexing;
        Assert.NotEqual(0, _library.CountIndexed().Item1);
    }

    [Fact]
    public async Task Words_InsideDocuments_AreShownWithTheTextAround()
    {
        var shell = Shell();
        await shell.IndexContentsAsync();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "夕日");
        Assert.True(shell.IsSearchResults);
        Assert.False(shell.ShowWorkList);
        var hit = Assert.Single(shell.SearchTexts);
        Assert.Equal("架空の旅の覚え書き.txt", hit.Name);
        Assert.Equal("テキスト", hit.Note);
        Assert.Equal("夕日", Assert.Single(hit.Parts, p => p.IsMark).Text);
        Assert.Contains("海に沈む", string.Concat(hit.Parts.Select(p => p.Text)));

        await Search(shell, "架空のまんが"); // 名前だけで見つかるものは、これまでどおりの一覧
        Assert.False(shell.IsSearchResults);
        Assert.NotEmpty(shell.Works);
        await Search(shell, "");
        Assert.True(shell.ShowWorkList);
    }

    [Fact]
    public async Task Names_StayChosen_UntilTheSearchIsCleared()
    {
        File.WriteAllText(Path.Combine(_root, "00_書類", "感想.txt"), "架空のまんがを読んだ。");
        var shell = Shell();
        await shell.IndexContentsAsync();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "架空のまん");
        Assert.True(shell.HasSearchNames);
        Assert.True(shell.HasSearchTexts);
        shell.ShowSearchTier("Names");
        Assert.True(shell.ShowWorkList);
        Assert.True(shell.CanGoBackToSearch);
        await Search(shell, "架空のまんが");
        Assert.True(shell.ShowWorkList);
        await Search(shell, "");
        await Search(shell, "架空のまんが");
        Assert.True(shell.IsSearchResults);
    }

    [Fact]
    public async Task Index_ReadsOnlyNewAndChangedFiles_AndForgetsRemovedOnes()
    {
        var shell = Shell();
        await shell.IndexContentsAsync();
        Assert.Empty(_library.FindUnreadDocuments([]));
        var path = Path.Combine(_root, "00_書類", "架空の買い物.csv");
        File.WriteAllText(path, "ぶどう,12\n");
        Assert.Equal([path], _library.FindUnreadDocuments([]).Select(f => f.Path));
        File.Delete(path);
        Assert.Empty(_library.FindUnreadDocuments([]));
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "りんご");
        Assert.Empty(shell.SearchTexts);
    }

    [Fact]
    public async Task Pictures_AreFoundByMeaning_WithinTheirWork()
    {
        var shell = Shell(semantic: true);
        var due = _library.FindUnreadPictures(_model.ModelName);
        Assert.NotEmpty(due);
        Assert.Equal(due.Count, _library.ReadPictures(_model, due).Done);
        Assert.Empty(_library.FindUnreadPictures(_model.ModelName)); // 2 度は読まない
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "緑の絵");
        Assert.True(shell.IsSearchResults);
        Assert.Contains("002", shell.SearchPictures[0].File!.Path);
        Assert.NotNull(shell.SearchPictures[0].File!.Work);

        shell.ShowR18 = false; // 絞り込みも効く（見本の絵には区分がないので、区分なしを外すとなくなる）
        shell.ShowUnrated = false;
        Assert.Empty(shell.SearchPictures);
    }

    /// <summary>検索の結果を出したまま、見つかった作品が隠れる・なくなると、結果からも消える。</summary>
    [Fact]
    public async Task FoundWorks_LeaveTheResults_WhenLockedOrRemoved()
    {
        var shell = Shell(semantic: true);
        _library.ReadPictures(_model, _library.FindUnreadPictures(_model.ModelName));
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "緑の絵");
        var ids = shell.SearchPictures.Select(p => p.File!.Work!.Id).Distinct().ToList();
        Assert.True(ids.Count > 1);

        await shell.RemoveWorksAsync(new HashSet<string> { ids[0] });
        Assert.DoesNotContain(shell.SearchPictures, p => p.File!.Work!.Id == ids[0]);
        Assert.NotEmpty(shell.SearchPictures);

        var secret = _library.CreateCollection("架空の秘密");
        _library.AddToCollection(secret, ids);
        _library.LockCollection(secret, "1234");
        Assert.True(_library.OpenLock(secret, "1234"));
        await shell.CloseLocksCommand.ExecuteAsync(null);
        await shell.ContentSearching;
        Assert.Empty(shell.SearchPictures);
        Assert.False(shell.IsSearchResults);
    }

    [Fact]
    public async Task LockedCollections_AreNeverFound()
    {
        var shell = Shell(semantic: true);
        _library.ReadPictures(_model, _library.FindUnreadPictures(_model.ModelName));
        await shell.IndexContentsAsync();
        var outside = _temp.Combine("外の書類.txt");
        File.WriteAllText(outside, "架空の秘密の計画。");
        var pictures = _library.ListWorks().Where(w => w.Kind == MediaKind.Image).ToList();
        using (var connection = _database.Open())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO collections (id, name, position, lock_hash, created_at, used_at) VALUES ('k', '鍵', 1, x'00', '2026-01-01', '2026-01-01');"
                + string.Concat(pictures.Select((w, i) => $"INSERT INTO collection_items (id, collection_id, work_id, position, added_at) VALUES ('w{i}', 'k', '{w.Id}', {i}, '2026-01-01');"))
                + $"INSERT INTO collection_items (id, collection_id, path_key, path, position, added_at) VALUES ('p', 'k', '{CatalogStore.PathKey(outside)}', '{outside}', 99, '2026-01-01');";
            command.ExecuteNonQuery();
        }
        Assert.Equal([outside], _library.FindUnreadDocuments([]).Select(f => f.Path)); // 読むが、出さない
        _library.ReadDocuments(_library.FindUnreadDocuments([]));
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "秘密の計画");
        Assert.Empty(shell.SearchTexts);
        Assert.Empty(shell.SearchPictures);
    }

    [Fact]
    public async Task TurnedOff_NothingIsReadOrShown()
    {
        var shell = Shell();
        await shell.IndexContentsAsync();
        shell.SetFeature(Feature.ContentSearch, false);
        shell.SelectedNav = shell.NavItems.First(n => n.Label == ShellViewModel.MediaHubLabel);
        await Search(shell, "夕日");
        Assert.False(shell.IsSearchResults);
        Assert.Equal(0, _model.Images);
    }
}
