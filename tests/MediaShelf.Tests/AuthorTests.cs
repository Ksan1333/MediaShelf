using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>v1.15.0: 作者（「作者^名前」のフォルダーをメディアを横断してつなぐ）。名前はすべて架空。</summary>
public sealed class AuthorTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public AuthorTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(Action<string>? beforeOpen = null)
    {
        var root = DemoLibrary.Create(_temp.Combine("E"));
        DemoLibrary.AddAuthorFolders(root);
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
        beforeOpen?.Invoke(_library.GetRoots().Single().Root.Id);
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.ColumnCount = 4;
        return shell;
    }

    [Theory]
    [InlineData(@"30_manga\作者^架空作家\本.zip", @"30_manga\作者^架空作家", "架空作家")]
    [InlineData(@"5_fan\作者＾ 架空作家 \2024\絵.png", @"5_fan\作者＾ 架空作家 ", "架空作家")]
    [InlineData(@"作者^架空作家", @"作者^架空作家", "架空作家")]
    [InlineData(@"30_manga/作者^架空作家/本.zip", @"30_manga\作者^架空作家", "架空作家")]
    public void Find_ReadsAuthorFolder(string path, string folder, string name)
    {
        var found = AuthorFolders.Find(path);
        Assert.NotNull(found);
        Assert.Equal(folder, found.Path);
        Assert.Equal(name, found.Name);
    }

    [Theory]
    [InlineData(@"30_manga\架空作家\本.zip")]
    [InlineData(@"30_manga\作者^\本.zip")]
    [InlineData(@"30_manga\作者の本\本.zip")]
    [InlineData(@"30_manga\ジャンル^母\本.zip")]
    public void Find_IgnoresOtherFolders(string path) => Assert.Null(AuthorFolders.Find(path));

    [Fact]
    public void Key_IgnoresWidthCaseAndSpaces() =>
        Assert.Equal(AuthorFolders.Key("ＡＢＣ 作家"), AuthorFolders.Key("abc作家"));

    [Fact]
    public void AuthorsPage_ListsAuthorsAcrossMedia()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);

        Assert.True(shell.IsAuthorsPage);
        Assert.Equal(["架空作家G", "架空作家H"], shell.AuthorItems.Select(a => a.Name));
        var g = shell.AuthorItems[0];
        Assert.Equal(6, g.Count);
        Assert.Equal(["20_anime", "30_manga", "65_fan"], g.MediaLabels);
        Assert.NotNull(g.Cover);

        shell.AuthorSearchText = "ｈ";
        Assert.Equal("架空作家H", Assert.Single(shell.VisibleAuthorItems).Name);
    }

    /// <summary>2026-11-13 ユーザー希望「メディア別もサイドバー出すようにしよう」: メディア別の左のツリーでメディアのカードに入る・戻る。</summary>
    [Fact]
    public void MediaTree_OpensTheMediaCard_AndGoesBack()
    {
        var shell = Shell();
        shell.MediaHubShowsCards = true; // 実際のアプリと同じくメディアのカードを並べる（テストの既定は切ってある）
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        Assert.True(shell.ShowMediaTree);
        SideTreeNode Hub() => Assert.Single(shell.MediaTree);
        Assert.True(Hub().IsSelected);
        // カードと同じメディア（作品のあるメディア）を件数つきで並べる
        var cards = shell.Items.OfType<GroupCard>().ToList();
        Assert.Equal(cards.Select(c => (c.Label, (int?)c.Count)), Hub().Children.Select(n => (n.Header, n.Count)));
        var media = Hub().Children[0];

        shell.OpenSideNode(media);
        Assert.True(shell.IsInGroup);
        Assert.True(Hub().Children[0].IsSelected);
        Assert.False(Hub().IsSelected);

        shell.OpenSideNode(Hub());
        Assert.False(shell.IsInGroup);
        Assert.True(Hub().IsSelected);

        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        Assert.False(shell.ShowMediaTree);
    }

    /// <summary>2026-11-13: 作者別の左のツリー（メディアごとのまとまり。選ぶとそのメディアの作者だけ、作者を選ぶと作者の画面）。</summary>
    [Fact]
    public async Task AuthorTree_GroupsAuthorsByMedia_AndOpensTheAuthor()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);

        Assert.Equal(ShellViewModel.AllAuthorsGroup, shell.AuthorTree[0].Header);
        Assert.Equal(2, shell.AuthorTree[0].Count);
        Assert.Contains(shell.AuthorTree, n => n.Header == "30_manga");

        shell.OpenSideNode(shell.AuthorTree.Single(n => n.Header == "30_manga"));
        Assert.Equal("30_manga", shell.AuthorGroup);
        Assert.All(shell.VisibleAuthorItems, a => Assert.Contains("30_manga", a.MediaLabels));

        var all = shell.AuthorTree[0];
        all.IsExpanded = true;
        await all.LoadChildrenAsync();
        shell.OpenSideNode(all.Children.Single(n => n.Header == "架空作家G"));
        Assert.True(shell.IsAuthorView);
        Assert.True(shell.ShowAuthorTreeInView);
        Assert.Contains(shell.AuthorTree[0].Children, n => n.Header == "架空作家G" && n.IsSelected);

        shell.OpenSideNode(shell.AuthorTree[0]); // まとまりを選ぶと作者のカードへ
        Assert.True(shell.IsAuthorsPage);
        Assert.Equal(ShellViewModel.AllAuthorsGroup, shell.AuthorGroup);
    }

    [Fact]
    public void AuthorView_ShowsMediaFolders_ThenWorks_AndGoesBack()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        shell.OpenAuthorCommand.Execute(shell.AuthorItems[0]);

        Assert.True(shell.IsAuthorView);
        Assert.True(shell.IsGalleryPage);
        Assert.True(shell.ShowGroupBar);
        Assert.Equal("作者別", shell.GroupCrumbText);
        Assert.Equal("架空作家G", shell.OpenGroupLabel);
        Assert.Equal("作者別", shell.SidebarNav!.Label); // 左の一覧は「作者」を選んだまま
        var cards = shell.Items.Cast<GroupCard>().ToList();
        Assert.Equal(["20_anime", "30_manga", "65_fan"], cards.Select(c => c.Label));
        Assert.Equal([1, 2, 3], cards.Select(c => c.Count));

        shell.OpenItemCommand.Execute(cards[1]);
        Assert.Equal(["架空の短編集 第1巻", "架空の短編集 第2巻"], shell.Items.Cast<WorkRow>().Select(r => r.Title));
        Assert.Equal("架空作家G", shell.GroupCrumbText);
        Assert.Equal("30_manga", shell.OpenGroupLabel);

        shell.CloseGroupCommand.Execute(null);
        Assert.Equal(3, shell.Items.Count);
        shell.CloseGroupCommand.Execute(null);
        Assert.True(shell.IsAuthorsPage);
    }

    [Fact]
    public void AuthorView_UsesMediaNameOfDeepestTargetFolder()
    {
        var shell = Shell(root => _library.AddMediaDefinition("架空のマンガ", "book", MediaShelf.Core.Model.MediaKind.Manga, ["zip"], [new(root, "30_manga")], null));
        shell.OpenAuthorByName("架空作家G");

        Assert.Contains("架空のマンガ", shell.Items.Cast<GroupCard>().Select(c => c.Label));
    }

    /// <summary>2026-11-13: 作者のカードの右クリックはメディア別と同じ。お気に入りなどは、その作者の作品すべてに行う。</summary>
    [Fact]
    public async Task CardMenu_ActsOnTheAuthorsWorks()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        var g = shell.AuthorItems.Single(a => a.Name == "架空作家G");

        shell.PrepareCardMenu(g);
        Assert.Equal("「架空作家G」の 6 件をまとめて変更", shell.CardSelectionText);
        Assert.Equal("お気に入りに追加（6 件）", shell.FavoriteMenuText);
        Assert.True(shell.CardIsAuthor && shell.CardCanReveal && !shell.CardIsTag && !shell.CardIsFolder);
        await shell.ToggleFavoriteCommand.ExecuteAsync(null);
        shell.EndCardMenu(g);

        var favorites = _library.ListWorks().Where(w => w.IsFavorite).ToList();
        Assert.Equal(6, favorites.Count);
        Assert.All(favorites, w => Assert.Equal(g.Key, AuthorFolders.Find(w.SourcePath)?.Key));
        Assert.Equal("", shell.CardSelectionText); // 閉じたら相手を忘れる（ほかの操作の相手にしない）
    }

    [Fact]
    public void Xaml_CardMenuMatchesTheMediaCards()
    {
        var xaml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "src", "MediaShelf.App", "Views", "ShellView.xaml"));
        string Menu(string key)
        {
            var menu = xaml[xaml.IndexOf($"x:Key=\"{key}\"", StringComparison.Ordinal)..];
            return menu[..menu.IndexOf("            </ContextMenu>", StringComparison.Ordinal)];
        }
        var card = Menu("CardMenu");
        foreach (var command in new[] { "ToggleFavoriteCommand", "EditTagsCommand", "TagWithAiCommand", "RemoveAiTagsCommand", "SetWorkAgeRatingCommand", "DestinationMenu" })
        {
            Assert.Contains(command, Menu("GroupMenu"));
            Assert.Contains(command, card);
        }
        Assert.DoesNotContain("DeleteCommand", card);
        Assert.DoesNotContain("x:Key=\"FolderMenu\"", xaml);
        foreach (var name in new[] { "x:Name=\"TagCard\"", "x:Name=\"AuthorCard\"" })
        {
            var at = xaml.IndexOf(name, StringComparison.Ordinal);
            Assert.Contains("views:LazyMenu.Key=\"CardMenu\"", xaml[at..(at + 200)]);
        }
    }

    [Fact]
    public void ScreenTab_KeepsAuthorView()
    {
        var shell = Shell();
        shell.OpenAuthorByName("架空作家G");
        shell.OpenNavInNewTabCommand.Execute(shell.NavItems.Single(n => n.Label == "メディア別"));
        shell.ActiveTab = shell.ScreenTabs[0];

        Assert.True(shell.IsAuthorView);
        Assert.Equal("架空作家G", shell.ActiveTab.Title);
        Assert.Equal(6, shell.Works.Count);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class Dialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => true;
    }
}
