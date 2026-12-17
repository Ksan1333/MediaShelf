using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Collect;
using MediaShelf.App.Collect.Creators;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 作者別（作者の棚）と作者のページ（2026-12-16 作り直し。前は MediaPick の統合の段階4 のアーティストの画面）。
/// ここは手元のライブラリの側（作者の索引・@tmp の未登録の作者・作者のページの作品）と、画面の切り替え・描いた画面。
/// 登録した作者とつないだ一覧は <see cref="CreatorBookTests"/>、棚と見出しの部品は <see cref="CreatorShelfTests"/>。名前はすべて架空。
/// </summary>
public sealed class ArtistsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly FakeVolumeCatalog _volumes = new();

    public ArtistsTests()
    {
        _volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private Store OpenStore() => new(Path.Combine(_temp.Combine("data"), CollectImport.FileName));

    /// <param name="more">走査する前に、ライブラリのフォルダーに足すもの。</param>
    private ShellViewModel Shell(bool owned, Action<string>? more = null)
    {
        var root = DemoLibrary.Create(_temp.Combine("E"));
        DemoLibrary.AddAuthorFolders(root);
        DemoLibrary.AddTmpAuthors(root);
        more?.Invoke(root);
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
        if (owned)
            CollectImport.MarkOwned(OpenStore());
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: _temp.Combine("data"));
        TestShell.Flat(shell);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        return shell;
    }

    /// <summary>作者 H に、作品を 1 つ足して走査し直す（読み直しは呼ぶ側で）。</summary>
    private void AddWorkOfH(string name)
    {
        var root = _library.GetRoots().Single();
        var folder = Path.Combine(root.CurrentPath!, "30_manga", "作者^架空作家H");
        File.Copy(Path.Combine(folder, "架空の読み切り.zip"), Path.Combine(folder, name));
        _library.ScanRoot(root);
    }

    private static List<(string, int)> Counts(IEnumerable<AuthorMediaCount> media) => [.. media.Select(m => (m.Label, m.Count))];

    private static List<string> Titles(ShellViewModel shell) => [.. shell.Items.Cast<WorkRow>().Select(w => w.Title)];

    // ───────────── 作者の索引 ─────────────

    [Fact]
    public void AuthorsPage_IsTheArtistScreen_OnlyAfterTakeover()
    {
        var before = Shell(owned: false);
        Assert.True(before.IsAuthorCardsPage);
        Assert.False(before.IsArtistsPage);
        Assert.Equal(before.AuthorItems, before.VisibleAuthorItems);
        before.OpenAuthorByName("架空作家G"); // 引き継ぐ前でも、作者のページは開ける（サイドバーの一覧と前後の人は出さない）
        Assert.Equal(6, before.Items.Count);
        Assert.False(before.ShowAuthorParts);
        before.ShowNavPage(ShellViewModel.AuthorsLabel);

        var changed = new List<string?>();
        before.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        CollectImport.MarkOwned(OpenStore());
        before.RefreshArtistsAvailable();
        Assert.True(before.IsArtistsPage);
        Assert.False(before.IsAuthorCardsPage);
        // 2026-11-20 フリーズ対策 #2: 隠れた作者のカードの画面には並べない（作者のカードを作り直すたびに、隠れたカードまで作り直していた）
        Assert.NotEmpty(before.AuthorItems);
        Assert.Empty(before.VisibleAuthorItems);
        Assert.Contains(nameof(ShellViewModel.VisibleAuthorItems), changed);
        Assert.Contains(nameof(ShellViewModel.ShowAuthorParts), changed);
        Assert.Contains(nameof(ShellViewModel.SidebarShowsArtistList), changed);
    }

    [Fact]
    public void Authors_AreCountedByMedia_WithTheirNewestPictures()
    {
        var g = Shell(owned: true).AuthorItems.Single(a => a.Name == "架空作家G");

        Assert.Equal([("65_fan", 3), ("30_manga", 2), ("20_anime", 1)], Counts(g.Media)); // 多い順
        Assert.Equal("65_fan 3・30_manga 2・20_anime 1", g.MediaText);
        Assert.Equal(3, g.Covers.Count);
        Assert.True(g.Bytes > 0);
        Assert.NotEqual(default, g.LastArrived);
        // 4 つ以上のメディアに分かれている人は、多い 2 つと残りの数だけ
        var many = g with { Media = [new("画像", 1234), new("漫画", 40), new("動画", 3), new("音声", 2)] };
        Assert.Equal("画像 1,234・漫画 40・ほか 5", many.MediaText);
    }

    [Fact]
    public void TmpAuthors_ListsNamesUnderTmp_ExceptRegisteredOnes()
    {
        var shell = Shell(owned: true);

        var tmp = shell.TmpAuthors([]);
        Assert.Equal(["架空の投稿者", "架空サークルQ"], tmp.Select(t => t.Name)); // 作品の多い順
        Assert.Equal([("65_fan", 2)], Counts(tmp[0].Media));

        Assert.Equal(["架空サークルQ"], shell.TmpAuthors(["架空の投稿者"]).Select(t => t.Name));
        Assert.DoesNotContain(shell.AuthorItems, a => a.Name == "架空の投稿者"); // 作者のフォルダーの作者とは混ぜない
    }

    /// <summary>2026-12-16: 名前が同じなら 1 人。登録したあとに @tmp に届いた作品も、作者のフォルダーの作品と一緒に数えて並べる。</summary>
    [Fact]
    public void SameName_InTheAuthorFolderAndInTmp_IsOnePerson()
    {
        var shell = Shell(owned: true, more: root =>
        {
            var late = Path.Combine(root, @"30_manga\@tmp\架空作家H");
            Directory.CreateDirectory(late);
            File.Copy(Path.Combine(root, @"30_manga\@tmp\架空サークルQ\架空の表紙.png"), Path.Combine(late, "架空のあとから届いた絵.png"));
        });

        Assert.Equal(2, shell.AuthorItems.Single(a => a.Name == "架空作家H").Count);
        Assert.DoesNotContain(shell.TmpAuthors([]), a => a.Name == "架空作家H");
        shell.OpenAuthorByName("架空作家H");
        Assert.Equal(["架空のあとから届いた絵", "架空の読み切り"], Titles(shell).Order(StringComparer.Ordinal));
        Assert.Equal(2, shell.AuthorPage!.Count);
    }

    /// <summary>
    /// 2026-11-20 フリーズ対策 #2: 画面のスレッドでは、作者別を開いても作者の索引・カード・未登録の作者を画面のスレッドで作らない
    /// （裏で作ってから差し替え、AuthorsRebuilt で知らせる）。作っているあいだは前のカード（初めては空）。
    /// 作っているあいだに作品を読み直したら、前の結果は捨てて今の作品で作り直す。作っているあいだに作者のページを開いても、
    /// 索引ができるのを待たずに今の作品を並べる。
    /// </summary>
    [Fact]
    public void OnTheUiThread_AuthorsAreBuiltInTheBackground_ThenAnnounced() => UiThread.Run(async () =>
    {
        var shell = Shell(owned: true);
        var rebuilt = 0;
        shell.AuthorsRebuilt += (_, _) => rebuilt++;
        Assert.True(shell.IsBuildingAuthors);
        Assert.Empty(shell.AuthorItems); // まだ裏で作っている

        await shell.WhenAuthorsBuilt();

        Assert.False(shell.IsBuildingAuthors);
        Assert.Equal(1, rebuilt);
        Assert.NotNull(shell.AuthorItems.Single(a => a.Name == "架空作家G").Cover);
        Assert.Equal(["架空の投稿者", "架空サークルQ"], shell.TmpAuthors([]).Select(t => t.Name));

        // 作品を読み直す（作品の一覧が替わる）→ 裏で作り直す。作っているあいだにもう一度読み直したら、前の結果は使わない
        AddWorkOfH("架空の読み切り 2.zip");
        shell.Reload();
        var stale = shell.WhenAuthorsBuilt();
        shell.Reload(); // 前の分を裏で作っているあいだ（画面のスレッドは空いていない）に、もう一度読み直す
        await stale;
        await shell.WhenAuthorsBuilt();

        Assert.Equal(2, shell.AuthorItems.Single(a => a.Name == "架空作家H").Count);
        Assert.Equal(2, rebuilt); // 捨てた結果では知らせない

        // 作っているあいだに作者のページを開く: 待たずに、今の作品を並べる
        AddWorkOfH("架空の読み切り 3.zip");
        shell.Reload();
        Assert.True(shell.IsBuildingAuthors);
        shell.OpenAuthorByName("架空作家H");
        Assert.True(shell.IsBuildingAuthors);
        Assert.Equal(3, shell.Items.Count);
        Assert.Equal(3, shell.AuthorPage!.Count);
        await shell.WhenAuthorsBuilt();
        Assert.Equal(3, shell.AuthorItems.Single(a => a.Name == "架空作家H").Count);
        Assert.Equal(3, rebuilt);

        // 作者のページを見ているあいだに作品が増えた: サイドバーの一覧のために、作者の一覧も裏で作り直す
        AddWorkOfH("架空の読み切り 4.zip");
        shell.Reload();
        Assert.Equal(4, shell.Items.Count);
        await shell.WhenAuthorsBuilt();
        Assert.Equal(4, shell.AuthorItems.Single(a => a.Name == "架空作家H").Count);
        Assert.Equal(4, rebuilt);
    });

    /// <summary>作者を選ぶたびに全作品を調べない（索引を使い回す）。作品を読み直したら索引も作り直す。</summary>
    [Fact]
    public void AuthorPage_FollowsReloads()
    {
        var shell = Shell(owned: true);
        shell.OpenAuthorByName("架空作家H");
        Assert.Equal(1, shell.AuthorPage!.Count);

        AddWorkOfH("架空の読み切り 2.zip");
        shell.Reload();

        Assert.Equal(2, shell.AuthorPage!.Count);
        Assert.Equal(2, shell.Items.Count);
    }

    // ───────────── 作者のページ ─────────────

    /// <summary>
    /// 2026-12-16: 開いたら、その人の作品がすぐ全部並ぶ（前はメディアのカードが並び、ダブルクリックしないと作品が出なかった）。見出しの下の札で、メディアごとに絞る。
    /// </summary>
    [Fact]
    public void AuthorPage_ShowsEveryWorkAtOnce_AndTheChipsNarrowByMedia()
    {
        var shell = Shell(owned: true);

        shell.OpenAuthorByName("架空作家G");

        Assert.True(shell.IsAuthorView);
        Assert.False(shell.CanGroup); // グループには分けない
        Assert.Equal(6, shell.Items.OfType<WorkRow>().Count());
        var page = shell.AuthorPage!;
        Assert.Equal(("架空作家G", 6, (string?)null), (page.Name, page.Count, page.OpenMedia));
        Assert.Equal([("65_fan", 3), ("30_manga", 2), ("20_anime", 1)], Counts(page.Media));
        Assert.NotNull(page.Backdrop);
        Assert.Equal(["作者別", "架空作家G"], shell.GroupCrumbs.Select(c => c.Label));
        Assert.IsType<AuthorHeaderRow>(shell.Rows[0]); // 見出しは、作品と一緒にスクロールする

        shell.ShowAuthorMedia("30_manga");

        Assert.Equal(["架空の短編集 第1巻", "架空の短編集 第2巻"], Titles(shell).Order(StringComparer.Ordinal));
        Assert.Equal("30_manga", page.OpenMedia);
        Assert.Same(page, shell.AuthorPage); // 見出しは同じまま（作り直さない）
        Assert.Equal(6, page.Count);
        Assert.Equal(["作者別", "架空作家G", "30_manga"], shell.GroupCrumbs.Select(c => c.Label));

        shell.ShowAuthorMedia(null);
        Assert.Equal(6, shell.Items.Count);

        // メディアを選んだまま、ほかの人のページへ: 全部から
        shell.OpenAuthorMedia("架空作家G", "20_anime");
        Assert.Single(shell.Items);
        shell.OpenAuthorByName("架空作家H");
        Assert.Null(shell.AuthorPage!.OpenMedia);
        Assert.Equal(["架空の読み切り"], Titles(shell));

        shell.ShowNavPage(ShellViewModel.AuthorsLabel);
        Assert.True(shell.IsArtistsPage);
        Assert.Null(shell.AuthorPage);
    }

    /// <summary>
    /// 2026-11-12 ユーザー希望「未登録の作者をタップしたらその人の作品が見れるようにしてほしい。でないとどんな人か分からない」: @tmp の人も同じページで開く。
    /// </summary>
    [Fact]
    public void TmpAuthor_HasTheSamePage()
    {
        var shell = Shell(owned: true);

        shell.OpenAuthorByName("架空の投稿者");

        Assert.True(shell.IsAuthorView);
        Assert.Equal(2, shell.Items.OfType<WorkRow>().Count());
        Assert.Equal([("65_fan", 2)], Counts(shell.AuthorPage!.Media));
    }

    /// <summary>検索とお気に入りなどの絞り込みは並べる作品だけに効き、見出しの件数は変わらない。</summary>
    [Fact]
    public void AuthorPage_SearchAndFiltersNarrowTheWorks_NotTheHeader()
    {
        var shell = Shell(owned: true);
        _library.SetFavorite([_library.ListWorks().Single(w => w.Title == "架空の短編集 第2巻")], true);
        shell.Reload();
        shell.SearchText = "架空の読み切り";
        shell.OpenAuthorByName("架空作家G");
        Assert.Equal("", shell.SearchText); // 前の画面で探していた言葉は持ち込まない
        Assert.Equal(6, shell.Items.Count);

        shell.SearchText = "短編集";
        Assert.Equal(2, shell.Items.Count);
        shell.FavoritesOnly = true;
        Assert.Equal(["架空の短編集 第2巻"], Titles(shell));
        shell.SearchText = "";
        Assert.Equal(["架空の短編集 第2巻"], Titles(shell));

        Assert.Equal(6, shell.AuthorPage!.Count);
        Assert.Equal(3, shell.AuthorPage.Media.Count);
        shell.ShowAuthorMedia("65_fan");
        Assert.Empty(shell.Items);
        Assert.Equal("条件に合う作品はありません。", shell.EmptyMessage);
        shell.FavoritesOnly = false;
        Assert.Equal(3, shell.Items.Count);
        shell.OpenAuthorByName("架空の作品のない人");
        Assert.Equal("手元には、まだ作品がありません。", shell.EmptyMessage);
        Assert.Equal(0, shell.AuthorPage!.Count);
    }

    /// <summary>作者のページの並べ方は、ほかの一覧とは別に 1 つ覚える（はじめは新しい順・絵の形のまま。どの人のページでも同じ）。</summary>
    [Fact]
    public void AuthorPage_RemembersItsOwnLook()
    {
        var shell = Shell(owned: true);
        var hub = shell.NavItems.Single(n => n.Label == ShellViewModel.MediaHubLabel);
        shell.SelectedNav = hub;
        var common = (shell.IsGridView, shell.IsMasonry, shell.SortBy, shell.SortDescending);
        Assert.False(shell.IsWall);

        shell.OpenAuthorByName("架空作家G");
        Assert.True(shell.IsMasonryShown && shell.IsWall && shell.WallRowHeight > 0);
        Assert.Equal((SortBy.Date, true, "新しい順"), (shell.SortBy, shell.SortDescending, shell.SortShortLabel));
        shell.ShowListCommand.Execute(null);
        shell.SetSortByCommand.Execute(SortBy.Name);

        shell.OpenAuthorByName("架空作家H");
        Assert.False(shell.IsGridView);
        Assert.Equal(SortBy.Name, shell.SortBy);
        shell.SelectedNav = hub;
        Assert.Equal(common, (shell.IsGridView, shell.IsMasonry, shell.SortBy, shell.SortDescending));
        Assert.False(shell.IsWall);
        shell.OpenAuthorByName("架空作家G");
        Assert.False(shell.IsGridView);
        Assert.Equal(SortBy.Name, shell.SortBy);
    }

    /// <summary>
    /// 2026-11-12 ユーザー指摘「ギャラリーとビュワー一覧の並びが違う」: 作者のページから開いた作品は、ビューアの左の一覧と前後の送りも、そのページと同じ並び。
    /// 2026-11-13 ユーザー指摘「ビュワーから戻った時に…アーティストページまで戻っちゃう」: 閉じたら、見ていたメディアのまま。
    /// </summary>
    [Fact]
    public void OpeningAWork_UsesThePagesOrderInTheViewer_AndComesBackToTheSamePlace() => UiThread.Run(async () =>
    {
        var shell = Shell(owned: true);
        shell.OpenAuthorMedia("架空作家G", "65_fan");
        shell.SetSortByCommand.Execute(SortBy.Name);
        shell.SortDescendingOrderCommand.Execute(null); // 名前の逆順でも、その順で送る
        var shown = shell.Items.Cast<WorkRow>().ToList();
        Assert.Equal(3, shown.Count);

        await shell.OpenItemCommand.ExecuteAsync(shown[1]);

        Assert.NotNull(shell.Viewer);
        Assert.Equal(shown.Select(w => w.Work.Id), shell.ViewerItems.Select(w => w.Work.Id));
        Assert.Equal("架空作家G · 65_fan（3）", shell.ViewerItemsText);
        Assert.Equal(1, shell.Viewer!.CurrentPage);
        shell.Viewer.ShowPage(2);
        Assert.Equal(shown[2].Work.Id, shell.ViewerCurrent!.Work.Id); // 次へ送ると、ページの次の作品

        shell.CloseViewerCommand.Execute(null);
        Assert.True(shell.IsAuthorView);
        Assert.Equal("65_fan", shell.AuthorPage!.OpenMedia);
        Assert.Equal(shown, shell.Items);
    });

    /// <summary>
    /// 2026-11-13 ユーザー指摘「たまに勝手にメディアからアーティストに戻っちゃう」: 一覧を読み直しても、選んでいたメディアのまま。なくなったメディアでは絞らない。
    /// </summary>
    [Fact]
    public void AuthorPage_KeepsTheChosenMediaWhenReloaded()
    {
        var shell = Shell(owned: true);
        shell.OpenAuthorMedia("架空作家G", "20_anime");

        shell.Reload();

        Assert.Equal("20_anime", shell.AuthorPage!.OpenMedia);
        Assert.Single(shell.Items);

        var root = _library.GetRoots().Single();
        Directory.Delete(Path.Combine(root.CurrentPath!, "20_anime", "作者^架空作家G"), recursive: true);
        _library.ScanRoot(root);
        shell.Reload();
        Assert.Null(shell.AuthorPage!.OpenMedia);
        Assert.Equal(5, shell.Items.Count);
    }

    // ───────────── 画面 ─────────────

    private static CreatorDesk DeskOf(ShellView view, ShellViewModel shell)
    {
        _ = view;
        return shell.Creators ?? throw new InvalidOperationException("作者の一覧がありません");
    }

    private static IEnumerable<T> Find<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T found)
                yield return found;
            foreach (var inner in Find<T>(child))
                yield return inner;
        }
    }

    /// <summary>
    /// 2026-11-13 ユーザー希望「作者別とタグ別でも出るようにしてよ」: 作者のカードの右クリックも、メディア別と同じメニュー（CardMenu）に、作者の登録の操作を足したもの。
    /// 手元に作品のない人は、登録の操作だけ。
    /// </summary>
    private void RightClick_UsesTheCardMenu_WithTheCreatorsItems() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        OpenStore().SaveCreator(null, new CreatorDraft("架空の作品のない人", null, null, false, [], []));
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);
        var desk = DeskOf(view, shell);

        var menu = desk.MenuFor(desk.Book.FindByName("架空作家G")!, view);
        Assert.Equal("架空作家G", Assert.IsType<AuthorItem>(menu.DataContext).Name);
        Assert.Same(shell, view.Tag);
        var creatorItems = menu.Items.Cast<object>().SkipWhile(i => i is not MenuItem { Header: "作者に登録…" }).OfType<MenuItem>().Select(i => (string)i.Header).ToList();
        Assert.Equal(["作者に登録…", "名前で探す", "ほかの作者と統合…"], creatorItems);
        Assert.True(menu.Items.Count > 8); // お気に入り・タグ・年齢区分・入れる先なども同じメニューにある
        Assert.Equal(menu.Items.Count, desk.MenuFor(desk.Book.FindByName("架空作家G")!, view).Items.Count); // 何度開いても、足した項目が重ならない

        var none = desk.MenuFor(desk.Book.FindByName("架空の作品のない人")!, view);
        Assert.Null(none.DataContext as AuthorItem);
        Assert.Equal(["開く", "新しいタブで開く", "作者の登録を編集…", "作者をお気に入りにする", "確認済みにする", "名前で探す", "アイコンを取り直す", "ほかの作者と統合…", "作者の登録を削除…"],
            none.Items.OfType<MenuItem>().Select(i => (string)i.Header));
        return 0;
    });

    /// <summary>2026-12-15: お気に入りの星があっても、サイドバーの一覧で名前が切れない（前は「架空作…」と 3 文字しか見えなかった）。今見ている人を選んだ形にする。</summary>
    private void SidebarList_ShowsTheWholeName_AndTheCurrentPerson() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        OpenStore().SaveCreator(null, new CreatorDraft("架空作家G", "イラスト", null, true, [], []));
        shell.OpenAuthorByName("架空作家G");
        Assert.True(shell.SidebarShowsArtistList);
        var view = new ShellView { DataContext = shell };
        UiThread.Layout(view, 1280, 800);

        var list = Assert.IsType<CreatorList>(((ContentControl)view.FindPart("ArtistsSideHost")!).Content).People;
        Assert.Equal("架空作家G", Assert.IsType<ArtistRow>(list.SelectedItem).Name);
        var item = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem);
        var name = Find<TextBlock>(item).Single(t => t.Text == "架空作家G");
        var whole = new TextBlock { Text = name.Text, FontFamily = name.FontFamily, FontSize = name.FontSize, FontWeight = name.FontWeight };
        whole.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(name.ActualWidth >= whole.DesiredSize.Width, $"名前の幅 {name.ActualWidth:0} が、文字の幅 {whole.DesiredSize.Width:0} より狭い");
        Assert.Contains(Find<TextBlock>(item), t => t.Text == "6作品"); // 狭いので、メディアが 2 つ以上なら合計だけ。内訳は乗せると出る
        Assert.Contains("65_fan 3・30_manga 2・20_anime 1", (string)item.ToolTip, StringComparison.Ordinal);

        // 一覧から選ぶと、その人のページへ。前・次の人も同じ並び
        list.SelectedItem = list.Items.Cast<ArtistRow>().Single(r => r.Name == "架空作家H");
        Assert.Equal("架空作家H", shell.AuthorPage!.Name);
        Assert.False(shell.StepAuthorCommand.CanExecute("1")); // 最後の人
        Assert.True(shell.StepAuthorCommand.CanExecute("-1"));
        shell.StepAuthorCommand.Execute("-1");
        Assert.Equal("架空作家G", shell.AuthorPage!.Name);
        Assert.Equal("架空作家G", ((ArtistRow)list.SelectedItem).Name);

        shell.ShowNavPage(ShellViewModel.AuthorsLabel); // 棚では、ふだんのフォルダーのツリー
        Assert.False(shell.SidebarShowsArtistList);
        Assert.True(shell.SidebarShowsDiskTree);
        return 0;
    });

    /// <summary>2026-12-16: 作者のページ（新しい順）でも、日付の列を作れる。作者別は、最近届いた順のときだけ。</summary>
    private void AuthorPages_HaveTheDateRail() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        var view = new ShellView { DataContext = shell };
        var page = (ArtistsPage)((ContentControl)view.FindName("ArtistsHost")).Content;
        Assert.Equal(System.Windows.Visibility.Collapsed, ((DayRail)page.FindName("Rail")).Visibility); // 名前順
        shell.OpenAuthorByName("架空作家G");
        Assert.Equal((SortBy.Date, true), (shell.SortBy, shell.SortDescending));
        var (items, marks) = shell.RailOfItems();
        Assert.Equal(6, items.Count);
        Assert.Equal(marks.OrderByDescending(m => m.Key, StringComparer.Ordinal), marks);
        return 0;
    });

    /// <summary>2026-12-15: 作者別でも、Ctrl+F でその画面の検索欄へ移る。作者のページでは、その人の作品を探す欄。</summary>
    private void CtrlF_GoesToTheSearchBoxOfThePage() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        var view = new ShellView { DataContext = shell };
        Assert.True(shell.IsArtistsPage);
        var page = (ArtistsPage)((ContentControl)view.FindName("ArtistsHost")).Content;
        Assert.Same(page.SearchBox, view.SearchBoxOf(shell));
        shell.OpenAuthorByName("架空作家G");
        Assert.Same(view.FindPart("GallerySearchBox")!, view.SearchBoxOf(shell));
        Assert.Equal("架空作家G の作品を検索（Ctrl+F）", shell.SearchHint);
        shell.SelectedNav = shell.NavItems.First(n => n.IsTags);
        Assert.Same(view.FindPart("TagSearchBox")!, view.SearchBoxOf(shell));
        shell.SelectedNav = shell.NavItems.First(n => n.IsSettings);
        Assert.Same(view.FindPart("SettingsSearchBox")!, view.SearchBoxOf(shell)); // 2026-12-16: 設定を探す
        return 0;
    });

    /// <summary>
    /// 2026-11-20 フリーズ対策 #2: 作者の一覧は、集めるの記録を裏で読み、手元の作者の索引を裏で作っていればできるのを待ってから作る（そのあいだ画面のスレッドは待たない）。
    /// 読んでいるあいだにもう一度読み直したら、前の結果は使わない。ほかの画面にいるあいだに変わった登録は、戻ったときに読み直す。
    /// </summary>
    private void Creators_AreReadInTheBackground() => UiThread.Run(async () =>
    {
        var shell = Shell(owned: true);
        var store = OpenStore();
        store.SaveCreator(null, new CreatorDraft("架空の新しい作者", null, null, false, ["架空のタグ甲"], []));
        var view = new ShellView { DataContext = shell };
        var desk = DeskOf(view, shell);
        Assert.False(desk.IsLoaded); // まだ裏で読んでいる
        Assert.Empty(desk.Book.People);
        var arranged = 0;
        desk.Arranged += _ => arranged++;

        await Until(() => desk.IsLoaded);

        Assert.False(shell.IsBuildingAuthors);
        Assert.Equal(1, arranged);
        Assert.Equal(6, desk.Book.FindByName("架空作家G")!.LocalCount); // 手元の作品の数は、索引ができてから数えた
        Assert.Equal(1, desk.Book.FindByName("架空作家H")!.LocalCount); // 手元のフォルダーだけの人も出る
        Assert.Contains(desk.Book.People, r => r.Name == "架空の新しい作者" && r.IsRegistered);

        // 続けて 2 回読み直す: 先の結果では作り直さない
        store.SaveCreator(null, new CreatorDraft("架空のもう一人", null, null, false, [], []));
        var stale = desk.LoadAsync();
        await desk.LoadAsync();
        await stale;
        Assert.Equal(2, arranged);
        Assert.NotNull(desk.Book.FindByName("架空のもう一人"));

        // ほかの画面から戻ったら読み直す。作者のページとの行き来では読み直さない
        shell.SelectedNav = shell.NavItems.First(n => n.IsHome);
        store.SaveCreator(null, new CreatorDraft("架空の三人目", null, null, false, [], []));
        shell.ShowNavPage(ShellViewModel.AuthorsLabel);
        await Until(() => desk.Book.FindByName("架空の三人目") is not null);
        var people = desk.Book.People;
        shell.OpenAuthorByName("架空作家G");
        shell.ShowNavPage(ShellViewModel.AuthorsLabel);
        await Task.Delay(50);
        Assert.Same(people, desk.Book.People);

        static async Task Until(Func<bool> done)
        {
            for (var i = 0; i < 500 && !done(); i++)
                await Task.Delay(10);
            Assert.True(done());
        }
    });

    /// <summary>
    /// 2026-12-16: 2 つ目の窓で作者別を開いても落ちない（前はアプリに 1 つだけの画面を、両方の窓に入れようとしていた）。絞り込みは窓ごと、登録はどの窓にも出る。
    /// </summary>
    private void EachWindow_HasItsOwnShelf() => StaRunner.Run(() =>
    {
        var main = Shell(owned: true);
        var group = new ShellWindowGroup(main);
        var first = new ShellView { DataContext = main };
        UiThread.Layout(first, 1280, 800);
        main.OpenNavInNewTabCommand.Execute(main.NavItems.Single(n => n.IsAuthors));
        Assert.True(main.CanDetachTab(main.ActiveTab)); // 作者別のタブも、別の窓に分けられる
        var other = group.CreateDetached();
        other.AttachTab(main.TakeTab(main.ActiveTab)!, replaceStart: true);
        var second = new ShellView { DataContext = other };
        UiThread.Layout(second, 1280, 800);
        Assert.True(main.IsArtistsPage && other.IsArtistsPage);

        var (one, two) = (DeskOf(first, main), DeskOf(second, other));
        Assert.NotSame(one, two);
        var shelves = new[] { first, second }.Select(v => ((ContentControl)v.FindName("ArtistsHost")).Content).ToList();
        Assert.All(shelves, s => Assert.IsType<ArtistsPage>(s));
        Assert.NotSame(shelves[0], shelves[1]);
        two.SetFilter(new CreatorFilter(Text: "作家H"));
        Assert.Equal(["架空作家H"], two.Book.Shown.Select(p => p.Name));
        Assert.Equal(["架空作家G", "架空作家H"], one.Book.Shown.Select(p => p.Name));

        OpenStore().SaveCreator(null, new CreatorDraft("架空作家H", null, null, false, [], []));
        one.ToggleFavorite(one.Book.FindByName("架空作家H")!); // 登録を知らないので、まだ何もしない
        Assert.False(two.Book.FindByName("架空作家H")!.IsRegistered);
        one.LoadAsync().GetAwaiter().GetResult();
        one.ToggleFavorite(one.Book.FindByName("架空作家H")!);
        Assert.True(one.Book.FindByName("架空作家H")!.IsFavorite);
        Assert.True(two.Book.FindByName("架空作家H")!.IsFavorite);
        return 0;
    });

    /// <summary>描いた画面: 棚（作品の絵の入ったカードと、未登録の人の知らせ）・作者のページ（見出しと作品）・未登録の人のページ（作者に登録）。</summary>
    private void Screens_AreDrawn()
    {
        uint[] Draw(string scene, string? open = null)
        {
            var path = Path.Combine(_temp.Path, $"artists-{Guid.NewGuid():N}.png");
            return StaRunner.Run(() =>
            {
                SnapshotScenario.Run(new SnapshotOptions(path, 1440, 900, 1.0, Demo: true) { Page = ShellViewModel.AuthorsLabel, SettingsTab = scene, Open = open });
                return Pixels(path);
            });
        }
        static int Count(IEnumerable<uint> pixels, uint color) => pixels.Count(p => (p & 0xFFFFFF) == color);
        const uint button = 0x0071E3, chosen = 0x18334E, chosenEdge = 0x0A84FF; // 青いボタン・選んだものの地と枠

        var shelf = Draw("作者の棚");
        Assert.True(Count(Area(shelf, 1300, 92, 118, 34), button) > 1000); // 「作者を登録」
        Assert.True(Count(Area(shelf, 1274, 145, 98, 32), button) > 1000); // 「見て登録する」
        Assert.True(Count(Area(shelf, 248, 92, 80, 32), chosen) > 500 && Count(Area(shelf, 248, 92, 80, 32), chosenEdge) > 50); // 選んでいる札「すべて」
        Assert.Equal(0, Count(Area(shelf, 337, 92, 820, 32), chosen)); // ほかの札は選んでいない
        Assert.True(Area(shelf, 248, 200, 1160, 130).Distinct().Count() > 2000); // カードの絵

        var page = Draw("作者のページ");
        Assert.Equal(0, Count(Area(page, 248, 92, 1170, 176), button)); // 登録して確かめた人の見出しには、青いボタンがない
        Assert.True(Area(page, 248, 324, 1160, 240).Distinct().Count() > 2000); // 開いてすぐ、作品が並ぶ
        // サイドバーの一覧（y=664〜782）の、今の人。どこまで動いているかは並べる順で少し変わるので、行がまるごと見えていることを確かめる
        Assert.True(Count(Area(page, 9, 664, 198, 118), chosen) > 6500, $"今の人の行が見えていない: {Count(Area(page, 9, 664, 198, 118), chosen)}");

        var stranger = Draw("作者のページ", open: "架空の投稿者");
        Assert.True(Count(Area(stranger, 1237, 178, 113, 34), button) > 1000); // 「作者に登録」
    }

    private static IEnumerable<uint> Area(uint[] pixels, int x, int y, int width, int height) =>
        Enumerable.Range(y, height).SelectMany(row => Enumerable.Range(x, width).Select(col => pixels[row * 1440 + col]));

    private static uint[] Pixels(string path)
    {
        var decoder = new PngBitmapDecoder(new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var bitmap = new FormatConvertedBitmap(decoder.Frames[0], PixelFormats.Bgra32, null, 0);
        var pixels = new uint[bitmap.PixelWidth * bitmap.PixelHeight];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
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
        private readonly ArtistsTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void RightClick_UsesTheCardMenu_WithTheCreatorsItems() => _tests.RightClick_UsesTheCardMenu_WithTheCreatorsItems();

        [Fact]
        public void SidebarList_ShowsTheWholeName_AndTheCurrentPerson() => _tests.SidebarList_ShowsTheWholeName_AndTheCurrentPerson();

        [Fact]
        public void AuthorPages_HaveTheDateRail() => _tests.AuthorPages_HaveTheDateRail();

        [Fact]
        public void CtrlF_GoesToTheSearchBoxOfThePage() => _tests.CtrlF_GoesToTheSearchBoxOfThePage();

        [Fact]
        public void Creators_AreReadInTheBackground() => _tests.Creators_AreReadInTheBackground();

        [Fact]
        public void EachWindow_HasItsOwnShelf() => _tests.EachWindow_HasItsOwnShelf();

        [Fact]
        public void Screens_AreDrawn() => _tests.Screens_AreDrawn();
    }
}
