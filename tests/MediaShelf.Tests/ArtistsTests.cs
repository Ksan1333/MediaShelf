using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Collecting;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// アーティストの画面（MediaPick の統合の段階4。2026-11-11）。作者別で、集めるの作者とライブラリの「作者^名前」のフォルダーを 1 画面に出す。
/// ここは手元のライブラリの側（作者のフォルダーのメディアごとのまとめ・@tmp の未登録の作者・画面の切り替え）と、描いた画面。名前はすべて架空。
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

    private ShellViewModel Shell(bool owned)
    {
        var root = DemoLibrary.Create(_temp.Combine("E"));
        DemoLibrary.AddAuthorFolders(root);
        DemoLibrary.AddTmpAuthors(root);
        _library.AddRoot(root);
        _library.ScanRoot(_library.GetRoots().Single());
        var data = _temp.Combine("data");
        if (owned)
            CollectImport.MarkOwned(new Store(Path.Combine(data, CollectImport.FileName)));
        var shell = new ShellViewModel(_library, new NullOpener(), new Dialogs(), dataDirectory: data);
        TestShell.Flat(shell);
        shell.Reload();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsAuthors);
        return shell;
    }

    [Fact]
    public void AuthorsPage_IsTheArtistScreen_OnlyAfterTakeover()
    {
        var before = Shell(owned: false);
        Assert.True(before.IsAuthorCardsPage);
        Assert.False(before.IsArtistsPage);
        Assert.Equal(before.AuthorItems, before.VisibleAuthorItems);

        var changed = new List<string?>();
        before.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        CollectImport.MarkOwned(new Store(Path.Combine(_temp.Combine("data"), CollectImport.FileName)));
        before.RefreshArtistsAvailable();
        Assert.True(before.IsArtistsPage);
        Assert.False(before.IsAuthorCardsPage);
        // 2026-11-20 フリーズ対策 #2: 隠れた作者のカードの画面には並べない（作者のカードを作り直すたびに、隠れたカードまで作り直していた）
        Assert.NotEmpty(before.AuthorItems);
        Assert.Empty(before.VisibleAuthorItems);
        Assert.Contains(nameof(ShellViewModel.VisibleAuthorItems), changed);
    }

    [Fact]
    public void AuthorMedia_GroupsTheAuthorFoldersByMedia()
    {
        var shell = Shell(owned: true);
        var key = shell.AuthorItems.Single(a => a.Name == "架空作家G").Key;

        var media = shell.AuthorMedia(key);

        Assert.Equal(["20_anime", "30_manga", "65_fan"], media.Select(m => m.Label));
        Assert.Equal([1, 2, 3], media.Select(m => m.Count));
        Assert.Equal(@"30_manga\作者^架空作家G", media[1].PathText);
        Assert.All(media, m => Assert.InRange(m.Covers.Count, 1, 3));
        Assert.True(media.Sum(m => m.Bytes) > 0);
    }

    [Fact]
    public void TmpAuthors_ListsNamesUnderTmp_ExceptRegisteredOnes()
    {
        var shell = Shell(owned: true);

        var tmp = shell.TmpAuthors([]);
        Assert.Equal(["架空の投稿者", "架空サークルQ"], tmp.Select(t => t.Name)); // 作品の多い順
        Assert.Equal(2, tmp[0].Count);
        Assert.Equal(@"65_fan\@tmp", Assert.Single(tmp[0].Places));

        Assert.Equal(["架空サークルQ"], shell.TmpAuthors(["架空の投稿者"]).Select(t => t.Name));
    }

    /// <summary>
    /// 2026-11-20 フリーズ対策 #2: 画面のスレッドでは、作者別を開いても作者の索引・カード・未登録の作者を画面のスレッドで作らない
    /// （裏で作ってから差し替え、AuthorsRebuilt で知らせる）。作っているあいだは前のカード（初めては空）。
    /// 作っているあいだに作品を読み直したら、前の結果は捨てて今の作品で作り直す。作っているあいだに作者の詳しい欄が索引を使うときは、
    /// 画面のスレッドでもう一度作らず、裏の索引ができるのを待って使う。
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
        var root = _library.GetRoots().Single();
        var folder = Path.Combine(root.CurrentPath!, "30_manga", "作者^架空作家H");
        File.Copy(Path.Combine(folder, "架空の読み切り.zip"), Path.Combine(folder, "架空の読み切り 2.zip"));
        _library.ScanRoot(root);
        shell.Reload();
        var stale = shell.WhenAuthorsBuilt();
        shell.Reload(); // 前の分を裏で作っているあいだ（画面のスレッドは空いていない）に、もう一度読み直す
        await stale;
        await shell.WhenAuthorsBuilt();

        Assert.Equal(2, shell.AuthorItems.Single(a => a.Name == "架空作家H").Count);
        Assert.Equal(2, rebuilt); // 捨てた結果では知らせない

        // 作っているあいだに作者の詳しい欄（メディア別のカード）を出す: 裏の索引ができるのを待って、今の作品で返す
        File.Copy(Path.Combine(folder, "架空の読み切り.zip"), Path.Combine(folder, "架空の読み切り 3.zip"));
        _library.ScanRoot(root);
        shell.Reload();
        Assert.True(shell.IsBuildingAuthors);
        var key = shell.AuthorItems.Single(a => a.Name == "架空作家H").Key; // カードはまだ前のまま
        Assert.Equal(3, shell.AuthorMedia(key).Sum(m => m.Count));
        await shell.WhenAuthorsBuilt();
        Assert.Equal(3, shell.AuthorItems.Single(a => a.Name == "架空作家H").Count);
        Assert.Equal(3, rebuilt);
    });

    /// <summary>
    /// 2026-11-12 ユーザー希望「未登録の作者をタップしたらその人の作品が見れるようにしてほしい。でないとどんな人か分からない」:
    /// @tmp の作者も作者の索引に入れ、メディアのカード・作品を出す。ギャラリー（作者別 › 名前）には出ないので、その入口は出さない。
    /// </summary>
    private void TmpAuthor_HasMediaAndWorks_LikeAnAuthorFolder()
    {
        var shell = Shell(owned: true);
        var key = ShellViewModel.TmpAuthorKey("架空の投稿者");

        var media = Assert.Single(shell.AuthorMedia(key));
        Assert.Equal("65_fan", media.Label);
        Assert.Equal(2, media.Count);
        Assert.False(media.InGallery);
        Assert.Equal(@"65_fan\@tmp\架空の投稿者", media.PathText);
        Assert.Equal(2, shell.AuthorMediaWorks(key, "65_fan").Count);
        Assert.All(shell.AuthorMedia(shell.AuthorItems.Single(a => a.Name == "架空作家G").Key), m => Assert.True(m.InGallery));
        Assert.DoesNotContain(shell.AuthorItems, a => a.Name == "架空の投稿者"); // 作者のフォルダーの作者とは混ぜない

        var path = Path.Combine(_temp.Path, "artists-tmp.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1440, 900, 1.0, Demo: true) { Page = ShellViewModel.AuthorsLabel, SettingsTab = "アーティストの未登録" });
            return 0;
        });
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void OpenAuthorMedia_OpensTheAuthorView_InsideTheMedia()
    {
        var shell = Shell(owned: true);
        var key = shell.AuthorItems.Single(a => a.Name == "架空作家G").Key;

        shell.OpenAuthorMedia(key, "架空作家G", "30_manga");

        Assert.True(shell.IsAuthorView);
        Assert.Equal(2, shell.Items.Count);
        shell.ShowNavPage(ShellViewModel.AuthorsLabel);
        Assert.True(shell.IsArtistsPage);
    }

    /// <summary>2026-11-12: メディアのカードをダブルクリックしたら、詳しい欄の中にそのメディアの作品だけを並べる。</summary>
    private void AuthorMediaWorks_AreOnlyThatMediasWorks_AndCanBeShownInsideTheDetail()
    {
        var shell = Shell(owned: true);
        var key = shell.AuthorItems.Single(a => a.Name == "架空作家G").Key;

        Assert.Equal(["架空の短編集 第1巻", "架空の短編集 第2巻"], shell.AuthorMediaWorks(key, "30_manga").Select(w => w.Title));
        Assert.Equal(3, shell.AuthorMediaWorks(key, "65_fan").Count);
        Assert.Empty(shell.AuthorMediaWorks(key, "10_video"));
        Assert.False(shell.IsAuthorView); // 作者別の画面のまま

        var path = Path.Combine(_temp.Path, "artists-media.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(path, 1440, 900, 1.0, Demo: true) { Page = ShellViewModel.AuthorsLabel, SettingsTab = "アーティストのメディア" });
            return 0;
        });
        var pixels = StaRunner.Run(() => Pixels(path));
        // 2026-11-27 ユーザー希望「作者一覧をサイドバーに移してしまうとか」: 作者の一覧はサイドバーの下の段、検索の段は検索バーの場所へ移し、詳細は左へ 292・上へ 48 ずれた
        Assert.Contains(Area(pixels, 308, 577, 130, 95), p => (p & 0xFFFFFF) != (pixels[640 * 1440 + 1000] & 0xFFFFFF)); // 作品のサムネイル
    }

    /// <summary>
    /// 2026-11-12 ユーザー指摘「ギャラリーとビュワー一覧の並びが違う」: 詳しい欄から開いた作品は、ビューアの左の一覧と前後の送りも欄と同じ並び
    /// （裏の作者別の画面の一覧ではない）。
    /// </summary>
    [Fact]
    public void OpeningAWorkFromTheDetail_UsesTheDetailsOrderInTheViewer() => UiThread.Run(async () =>
    {
        var shell = Shell(owned: true);
        await shell.WhenAuthorsBuilt(); // 画面のスレッドでは、作者のカードは裏で作る（2026-11-20 #2）
        var key = shell.AuthorItems.Single(a => a.Name == "架空作家G").Key;
        var shown = shell.AuthorMediaWorks(key, "65_fan").Reverse().ToList(); // 欄の並び（名前の逆順でも、その順で送る）

        await shell.OpenWorkAsync(shown[1], shown, "架空作家G · 65_fan");

        Assert.NotNull(shell.Viewer);
        Assert.Equal(shown.Select(w => w.Work.Id), shell.ViewerItems.Select(w => w.Work.Id));
        Assert.StartsWith("架空作家G · 65_fan", shell.ViewerItemsText);
        Assert.Equal(1, shell.Viewer!.CurrentPage);
        shell.Viewer.ShowPage(2);
        Assert.Equal(shown[2].Work.Id, shell.ViewerCurrent!.Work.Id); // 次へ送ると、欄の次の作品
    });

    /// <summary>作者を選ぶたびに全作品を調べない（索引を使い回す）。作品を読み直したら索引も作り直す。</summary>
    [Fact]
    public void AuthorIndex_FollowsReloads()
    {
        var shell = Shell(owned: true);
        var key = shell.AuthorItems.Single(a => a.Name == "架空作家H").Key;
        Assert.Equal(1, shell.AuthorMedia(key).Sum(m => m.Count));

        var root = _library.GetRoots().Single();
        var folder = Path.Combine(root.CurrentPath!, "30_manga", "作者^架空作家H");
        File.Copy(Path.Combine(folder, "架空の読み切り.zip"), Path.Combine(folder, "架空の読み切り 2.zip"));
        _library.ScanRoot(root);
        shell.Reload();

        Assert.Equal(2, shell.AuthorMedia(key).Sum(m => m.Count));
        Assert.Equal(2, shell.AuthorMediaWorks(key, "30_manga").Count);
    }

    /// <summary>
    /// 描いた画面: 左に作者の一覧（選んだ作者は青い枠）、右に詳しい欄（アカウントの「全部保存」は青）、
    /// フォルダーだけの作者は「作者に登録」（青）が出る。
    /// </summary>
    /// <summary>2026-11-13 ユーザー希望「作者別とタグ別でも出るようにしてよ」: アーティストの一覧の右クリックも、メディア別と同じメニュー（CardMenu）。</summary>
    private void ArtistList_RightClick_OpensTheCardMenu() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var window = new System.Windows.Window { Content = view, Left = -10000, Top = -10000, Width = 1280, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            view.UpdateLayout();
            var list = (System.Windows.Controls.ListBox)((System.Windows.FrameworkElement)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content).FindName("ArtistList");
            System.Windows.Controls.ListBoxItem? item = null;
            for (var i = 0; i < 20 && item is null; i++)
            {
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                view.UpdateLayout();
                item = list.Items.Cast<object>().Select(o => list.ItemContainerGenerator.ContainerFromItem(o)).OfType<System.Windows.Controls.ListBoxItem>()
                    .FirstOrDefault(c => c.DataContext.GetType().GetProperty("Name")?.GetValue(c.DataContext) as string == "架空作家G");
            }
            Assert.NotNull(item);
            var press = new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Right)
                { RoutedEvent = System.Windows.UIElement.PreviewMouseRightButtonUpEvent };
            var page = (System.Windows.FrameworkElement)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content;
            press.Source = FirstText(item);
            // 一覧の右ボタンを放したときの手順（PreviewMouseRightButtonUp）を、行の中の文字を押したことにして呼ぶ
            page.GetType().GetMethod("OnArtistRightClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(page, [list, press]);
            Assert.True(press.Handled);
            view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            Assert.Equal("「架空作家G」の 6 件をまとめて変更", shell.CardSelectionText);
            Assert.Equal("お気に入りに追加（6 件）", shell.FavoriteMenuText);
        }
        finally
        {
            window.Close();
        }
        return 0;
    });

    /// <summary>
    /// 2026-12-15: お気に入りの星と「未保存 N」があっても、サイドバーの一覧で名前が切れない
    /// （前は名前の右に並べていて、サイドバーの幅だと「架空作…」と 3 文字しか見えなかった）。
    /// </summary>
    private void ArtistList_ShowsTheWholeName_WithStarAndUnsavedCount() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        var store = new Store(Path.Combine(_temp.Combine("data"), CollectImport.FileName));
        var pixiv = CreatorAccounts.Parse("https://www.pixiv.net/users/10000001")!;
        store.SaveCreator(null, new CreatorDraft("架空作家G", "イラスト", null, true, [], [pixiv]));
        store.RecordItemAccounts(Sources.Pixiv,
            Enumerable.Range(1, 5).Select(i => ($"9000000{i}", pixiv.AccountId, (string?)$"架空の作品 その{i}", (string?)null, (string?)null)).ToList());
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var page = (MediaShelf.App.Collect.ArtistsPage)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content;
        var window = new System.Windows.Window { Content = view, Left = -10000, Top = -10000, Width = 1280, Height = 800, ShowActivated = false, ShowInTaskbar = false };
        window.Show();
        try
        {
            System.Windows.Controls.ListBoxItem? item = null;
            for (var i = 0; i < 20 && item is null; i++)
            {
                view.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                if (i == 0)
                    page.Reload();
                view.UpdateLayout();
                item = page.ArtistList.Items.Cast<MediaShelf.App.Collect.ArtistsPage.ArtistRow>().Where(r => r.Name == "架空作家G")
                    .Select(r => page.ArtistList.ItemContainerGenerator.ContainerFromItem(r)).OfType<System.Windows.Controls.ListBoxItem>().FirstOrDefault();
            }
            Assert.NotNull(item);
            var texts = Texts(item).ToList();
            Assert.Contains(texts, t => t.Text == "未保存 5" && t.IsVisible);
            var name = texts.Single(t => t.Text == "架空作家G");
            var whole = new System.Windows.Controls.TextBlock { Text = name.Text, FontFamily = name.FontFamily, FontSize = name.FontSize, FontWeight = name.FontWeight };
            whole.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(name.ActualWidth >= whole.DesiredSize.Width, $"名前の幅 {name.ActualWidth:0} が、文字の幅 {whole.DesiredSize.Width:0} より狭い");
        }
        finally
        {
            window.Close();
        }
        return 0;
    });

    private static IEnumerable<System.Windows.Controls.TextBlock> Texts(System.Windows.DependencyObject root) =>
        Enumerable.Range(0, System.Windows.Media.VisualTreeHelper.GetChildrenCount(root)).Select(i => System.Windows.Media.VisualTreeHelper.GetChild(root, i))
            .SelectMany(child => child is System.Windows.Controls.TextBlock text ? [text] : Texts(child));

    /// <summary>
    /// 2026-11-13 ユーザー指摘「ビュワーから戻った時にアーティストのメディア別じゃなくてアーティストページまで戻っちゃう」
    /// 「たまに勝手にメディアからアーティストに戻っちゃう」: 一覧を読み直しても、同じ作者なら開いていたメディアの中のまま。
    /// ほかの作者を選んだら、メディアのカードに戻る。
    /// </summary>
    private void ArtistPage_KeepsTheOpenMediaWhenReloaded() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var page = (MediaShelf.App.Collect.ArtistsPage)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content;
        page.SelectArtist("架空作家G");
        page.ShowMediaWorks("30_manga");
        Assert.True(page.ShowsMediaWorks);

        page.Reload();
        Assert.True(page.ShowsMediaWorks);
        Assert.Equal("架空作家G", page.SelectedArtist?.Name);
        Assert.NotEmpty(page.MediaWorks);

        page.SelectArtist("架空作家H");
        Assert.False(page.ShowsMediaWorks);
        return 0;
    });

    /// <summary>2026-12-15: 作者別でも、Ctrl+F でその画面の検索欄へ移る。</summary>
    private void CtrlF_GoesToTheSearchBoxOfThePage() => StaRunner.Run(() =>
    {
        var shell = Shell(owned: true);
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        Assert.True(shell.IsArtistsPage);
        var page = (MediaShelf.App.Collect.ArtistsPage)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content;
        Assert.Same(page.SearchBox, view.SearchBoxOf(shell));
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "タグ別");
        Assert.Same(view.FindName("TagSearchBox"), view.SearchBoxOf(shell));
        shell.SelectedNav = shell.NavItems.First(n => n.IsSettings);
        Assert.Null(view.SearchBoxOf(shell));
        return 0;
    });

    /// <summary>
    /// 2026-11-20 フリーズ対策 #2: 作者のカードを作り直したとき・画面に出たときの読み直しは、集めるの作者とタグ（collect.db）を裏で読み、
    /// 手元の作者の索引を裏で作っていればできるのを待ってから一覧を作る（そのあいだ画面のスレッドは待たない）。
    /// そのあいだに同期の読み直しをしたら、裏で読んだ古い結果は使わない。
    /// </summary>
    private void ArtistPage_ReadsCollectDbInTheBackground() => UiThread.Run(async () =>
    {
        var shell = Shell(owned: true);
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        var page = (MediaShelf.App.Collect.ArtistsPage)((System.Windows.Controls.ContentControl)view.FindName("ArtistsHost")).Content;
        var store = new Store(Path.Combine(_temp.Combine("data"), CollectImport.FileName));
        store.SaveCreator(null, new CreatorDraft("架空の新しい作者", null, null, false, ["架空のタグ甲"], []));
        Task Background() => (Task)typeof(MediaShelf.App.Collect.ArtistsPage)
            .GetMethod("ReloadInBackgroundAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(page, null)!;

        // 作者別を開いたところ（手元の作者の索引は裏で作っている）で、画面に出たときの読み直し
        Assert.True(shell.IsBuildingAuthors);
        var reload = Background();
        Assert.Empty(page.Rows); // まだ裏で読んでいる
        await reload;
        Assert.False(shell.IsBuildingAuthors);
        Assert.Contains(page.Rows, r => r.Name == "架空の新しい作者");
        Assert.Equal(6, page.Rows.Single(r => r.Name == "架空作家G").LocalCount); // 手元の作品の数は、索引ができてから数えた
        Assert.Equal(1, page.Rows.Single(r => r.Name == "架空作家H").LocalCount); // 手元のフォルダーだけの作者も出る

        // 裏で読んでいるあいだに同期の読み直しをした: そちらが新しいので、裏の結果では作り直さない
        var stale = Background();
        store.SaveCreator(null, new CreatorDraft("架空のもう一人", null, null, false, [], []));
        page.Reload();
        Assert.Contains(page.Rows, r => r.Name == "架空のもう一人");
        var rows = page.Rows;
        await stale;
        Assert.Same(rows, page.Rows);
    });

    private static System.Windows.UIElement FirstText(System.Windows.DependencyObject root)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.TextBlock text)
                return text;
            if (FirstTextOrNull(child) is { } found)
                return found;
        }
        throw new InvalidOperationException("文字がありません");
    }

    private static System.Windows.UIElement? FirstTextOrNull(System.Windows.DependencyObject root)
    {
        try { return FirstText(root); } catch (InvalidOperationException) { return null; }
    }

    private void ArtistScreen_DrawsListAndDetail()
    {
        var registered = Path.Combine(_temp.Path, "artists-g.png");
        var folderOnly = Path.Combine(_temp.Path, "artists-h.png");
        StaRunner.Run(() =>
        {
            SnapshotScenario.Run(new SnapshotOptions(registered, 1440, 900, 1.0, Demo: true) { Page = ShellViewModel.AuthorsLabel, SettingsTab = "アーティスト" });
            SnapshotScenario.Run(new SnapshotOptions(folderOnly, 1440, 900, 1.0, Demo: true) { Page = ShellViewModel.AuthorsLabel, SettingsTab = "アーティスト", Open = "架空作家H" });
            return 0;
        });
        static bool IsAccent(uint p) => (p & 0xFFFFFF) == 0x0A84FF;
        var g = StaRunner.Run(() => Pixels(registered));
        // 2026-11-13: ほかの画面とそろえた（左の欄は x=264〜524・y=150 から。アカウントは札にして「全部保存」はメニューへ）
        // 2026-11-27 ユーザー希望「全ての画面のレイアウトを統一させたい」: どの画面にも検索バーとパンくずを出したので、中身が下がった（右上の「作者を登録」は検索バーの段の右端）
        // 2026-11-27 ユーザー希望「作者一覧をサイドバーに移してしまうとか」: 作者の一覧はサイドバーの下の段、検索の段は検索バーの場所へ移し、詳細は左へ 292・上へ 48 ずれた
        // 2026-12-15 ユーザー希望「こんな感じで設定とかアイコンとか配置したり…」: 検索を最上段へ移し、題名の行をなくし、左右の余白を 16 にした
        Assert.Contains(Area(g, 9, 599, 214, 50), IsAccent); // 選んだ作者の青い枠（サイドバーの一覧の 1 行目）
        Assert.Contains(Area(g, 357, 243, 126, 28), IsAccent); // 「確認済みにする」（未確認の作者）
        Assert.Contains(Area(g, 1314, 91, 103, 29), IsAccent); // 右上の「作者を登録」
        var h = StaRunner.Run(() => Pixels(folderOnly));
        Assert.Contains(Area(h, 354, 178, 110, 50), IsAccent); // 「作者に登録」
    }

    private static IEnumerable<uint> Area(uint[] pixels, int x, int y, int width, int height) =>
        Enumerable.Range(y, height).SelectMany(row => Enumerable.Range(x, width).Select(col => pixels[row * 1440 + col]));

    private static uint[] Pixels(string path)
    {
        var decoder = new System.Windows.Media.Imaging.PngBitmapDecoder(new Uri(path), System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        var bitmap = new System.Windows.Media.Imaging.FormatConvertedBitmap(decoder.Frames[0], System.Windows.Media.PixelFormats.Bgra32, null, 0);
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
        public void ArtistList_RightClick_OpensTheCardMenu() => _tests.ArtistList_RightClick_OpensTheCardMenu();

        [Fact]
        public void ArtistList_ShowsTheWholeName_WithStarAndUnsavedCount() => _tests.ArtistList_ShowsTheWholeName_WithStarAndUnsavedCount();

        [Fact]
        public void ArtistPage_KeepsTheOpenMediaWhenReloaded() => _tests.ArtistPage_KeepsTheOpenMediaWhenReloaded();

        [Fact]
        public void CtrlF_GoesToTheSearchBoxOfThePage() => _tests.CtrlF_GoesToTheSearchBoxOfThePage();

        [Fact]
        public void ArtistPage_ReadsCollectDbInTheBackground() => _tests.ArtistPage_ReadsCollectDbInTheBackground();

        [Fact]
        public void TmpAuthor_HasMediaAndWorks_LikeAnAuthorFolder() => _tests.TmpAuthor_HasMediaAndWorks_LikeAnAuthorFolder();

        [Fact]
        public void AuthorMediaWorks_AreOnlyThatMediasWorks_AndCanBeShownInsideTheDetail() => _tests.AuthorMediaWorks_AreOnlyThatMediasWorks_AndCanBeShownInsideTheDetail();

        [Fact]
        public void ArtistScreen_DrawsListAndDetail() => _tests.ArtistScreen_DrawsListAndDetail();
    }
}
