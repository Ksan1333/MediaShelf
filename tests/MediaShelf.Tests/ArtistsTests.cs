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

        CollectImport.MarkOwned(new Store(Path.Combine(_temp.Combine("data"), CollectImport.FileName)));
        before.RefreshArtistsAvailable();
        Assert.True(before.IsArtistsPage);
        Assert.False(before.IsAuthorCardsPage);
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
    /// 2026-11-12 ユーザー希望「未登録の作者をタップしたらその人の作品が見れるようにしてほしい。でないとどんな人か分からない」:
    /// @tmp の作者も作者の索引に入れ、メディアのカード・作品を出す。ギャラリー（作者別 › 名前）には出ないので、その入口は出さない。
    /// </summary>
    [Fact]
    public void TmpAuthor_HasMediaAndWorks_LikeAnAuthorFolder()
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
    [Fact]
    public void AuthorMediaWorks_AreOnlyThatMediasWorks_AndCanBeShownInsideTheDetail()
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
        Assert.Contains(Area(pixels, 600, 625, 130, 95), p => (p & 0xFFFFFF) != (pixels[640 * 1440 + 1000] & 0xFFFFFF)); // 作品のサムネイル
    }

    /// <summary>
    /// 2026-11-12 ユーザー指摘「ギャラリーとビュワー一覧の並びが違う」: 詳しい欄から開いた作品は、ビューアの左の一覧と前後の送りも欄と同じ並び
    /// （裏の作者別の画面の一覧ではない）。
    /// </summary>
    [Fact]
    public void OpeningAWorkFromTheDetail_UsesTheDetailsOrderInTheViewer() => UiThread.Run(async () =>
    {
        var shell = Shell(owned: true);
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
    [Fact]
    public void ArtistList_RightClick_OpensTheCardMenu() => StaRunner.Run(() =>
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
    /// 2026-11-13 ユーザー指摘「ビュワーから戻った時にアーティストのメディア別じゃなくてアーティストページまで戻っちゃう」
    /// 「たまに勝手にメディアからアーティストに戻っちゃう」: 一覧を読み直しても、同じ作者なら開いていたメディアの中のまま。
    /// ほかの作者を選んだら、メディアのカードに戻る。
    /// </summary>
    [Fact]
    public void ArtistPage_KeepsTheOpenMediaWhenReloaded() => StaRunner.Run(() =>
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

    [Fact]
    public void ArtistScreen_DrawsListAndDetail()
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
        Assert.Contains(Area(g, 274, 235, 8, 40), IsAccent); // 選んだ作者の青い枠（一覧の 1 行目）
        Assert.Contains(Area(g, 670, 262, 110, 25), IsAccent); // 「確認済みにする」（未確認の作者）
        Assert.Contains(Area(g, 1300, 108, 100, 30), IsAccent); // 右上の「作者を登録」
        var h = StaRunner.Run(() => Pixels(folderOnly));
        Assert.Contains(Area(h, 667, 212, 100, 26), IsAccent); // 「作者に登録」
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
}
