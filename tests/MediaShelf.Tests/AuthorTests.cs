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
    // 2026-11-29 ADR 0011: DLsite で保存した作品の「Dlsite\[サークル名] 作品名」は、サークル名の作者
    [InlineData(@"6_voice\Dlsite\[架空サークル] 架空の作品\本編\01.mp3", @"6_voice\Dlsite\[架空サークル] 架空の作品", "架空サークル")]
    [InlineData(@"6_voice\dlsite\[ 架空サークル ] 架空の作品", @"6_voice\dlsite\[ 架空サークル ] 架空の作品", "架空サークル")]
    [InlineData(@"2_manga\Booth\[架空の店] 架空の本\001.png", @"2_manga\Booth\[架空の店] 架空の本", "架空の店")] // BOOTH で買った商品（ADR 0027）
    [InlineData(@"Dlsite\[架空［サークル］] 架空の作品\01.mp3", @"Dlsite\[架空［サークル］] 架空の作品", "架空［サークル］")]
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
    [InlineData(@"30_manga\[架空サークル] 架空の本\001.png")] // Dlsite のフォルダーの中でなければ作者にしない
    [InlineData(@"6_voice\Dlsite\架空の作品\01.mp3")]
    [InlineData(@"6_voice\Dlsite\[] 架空の作品\01.mp3")]
    [InlineData(@"6_voice\Dlsite\別のフォルダー\[架空サークル] 架空の作品\01.mp3")]
    [InlineData(@"6_voice\Dlsite2\[架空サークル] 架空の作品\01.mp3")]
    [InlineData(@"30_manga\Boothの本\[架空の店] 架空の本\01.png")]
    public void Find_IgnoresOtherFolders(string path) => Assert.Null(AuthorFolders.Find(path));

    [Theory]
    [InlineData(@"30_manga\作者^架空作家", "30_manga")]
    [InlineData(@"作者^架空作家", "")]
    [InlineData(@"6_voice\Dlsite\[架空サークル] 架空の作品", "6_voice")]
    [InlineData(@"Dlsite\[架空サークル] 架空の作品", "")]
    [InlineData(@"2_manga\Booth\[架空の店] 架空の本", "2_manga")]
    public void HolderOf_SkipsTheFolderOfTheShop(string folder, string holder) => Assert.Equal(holder, AuthorFolders.HolderOf(folder));

    /// <summary>
    /// 2026-11-29 ユーザーの回答「サークルも作者として出す」（ADR 0011）: 各メディアのフォルダーの「Dlsite\[サークル名] 作品名」は、
    /// 同じ名前の「作者^名前」とつながる 1 人の作者。メディアの名前は Dlsite の上のフォルダー。音声の作品は中のフォルダーごと 1 作品。
    /// </summary>
    [Fact]
    public void AuthorsPage_ListsDlsiteCircles_AsAuthorsAcrossMedia()
    {
        var root = _temp.Combine("E", "lib");
        void Write(string relative, int size = 64)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[size]);
        }
        Write(@"6_voice\Dlsite\[架空サークルK] 架空の音声作品\本編\01_はじめ.mp3", 6000);
        Write(@"6_voice\Dlsite\[架空サークルK] 架空の音声作品\本編\02_おわり.mp3", 6000);
        Write(@"6_voice\Dlsite\[架空サークルK] 架空の音声作品\特典\おまけ.mp3", 6000);
        Write(@"6_voice\Dlsite\[架空サークルK] 架空の音声作品\表紙.jpg");
        Write(@"2_manga\Dlsite\[架空サークルK] 架空のマンガ\001.png"); // 画像は 1 枚 = 1 項目（2026-10-28 の決定のまま）
        Write(@"5_fan\作者^架空サークルK\架空の絵.jpg");
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);

        var author = Assert.Single(shell.AuthorItems);
        Assert.Equal("架空サークルK", author.Name);
        Assert.Equal(3, author.Count); // 音声の作品は 1 つ（曲・特典・表紙に分かれない）
        Assert.Equal(["2_manga", "5_fan", "6_voice"], author.MediaLabels);
        shell.OpenAuthorByName("架空サークルK");
        Assert.Equal(["2_manga", "5_fan", "6_voice"], shell.AuthorPage!.Media.Select(m => m.Label).Order(StringComparer.Ordinal));
        var voice = Assert.Single(shell.Works, r => r.Work.Kind == MediaShelf.Core.Model.MediaKind.Audio);
        Assert.Equal(@"6_voice\Dlsite\[架空サークルK] 架空の音声作品", voice.Work.SourcePath);
        Assert.Equal(MediaShelf.Core.Model.WorkUnit.Folder, voice.Work.Unit);
    }

    /// <summary>
    /// 2026-11-29 ADR 0011: 前の形（作者^名前\作品名）で保存した DLsite の作品を新しい形へ移したら、ライブラリでも同じ作品（ID・お気に入り）のまま
    /// 新しい場所に付け替え、サークルの作者として出す（走査で入れ直して、前の作品が見つからない・新しい場所が別の作品にならない）。
    /// </summary>
    [Fact]
    public async Task MovingOldDlsiteSaves_KeepsTheSameLibraryWorks()
    {
        var root = _temp.Combine("E", "lib");
        var voice = Path.Combine(root, "6_voice");
        void Write(string relative)
        {
            var path = Path.Combine(root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[6000]);
        }
        Write(@"6_voice\作者^架空サークルK\架空の音声作品\本編\01_はじめ.mp3");
        Write(@"6_voice\作者^架空サークルK\架空の音声作品\特典\おまけ.mp3");
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs());
        TestShell.Flat(shell);
        shell.Reload();
        TestShell.ShowAllMedia(shell); // 一覧を変える操作は await の前に（await のあとは別のスレッドで続く）
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        var work = Assert.Single(_library.ListWorks(), w => w.Kind == MediaShelf.Core.Model.MediaKind.Audio);
        Assert.Equal(@"6_voice\作者^架空サークルK\架空の音声作品", work.SourcePath);
        _library.SetFavorite([work], true);
        var store = new MediaShelf.Collecting.Store(_temp.Combine("data", "collect.db"));
        try
        {
            store.SetSetting(MediaShelf.Collecting.SettingKeys.SaveFolderFor(MediaShelf.Collecting.Sources.Dlsite), voice);
            store.RecordSaved(MediaShelf.Collecting.Sources.Dlsite, "RJ01000001", null, "架空の音声作品", Path.Combine(root, work.SourcePath));

            var (moved, errors) = await shell.MoveDlsiteWorksAsync(store, MediaShelf.Collecting.DlsiteMoves.Plan(store));

            Assert.Single(moved);
            Assert.Empty(errors);
            var to = @"6_voice\Dlsite\[架空サークルK] 架空の音声作品";
            Assert.Equal(Path.Combine(root, to), store.GetSavedPath(MediaShelf.Collecting.Sources.Dlsite, "RJ01000001"));
            var after = Assert.Single(_library.ListWorks(), w => w.Kind == MediaShelf.Core.Model.MediaKind.Audio);
            Assert.Equal((work.Id, to, true), (after.Id, after.SourcePath, after.IsFavorite)); // 同じ作品のまま
            var author = Assert.Single(shell.AuthorItems); // 画面の一覧も新しい場所（サークルの作者）
            Assert.Equal(("架空サークルK", work.Id, to), (author.Name, author.Cover?.Work.Id, author.Cover?.Work.SourcePath));
            _library.ScanRoot(_library.GetRoots().Single()); // 走査し直しても同じ作品のまま（増えない）
            Assert.Equal(work.Id, Assert.Single(_library.ListWorks(), w => w.Kind == MediaShelf.Core.Model.MediaKind.Audio).Id);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        }
    }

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

    /// <summary>作者のページ（2026-12-16 から、開くと作品がすぐ全部並び、札でメディアを選ぶ）の、パンくずと「上へ」。</summary>
    [Fact]
    public void AuthorView_ShowsTheWorks_AndGoesBackStepByStep()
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
        Assert.Equal(6, shell.Items.OfType<WorkRow>().Count());

        shell.ShowAuthorMedia("30_manga");
        Assert.Equal(["架空の短編集 第1巻", "架空の短編集 第2巻"], shell.Items.Cast<WorkRow>().Select(r => r.Title).Order(StringComparer.Ordinal));
        Assert.Equal("架空作家G", shell.GroupCrumbText);
        Assert.Equal("架空作家G › 30_manga", shell.OpenGroupLabel); // 下の帯の件数の前に出す（メディア別の「メディア › グループ」と同じ形）
        // 2026-11-14: 帯は地点ごと。作者の名前を押すとその人の全部の作品へ、「作者別」を押すと作者のカードへ（「すべて」は、集めるを引き継ぐ前の作者のカードのまとまり）
        Assert.Equal(["作者別", "すべて", "架空作家G", "30_manga"], shell.GroupCrumbs.Select(c => c.Label));
        shell.GoToGroupCrumbCommand.Execute(shell.GroupCrumbs[2]);
        Assert.Equal(6, shell.Items.Count);
        shell.ShowAuthorMedia("30_manga");
        shell.GoToGroupCrumbCommand.Execute(shell.GroupCrumbs[0]);
        Assert.True(shell.IsAuthorsPage);

        shell.OpenAuthorMedia("架空作家G", "30_manga");
        Assert.Equal(2, shell.Items.Count);
        shell.CloseGroupCommand.Execute(null);
        Assert.Equal(6, shell.Items.Count);
        shell.CloseGroupCommand.Execute(null);
        Assert.True(shell.IsAuthorsPage);
    }

    [Fact]
    public void AuthorView_UsesMediaNameOfDeepestTargetFolder()
    {
        var shell = Shell(root => _library.AddMediaDefinition("架空のマンガ", "book", MediaShelf.Core.Model.MediaKind.Manga, ["zip"], [new(root, "30_manga")], null));
        shell.OpenAuthorByName("架空作家G");

        Assert.Contains("架空のマンガ", shell.AuthorPage!.Media.Select(m => m.Label));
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

    /// <summary>
    /// 2026-11-13 ユーザー指摘「タグ別とアーティスト別がまだ置き換わってない」（「メディアの枠」）:
    /// 作者のページのメディアの札と、タグ別の左のまとまりも、メディア別と同じメニューで、その中の作品にまとめて行う。
    /// </summary>
    [Fact]
    public async Task CardMenu_ActsOnAnAuthorsMediaAndATagGroup()
    {
        var shell = Shell();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        var g = shell.AuthorItems.Single(a => a.Name == "架空作家G");
        var media = g.Media.Single(m => m.Label == "30_manga");
        var card = new AuthorMediaCard(g.Name, media.Label);

        shell.PrepareCardMenu(card);
        Assert.Equal($"「30__manga」の {media.Count} 件をまとめて変更", shell.CardSelectionText); // 「_」は下線の印にしない
        Assert.True(shell.CardIsAuthor && shell.CardCanReveal && shell.CardCanOpenInNewTab && !shell.CardIsTag);
        await shell.ToggleFavoriteCommand.ExecuteAsync(null);
        shell.EndCardMenu(card);
        Assert.Equal(media.Count, _library.ListWorks().Count(w => w.IsFavorite));

        shell.SelectedNav = shell.NavItems.Single(n => n.IsTags);
        var all = shell.TagTree.Single(n => n.Key == ShellViewModel.AllTagsGroup);
        var group = Assert.IsType<TagGroupCard>(shell.CardForTreeNode(all));
        shell.PrepareCardMenu(group);
        var tagged = _library.ListWorks().Count(w => w.Tags.Count > 0);
        Assert.Equal($"「すべて」の {tagged:N0} 件をまとめて変更", shell.CardSelectionText);
        Assert.False(shell.CardCanOpenInNewTab); // タグ別の中で切り替えるだけ
        shell.EndCardMenu(group);
    }

    /// <summary>実際の画面で、作者・タグのカードを右クリックすると CardMenu が出て、相手が決まる。</summary>
    private void RightClick_OnAuthorAndTagCards_OpensTheCardMenu() => StaRunner.Run(() =>
    {
        var shell = Shell(_ => _library.SetWorkTags(_library.ListWorks().First(w => AuthorFolders.Find(w.SourcePath) is not null), ["屋外"]));
        shell.LoadTagOriginsNow(); // 付け方の数があとから届いて、開いたツリーを作り直さないように
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var window = new System.Windows.Window { Content = view, Left = -10000, Top = -10000, Width = 1280, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            string Open(string name)
            {
                view.UpdateLayout();
                var card = Descendants(view).OfType<System.Windows.FrameworkElement>().First(e => e.Name == name && e.IsVisible);
                card.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right)
                    { RoutedEvent = System.Windows.UIElement.PreviewMouseRightButtonDownEvent });
                var menu = card.ContextMenu!;
                menu.PlacementTarget = card;
                menu.IsOpen = true;
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var text = shell.CardSelectionText;
                menu.IsOpen = false;
                return text;
            }
            shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
            Assert.Equal("「架空作家G」の 6 件をまとめて変更", Open("AuthorCard"));
            shell.SelectedNav = shell.NavItems.Single(n => n.Label == ShellViewModel.TagsLabel);
            shell.WhenTagsFiltered().GetAwaiter().GetResult();
            Assert.Equal("「屋外」の 1 件をまとめて変更", Open("TagCard"));

            // 左のツリーの作者・タグの行も同じメニュー
            string OpenTree(SideNodeKind kind)
            {
                foreach (var group in shell.TagTree.Concat(shell.AuthorTree))
                    group.IsExpanded = true;
                for (var i = 0; i < 20 && !Descendants(view).OfType<System.Windows.Controls.TreeViewItem>().Any(t => t.DataContext is SideTreeNode n && n.Kind == kind && t.IsVisible); i++)
                {
                    view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    view.UpdateLayout();
                }
                var item = Descendants(view).OfType<System.Windows.Controls.TreeViewItem>().First(t => t.DataContext is SideTreeNode n && n.Kind == kind && t.IsVisible);
                item.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right)
                    { RoutedEvent = System.Windows.UIElement.MouseRightButtonUpEvent });
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
                var text = shell.CardSelectionText;
                return text;
            }
            Assert.Matches("^「.+」の [0-9]+ 件をまとめて変更$", OpenTree(SideNodeKind.Tag));
            shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
            Assert.Matches("^「架空作家[GH]」の [0-9]+ 件をまとめて変更$", OpenTree(SideNodeKind.Author));
        }
        finally
        {
            window.Close();
        }
        return 0;
    });

    private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child))
                yield return d;
        }
    }

    [Fact]
    public void Xaml_CardMenuMatchesTheMediaCards()
    {
        var xaml = ShellXaml.Read();
        string Menu(string key)
        {
            var menu = xaml[xaml.IndexOf($"x:Key=\"{key}\"", StringComparison.Ordinal)..];
            return menu[..menu.IndexOf("</ContextMenu>", StringComparison.Ordinal)];
        }
        var card = Menu("CardMenu");
        foreach (var command in new[] { "ToggleFavoriteCommand", "EditTagsCommand", "TagWithAiCommand", "RemoveAiTagsCommand", "SetWorkAgeRatingCommand", "DestinationMenu", "DeleteCardCommand" })
            Assert.Contains(command, card);
        Assert.DoesNotContain("DeleteCommand", card);
        // 2026-11-27 ユーザー希望「評価と色ラベルの概念はいらないです」: 右クリックに評価・色ラベルを出さない
        Assert.DoesNotContain("SetRatingCommand", xaml);
        Assert.DoesNotContain("SetColorLabelCommand", xaml);
        Assert.DoesNotContain("x:Key=\"FolderMenu\"", xaml);
        Assert.DoesNotContain("x:Key=\"GroupMenu\"", xaml); // 2026-11-24: メディア別などのグループのカードも同じ CardMenu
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

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly AuthorTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void RightClick_OnAuthorAndTagCards_OpensTheCardMenu() => _tests.RightClick_OnAuthorAndTagCards_OpensTheCardMenu();
    }
}
