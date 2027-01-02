using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>作者をタグ「作者:名前」として残す（2027-01-02。ADR 0032）。名前はすべて架空。</summary>
public sealed class AuthorTagTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly CatalogStore _store;
    private readonly LibraryService _library;
    private readonly Answer _dialogs = new();
    private readonly string _root, _data, _rootId;

    public AuthorTagTests()
    {
        (_root, _data) = (_temp.Combine("E", "棚"), _temp.Combine("data"));
        Directory.CreateDirectory(Path.Combine(_root, "5_fan"));
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(Path.Combine(_data, "library.db"));
        database.Migrate();
        _store = new CatalogStore(database);
        _library = new LibraryService(_store, volumes, new DirectoryWalker(new ZipInspector()), new FakeRecycleBin(), new OperationJournal(Path.Combine(_data, "journal", "operations.jsonl")));
        _rootId = _library.AddRoot(_root).Root!.Id;
        var fan = _library.GetMediaDefinitions().Single(m => m.BuiltinKey == BuiltinMedia.Fan);
        _library.SaveMediaDefinition(fan.Id, fan.Name, fan.Icon, fan.OpenAs, fan.Extensions, [new MediaFolder(_rootId, "5_fan")], null);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private void Put(params string[] paths)
    {
        foreach (var path in paths)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_root, path))!);
            File.WriteAllBytes(Path.Combine(_root, path), [(byte)path.Length]);
        }
        _library.ScanRoot(_library.GetRoots().Single());
    }

    private ShellViewModel Shell()
    {
        var shell = TestShell.Unhurried(TestShell.Flat(new ShellViewModel(_library, new NullOpener(), _dialogs,
            settings: new ViewSettingsStore(Path.Combine(_data, "settings.json")), dataDirectory: _data)));
        shell.Reload();
        shell.StartAuthorTags();
        return shell;
    }

    private WorkSummary Work(string path) => _library.ListWorks().Single(w => w.SourcePath == path);

    private IReadOnlyList<string> Tags(string path) => Work(path).Tags;

    private static IEnumerable<string> Authors(ShellViewModel shell)
    {
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        return shell.AuthorItems.Select(a => $"{a.Name} {a.Count}");
    }

    [Fact]
    public async Task KnownAuthors_BecomeTags_ButNamesGuessedFromFilesDoNot()
    {
        Put(@"5_fan\作者^架空の作者A\絵.png", @"5_fan\@tmp\架空の投稿者\絵.png", @"5_fan\@tmp\hitomi.la\本.png", @"5_fan\付けた絵.png", @"5_fan\架空の名前 - 20240901 - 絵.png");
        _library.KeepAuthors(new Dictionary<string, IReadOnlyList<string>> { [Work(@"5_fan\付けた絵.png").Id] = ["架空の作者A", "架空の作者C"] });
        var shell = Shell();
        await shell.TagAuthorsAsync();

        Assert.Equal(["作者:架空の作者A"], Tags(@"5_fan\作者^架空の作者A\絵.png"));
        Assert.Equal(["作者:架空の投稿者"], Tags(@"5_fan\@tmp\架空の投稿者\絵.png")); // しまう前から出る
        Assert.Equal(["作者:架空の作者A", "作者:架空の作者C"], Tags(@"5_fan\付けた絵.png"));
        Assert.Empty(Tags(@"5_fan\@tmp\hitomi.la\本.png")); // サイトの名前は作者ではない
        Assert.Empty(Tags(@"5_fan\架空の名前 - 20240901 - 絵.png")); // ファイルの名前から読んだだけ
        // 一覧にも反映し、作者の行に出る
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        Assert.Equal("架空の投稿者", shell.Works.Single(w => w.Work.SourcePath.Contains("架空の投稿者", StringComparison.Ordinal)).Author);
        // まだ整理していない作者は、作者別には出さない（「未登録」に出す）
        Assert.Equal(["架空の作者A 2", "架空の作者C 1"], Authors(shell));
        Assert.Equal(["架空の投稿者"], shell.TmpAuthors([]).Select(a => a.Name).Where(n => n != "hitomi.la"));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        var group = shell.TagTree.Single(n => n.Key == ShellViewModel.AuthorTagsGroup);
        Assert.Equal(3, group.Count);
        shell.OpenSideNode(group);
        Assert.Equal(["作者:架空の作者A", "作者:架空の作者C", "作者:架空の投稿者"], shell.VisibleTagItems.Select(t => t.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TheTagDecides_AndATagTakenOffByHandStaysOff()
    {
        const string path = @"5_fan\作者^架空の作者A\絵.png";
        Put(path, @"5_fan\裸の絵.png");
        var shell = Shell();
        await shell.TagAuthorsAsync();

        _library.SetWorkTags(Work(path), ["作者:架空の作者B"]);
        _library.SetWorkTags(Work(@"5_fan\裸の絵.png"), ["作者:架空の作者B"]); // フォルダーに入れなくても、タグだけで作者別に出る
        await shell.ReloadAsync();
        await shell.TagAuthorsAsync();
        Assert.Equal(["作者:架空の作者B"], Tags(path));
        Assert.Equal(["架空の作者B 2"], Authors(shell));

        // 次に起動しても付け直さない
        var next = Shell();
        await next.TagAuthorsAsync();
        Assert.Equal(["作者:架空の作者B"], Tags(path));
    }

    [Fact]
    public async Task LeavingTheFolder_KeepsTheAuthor_AndAnotherAuthorsFolderReplacesIt()
    {
        Put(@"5_fan\作者^架空の作者A\一.png", @"5_fan\作者^架空の作者A\二.png", @"5_fan\作者^架空の作者B\三.png");
        var shell = Shell();
        await shell.TagAuthorsAsync();
        var roots = _library.GetRoots();

        async Task MoveAsync(string from, string folder)
        {
            var work = Work(from);
            Assert.True(_library.MoveWorkTo(work, _rootId, folder, roots, false, null).Succeeded);
            await shell.RefreshWorksAsync(new HashSet<string> { work.Id });
            await shell.TagAuthorsAsync();
        }
        await MoveAsync(@"5_fan\作者^架空の作者A\一.png", "5_fan");
        await MoveAsync(@"5_fan\作者^架空の作者A\二.png", @"5_fan\作者^架空の作者B");

        Assert.Equal(["作者:架空の作者A"], Tags(@"5_fan\一.png"));
        Assert.Equal(["作者:架空の作者B"], Tags(@"5_fan\作者^架空の作者B\二.png"));
        Assert.Equal(["架空の作者A 1", "架空の作者B 2"], Authors(shell));
    }

    [Fact]
    public async Task RenamingAndMergingAnAuthor_TakesTheTagAlong()
    {
        Put(@"5_fan\一.png", @"5_fan\二.png");
        _library.SetWorkTags(Work(@"5_fan\一.png"), ["作者:架空の作者A", "風景"]);
        _library.SetWorkTags(Work(@"5_fan\二.png"), ["作者:架空の作者B"]);
        var shell = Shell();

        await shell.MoveAuthorPlaceAsync("架空の作者A", "架空の作者C");
        Assert.Equal(["作者:架空の作者C", "風景"], Tags(@"5_fan\一.png").Order(StringComparer.Ordinal));
        Assert.Equal(["架空の作者B 1", "架空の作者C 1"], Authors(shell));

        await shell.MoveAuthorPlaceAsync("架空の作者C", "架空の作者B");
        Assert.Equal(["架空の作者B 2"], Authors(shell));
        Assert.DoesNotContain(_library.GetTagInfos(), t => t.Name == "作者:架空の作者C");
    }

    [Fact]
    public async Task AliasesGoToTheRegisteredPerson_AndANameChosenInTheInboxReplacesTheFolders()
    {
        Put(@"5_fan\@tmp\sample artist\絵.png", @"5_fan\@tmp\架空の別名\一.png", @"5_fan\@tmp\架空の別名\二.png");
        var collect = new Store(Path.Combine(_data, CollectImport.FileName));
        collect.SaveCreator(null, new CreatorDraft("架空の作者A", null, false, [], [], Aliases: ["Sample Artist"]));
        var shell = Shell();
        shell.UseRegisteredAuthors(collect.GetCreators());
        await shell.TagAuthorsAsync();
        Assert.Equal(["作者:架空の作者A"], Tags(@"5_fan\@tmp\sample artist\絵.png"));
        Assert.Equal(["作者:架空の別名"], Tags(@"5_fan\@tmp\架空の別名\二.png"));

        _dialogs.Text = "架空の作者B";
        shell.SelectedNav = shell.NavItems.Single(n => n.IsInbox);
        var row = shell.Works.Single(w => w.Work.SourcePath == @"5_fan\@tmp\架空の別名\一.png");
        shell.SelectedItem = row;
        await shell.RegisterAuthorCommand.ExecuteAsync(row);
        await shell.TagAuthorsAsync();

        var works = _library.ListWorks().Where(w => w.SourcePath.EndsWith("一.png", StringComparison.Ordinal) || w.SourcePath.EndsWith("二.png", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, works.Count);
        Assert.All(works, w => Assert.Equal(["作者:架空の作者B"], w.Tags));
    }

    [Fact]
    public async Task Tags_AreAdded_WithoutOpeningTheAuthorsPage()
    {
        // 集めるを使っていて、起動してから作者別も集めるも開かない（登録した作者を、画面が読まない）
        Put(@"5_fan\作者^架空の作者B\絵.png", @"5_fan\@tmp\sample artist\絵.png");
        var collect = new Store(Path.Combine(_data, CollectImport.FileName));
        collect.SaveCreator(null, new CreatorDraft("架空の作者A", null, false, [], [], Aliases: ["Sample Artist"]));
        CollectImport.MarkOwned(collect);
        var shell = TestShell.Unhurried(TestShell.Flat(new ShellViewModel(_library, new NullOpener(), _dialogs,
            settings: new ViewSettingsStore(Path.Combine(_data, "settings.json")), dataDirectory: _data)));
        shell.AuthorTagDelay = TimeSpan.FromMilliseconds(20);
        shell.Reload();
        Assert.True(shell.ArtistsAvailable);
        Assert.Null(shell.Creators);
        shell.StartAuthorTags();

        for (var i = 0; i < 500 && _library.ListWorks().Any(w => w.Tags.Count == 0); i++)
            await Task.Delay(20);
        Assert.Equal(["作者:架空の作者B"], Tags(@"5_fan\作者^架空の作者B\絵.png"));
        Assert.Equal(["作者:架空の作者A"], Tags(@"5_fan\@tmp\sample artist\絵.png")); // 別名義は、登録した本人に
    }

    [Fact]
    public void NamesOf_PrefersTheTag_ThenTheFolder()
    {
        Put(@"5_fan\作者^架空の作者A\絵.png");
        var work = Work(@"5_fan\作者^架空の作者A\絵.png");
        Assert.Equal(["架空の作者A"], AuthorTags.NamesOf(work));
        Assert.Equal(["架空の作者B"], AuthorTags.NamesOf(work with { Tags = ["風景", "作者:架空の作者B"] }));
        Assert.Equal(["作者:架空の作者B", "風景"], AuthorTags.First(["風景", "作者:架空の作者B"]));
        Assert.Equal(["架空の作者B"], LibraryService.MemoOf(work with { Tags = ["作者:架空の作者B"] }).Authors);
        Assert.Null(AuthorTags.Of(" "));
        Assert.Null(AuthorTags.Of(new string('あ', 200)));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Answer : IDialogService
    {
        public string? Text { get; set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;

        public string? PromptText(string heading, string message, string initial, string confirmText, IReadOnlyList<string> suggestions, Func<string, string?> validate) => Text;
    }
}
