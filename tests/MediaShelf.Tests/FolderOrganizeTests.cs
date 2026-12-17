using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-20 ユーザー指摘「MediaShelfでフォルダーで編集するのが不便。整理画面と同じような操作感にしてほしい。これはメディア別作者別タグ別でも同様です」:
/// 消すときに確認を挟まず、Ctrl+Z で戻せ、消したらすぐ一覧から外し、ビューアで消したらギャラリーに戻さず次を開き、ビューアの左の一覧はギャラリーと同じ並びにする。
/// フォルダー画面では、ファイルを一覧のフォルダー・左のツリーへドラッグして移せる。
/// </summary>
public sealed class FolderOrganizeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;
    private readonly string _root;

    public FolderOrganizeTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        var recycleBin = new FakeRecycleBin { Holding = _temp.Combine("recycle-bin") };
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()), recycleBin,
            new OperationJournal(_temp.Combine("data", "journal", "operations.jsonl")));
        _root = DemoLibrary.Create(_temp.Combine("E"));
        _library.AddRoot(_root);
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose() => _temp.Dispose();

    private string CgFolder => Path.Combine(_root, @"60_picture\架空のCG集");

    private (ShellViewModel Shell, Dialogs Dialogs) Library()
    {
        var dialogs = new Dialogs();
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), dialogs));
        shell.Reload();
        TestShell.ShowAllMedia(shell);
        return (shell, dialogs);
    }

    /// <summary>フォルダー画面で PC のフォルダーを開き、読み終わるまで待つ。</summary>
    private async Task<(ShellViewModel Shell, Dialogs Dialogs)> FolderScreen(string path)
    {
        var (shell, dialogs) = Library();
        shell.SelectedNav = shell.NavItems.Single(n => n.IsFolderBrowser);
        shell.NavigateTo(FolderLocation.OnDisk(path));
        await shell.FolderLoading;
        return (shell, dialogs);
    }

    private static List<string> Names(IEnumerable<WorkRow> rows) => [.. rows.Select(r => Path.GetFileName(r.Work.SourcePath))];

    private static string? NameOf(WorkRow? row) => row is null ? null : Path.GetFileName(row.Work.SourcePath);

    private WorkSummary WorkAt(string relativePath) => _library.ListWorks().Single(w => w.SourcePath == relativePath);

    /// <summary>フォルダー画面の Delete: 確認なしでごみ箱へ移してすぐ一覧から外し、同じ位置の項目を選ぶ。Ctrl+Z で戻すと一覧にも同じ作品のまま戻る。</summary>
    [Fact]
    public async Task Delete_InTheFolderScreen_NeedsNoConfirm_LeavesNoResidue_AndCanBeUndone()
    {
        var (shell, dialogs) = await FolderScreen(CgFolder);
        Assert.Equal(["001.png", "002.png", "003.png"], Names(shell.Works));
        var work = WorkAt(@"60_picture\架空のCG集\002.png");
        shell.SelectCommand.Execute(shell.Works[1]);

        await shell.DiskFileActionCommand.ExecuteAsync("delete");

        Assert.Null(dialogs.Confirmed);
        Assert.False(File.Exists(Path.Combine(CgFolder, "002.png")));
        Assert.Equal(["001.png", "003.png"], Names(shell.Works)); // 読み直さなくても残らない
        Assert.Equal("003.png", NameOf(shell.SelectedItem as WorkRow)); // 同じ位置の項目を選ぶ
        Assert.DoesNotContain(_library.ListWorks(includeMissing: false), w => w.Id == work.Id);
        Assert.EndsWith("をごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.True(shell.CanUndo);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(CgFolder, "002.png")));
        Assert.Equal(["001.png", "002.png", "003.png"], Names(shell.Works));
        Assert.Contains(_library.ListWorks(includeMissing: false), w => w.Id == work.Id); // 同じ作品（タグなどの記録）のまま戻る
        Assert.EndsWith("をごみ箱から戻しました", shell.StatusText);
        Assert.False(shell.CanUndo);
    }

    /// <summary>アプリの中のごみ箱（2026-12-17）から戻すと、一覧にも同じ作品のまま戻り、「元に戻す」からは外れる。完全に消したものも外れる。</summary>
    [Fact]
    public async Task RecycleBin_InTheApp_ReturnsTheSameWork()
    {
        var (shell, dialogs) = await FolderScreen(CgFolder);
        var work = WorkAt(@"60_picture\架空のCG集\002.png");
        shell.SelectCommand.Execute(shell.Works[1]);
        await shell.DiskFileActionCommand.ExecuteAsync("delete");
        shell.SelectCommand.Execute(shell.Works[0]);
        await shell.DiskFileActionCommand.ExecuteAsync("delete");
        Assert.Equal(2, shell.UndoCount);

        shell.OpenRecycleBinCommand.Execute(null);
        var bin = dialogs.Bin!;
        await bin.LoadAsync();
        Assert.Equal(["001.png", "002.png"], bin.Rows.Select(r => r.Name)); // 新しく入れた順
        await bin.RestoreCommand.ExecuteAsync(bin.Rows.Where(r => r.Name == "002.png").ToList());

        Assert.True(File.Exists(Path.Combine(CgFolder, "002.png")));
        Assert.Equal(["002.png", "003.png"], Names(shell.Works));
        Assert.Contains(_library.ListWorks(includeMissing: false), w => w.Id == work.Id);
        Assert.Equal(1, shell.UndoCount);

        bin.AskEmptyCommand.Execute(null);
        await bin.PurgeCommand.ExecuteAsync(null);
        Assert.Equal(("ごみ箱は空です", false), (bin.EmptyText, shell.CanUndo));
    }

    /// <summary>
    /// フォルダー画面でフォルダーを Delete（2026-11-22 ユーザー希望「フォルダー画面でフォルダーを削除できるようにしてほしい」）:
    /// 確認なしでフォルダーごとごみ箱へ移し、中の作品もライブラリから外す。Ctrl+Z でフォルダーも作品も同じ記録のまま戻る。
    /// </summary>
    [Fact]
    public async Task DeleteFolder_InTheFolderScreen_RemovesItsWorks_AndCanBeUndone()
    {
        var parent = Path.GetDirectoryName(CgFolder)!;
        File.WriteAllText(Path.Combine(CgFolder, "メモ.txt"), "作品ではないファイル");
        var (shell, dialogs) = await FolderScreen(parent);
        var work = WorkAt(Path.Combine("60_picture", "架空のCG集", "002.png"));
        shell.ClickCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == "架空のCG集"));
        Assert.True(shell.HasDiskFolderSelection);

        await shell.DeleteSelectedFoldersCommand.ExecuteAsync(null);

        Assert.Null(dialogs.Confirmed);
        Assert.False(Directory.Exists(CgFolder));
        Assert.DoesNotContain(shell.Items.OfType<FolderItem>(), f => f.Title == "架空のCG集"); // 読み直さなくても残らない
        Assert.DoesNotContain(_library.ListWorks(includeMissing: false), w => w.Id == work.Id);
        Assert.Contains("ごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(CgFolder, "002.png")));
        Assert.True(File.Exists(Path.Combine(CgFolder, "メモ.txt")));
        Assert.Contains(_library.ListWorks(includeMissing: false), w => w.Id == work.Id); // 同じ作品（タグなどの記録）のまま戻る
    }

    /// <summary>登録したフォルダーそのもの（とその上）は消さない。</summary>
    [Fact]
    public async Task DeleteFolder_RefusesTheRegisteredFolder()
    {
        var (shell, _) = await FolderScreen(Path.GetDirectoryName(_root)!);
        shell.ClickCommand.Execute(shell.Items.OfType<FolderItem>().Single(f => f.Title == Path.GetFileName(_root)));

        await shell.DeleteSelectedFoldersCommand.ExecuteAsync(null);

        Assert.True(Directory.Exists(_root));
        Assert.Contains("登録したフォルダー", shell.StatusText);
        Assert.False(shell.CanUndo);
    }

    /// <summary>
    /// 2026-11-22 ユーザー指摘「削除したときに画面がその高さのままで、削除したファイルに追従しない」:
    /// 一覧の外（下のほう）の項目を消すと、選び直した次の項目が見える位置まで一覧がスクロールする。
    /// </summary>
    private void Delete_ScrollsTheListToTheNextItem() => UiThread.Run(async () =>
    {
        var folder = _temp.Combine("たくさん");
        Directory.CreateDirectory(folder);
        for (var i = 0; i < 80; i++)
            File.Copy(Path.Combine(CgFolder, "001.png"), Path.Combine(folder, $"{i:D3}.png"));
        var (shell, _) = await FolderScreen(folder);
        var view = new MediaShelf.App.Views.ShellView { DataContext = shell };
        void Layout()
        {
            view.Measure(new System.Windows.Size(1280, 800));
            view.Arrange(new System.Windows.Rect(0, 0, 1280, 800));
            view.UpdateLayout();
        }
        Layout();
        var list = (System.Windows.Controls.ItemsControl)view.FindPart("CardList")!;
        Assert.True(shell.ShowCardList);
        var scroller = FindScroller(list)!;
        Assert.Equal(0, scroller.VerticalOffset);
        shell.SelectCommand.Execute(shell.Works.Single(r => NameOf(r) == "075.png")); // 画面の外の項目（キーなどで選んだ）

        await shell.DiskFileActionCommand.ExecuteAsync("delete");
        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ContextIdle);
        Layout();

        Assert.Equal("076.png", NameOf(shell.SelectedItem as WorkRow));
        Assert.True(scroller.VerticalOffset > 0, "一覧がスクロールしていない");
        var rows = (IReadOnlyList<GalleryRow>)list.ItemsSource;
        var index = rows.ToList().FindIndex(r => r is CardRow c && c.Items.Contains(shell.SelectedItem!));
        var container = (System.Windows.FrameworkElement)list.ItemContainerGenerator.ContainerFromIndex(index);
        var top = container.TransformToAncestor(scroller).Transform(new System.Windows.Point(0, 0)).Y;
        Assert.InRange(top, -1, scroller.ViewportHeight - container.ActualHeight + 1); // はみ出した分だけ動かすので、下の端にちょうど入る
    });

    private static System.Windows.Controls.ScrollViewer? FindScroller(System.Windows.DependencyObject parent)
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if ((child as System.Windows.Controls.ScrollViewer ?? FindScroller(child)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>ライブラリの外のファイル（フォルダー画面でしか見えないファイル）も、確認なしで消して Ctrl+Z で戻せる。</summary>
    [Fact]
    public async Task Delete_OutsideTheLibrary_CanBeUndone()
    {
        var folder = _temp.Combine("外");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "あ.png", "い.png" })
            File.Copy(Path.Combine(CgFolder, "001.png"), Path.Combine(folder, name));
        var (shell, dialogs) = await FolderScreen(folder);
        shell.SelectCommand.Execute(shell.Works.Single(r => NameOf(r) == "あ.png"));

        await shell.DiskFileActionCommand.ExecuteAsync("delete");

        Assert.Null(dialogs.Confirmed);
        Assert.Equal(["い.png"], Names(shell.Works));
        Assert.Equal("「あ.png」をごみ箱へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(folder, "あ.png")));
        Assert.Equal(["あ.png", "い.png"], Names(shell.Works).Order());
        Assert.Equal("「あ.png」をごみ箱から戻しました", shell.StatusText);
    }

    /// <summary>
    /// フォルダー画面のビューア: 左の一覧はギャラリーと同じ並び（逆順に並べ替えても同じ）。ビューアで消すとギャラリーに戻らず次の画像を開き、
    /// ギャラリーと左の一覧からもすぐ外す。Ctrl+Z で戻すと、見ている画像はそのままで、戻した画像も前後へ送れる。
    /// </summary>
    [Fact]
    public async Task Viewer_InTheFolderScreen_FollowsTheGalleryOrder_AndDeletingOpensTheNext()
    {
        var (shell, dialogs) = await FolderScreen(CgFolder);
        shell.SortBy = SortBy.Name;
        shell.SortDescending = true;
        Assert.Equal(["003.png", "002.png", "001.png"], Names(shell.Works));

        await shell.OpenItemCommand.ExecuteAsync(shell.Works[0]);

        Assert.NotNull(shell.Viewer);
        Assert.Equal("003.png", NameOf(shell.ViewerCurrent));
        Assert.Equal(Names(shell.Works), Names(shell.ViewerItems));

        await shell.WorkActionCommand.ExecuteAsync("delete");

        Assert.Null(dialogs.Confirmed);
        Assert.NotNull(shell.Viewer); // ギャラリーに戻さない
        Assert.Equal("002.png", NameOf(shell.ViewerCurrent));
        Assert.Equal(["002.png", "001.png"], Names(shell.Works));
        Assert.Equal(["002.png", "001.png"], Names(shell.ViewerItems));
        Assert.Equal(2, Assert.IsType<ViewerViewModel>(shell.Viewer).PageCount);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.Equal(["003.png", "002.png", "001.png"], Names(shell.Works));
        Assert.Equal(Names(shell.Works), Names(shell.ViewerItems));
        Assert.Equal("002.png", NameOf(shell.ViewerCurrent)); // 見ている画像はそのまま
        var viewer = Assert.IsType<ViewerViewModel>(shell.Viewer);
        Assert.Equal(3, viewer.PageCount); // 戻した画像も前後へ送れる
        Assert.Equal(1, viewer.CurrentPage);
    }

    /// <summary>メディア別などの画面でも同じ: ビューアで消すと確認なしで次の作品を開き、Ctrl+Z で戻せる。</summary>
    [Fact]
    public async Task Viewer_InALibraryPage_DeletingOpensTheNext_AndCanBeUndone()
    {
        var (shell, dialogs) = Library();
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        shell.GroupBy = GroupBy.None;
        var images = shell.Works.ToList();
        Assert.True(images.Count >= 3);

        await shell.OpenItemCommand.ExecuteAsync(images[0]);
        Assert.Equal(images.Select(r => r.Work.Id), shell.ViewerItems.Select(r => r.Work.Id)); // 一覧と同じ並び

        await shell.WorkActionCommand.ExecuteAsync("delete");

        Assert.Null(dialogs.Confirmed);
        Assert.NotNull(shell.Viewer);
        Assert.Equal(images[1].Work.Id, shell.ViewerCurrent?.Work.Id);
        Assert.DoesNotContain(shell.Works, r => r.Work.Id == images[0].Work.Id);
        Assert.DoesNotContain(shell.ViewerItems, r => r.Work.Id == images[0].Work.Id);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.Equal(images.Select(r => r.Work.Id), shell.Works.Select(r => r.Work.Id));
        Assert.Equal(images.Select(r => r.Work.Id), shell.ViewerItems.Select(r => r.Work.Id));
        Assert.Equal(images[1].Work.Id, shell.ViewerCurrent?.Work.Id);
        Assert.Equal(images.Count, Assert.IsType<ViewerViewModel>(shell.Viewer).PageCount);
    }

    /// <summary>
    /// 2026-11-20 ユーザー指摘「フォルダなのにファイルを一覧のフォルダに移動できない」: フォルダー画面でファイルを一覧のフォルダー（左のツリー）へドラッグして移す。
    /// ライブラリの作品は作品のまま移し（同じ作品）、すぐ一覧から外す。Ctrl+Z で元の場所へ戻す。
    /// </summary>
    [Fact]
    public async Task DropFiles_OnAFolder_MovesTheWork_AndCanBeUndone()
    {
        var camera = Path.Combine(_root, @"60_picture\@camera");
        var (shell, _) = await FolderScreen(camera);
        var row = shell.Works.Single(r => NameOf(r) == "20240101_120000_1.jpg");
        var work = WorkAt(@"60_picture\@camera\20240101_120000_1.jpg");
        Assert.True(shell.CanDragDiskFiles);
        Assert.False(shell.CanDropDiskFiles([row], camera)); // ファイルのあるフォルダーそのものには落とせない
        Assert.True(shell.CanDropDiskFiles([row], CgFolder));

        await shell.DropDiskFilesAsync([row], CgFolder);

        Assert.True(File.Exists(Path.Combine(CgFolder, "20240101_120000_1.jpg")));
        Assert.False(File.Exists(Path.Combine(camera, "20240101_120000_1.jpg")));
        Assert.Equal(["20240101_120005_2.jpg"], Names(shell.Works)); // すぐ一覧から外す
        Assert.Equal(@"60_picture\架空のCG集\20240101_120000_1.jpg", _library.ListWorks(includeMissing: false).Single(w => w.Id == work.Id).SourcePath);
        Assert.EndsWith("を「架空のCG集」へ移しました（Ctrl+Z で元に戻せます）", shell.StatusText);
        Assert.True(shell.CanUndo);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(camera, "20240101_120000_1.jpg")));
        Assert.False(File.Exists(Path.Combine(CgFolder, "20240101_120000_1.jpg")));
        Assert.Equal(["20240101_120000_1.jpg", "20240101_120005_2.jpg"], Names(shell.Works));
        Assert.Equal(work.SourcePath, _library.ListWorks(includeMissing: false).Single(w => w.Id == work.Id).SourcePath);
        Assert.EndsWith("を元の場所へ戻しました", shell.StatusText);
    }

    /// <summary>ライブラリの外のファイルもそのまま移す。移す先に同じ名前のものがあれば、そのファイルは移さない（上書きしない）。</summary>
    [Fact]
    public async Task DropFiles_OutsideTheLibrary_NeverOverwrites_AndCanBeUndone()
    {
        var folder = _temp.Combine("外");
        var box = Path.Combine(folder, "箱");
        Directory.CreateDirectory(box);
        foreach (var path in new[] { Path.Combine(folder, "あ.png"), Path.Combine(folder, "い.png"), Path.Combine(box, "い.png") })
            File.Copy(Path.Combine(CgFolder, path.StartsWith(box, StringComparison.Ordinal) ? "003.png" : "001.png"), path);
        var (shell, _) = await FolderScreen(folder);

        await shell.DropDiskFilesAsync([.. shell.Works], box);

        Assert.True(File.Exists(Path.Combine(box, "あ.png")));
        Assert.Equal(File.ReadAllBytes(Path.Combine(CgFolder, "003.png")), File.ReadAllBytes(Path.Combine(box, "い.png"))); // 上書きしない
        Assert.True(File.Exists(Path.Combine(folder, "い.png")));
        Assert.Equal(["い.png"], Names(shell.Works));
        Assert.Contains("1 個は移せませんでした", shell.StatusText);
        Assert.Contains("上書きしません", shell.StatusText);

        await shell.UndoCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(folder, "あ.png")));
        Assert.False(File.Exists(Path.Combine(box, "あ.png")));
        Assert.Equal(["あ.png", "い.png"], Names(shell.Works).Order());
    }

    /// <summary>
    /// 2026-11-20 ユーザー指摘「ギャラリーの並びとビュワーの一覧の並びが一致しない」: 左の一覧の種類の見出しは、同じ種類がまとまって並ぶときだけ付ける
    /// （見出しで分けると並びが変わるときは付けない）。
    /// </summary>
    [Fact]
    public void ViewerList_KindHeadings_OnlyWhenTheyKeepTheGalleryOrder()
    {
        static WorkRow Row(string name, MediaKind kind) => new(new WorkSummary("loose:" + name, "loose:", name, WorkUnit.File, kind, name,
            AgeRating.Unrated, false, null, Availability.Online, 0, DateTime.UtcNow), "ライブラリの外", RootState.Online);

        Assert.True(ShellViewModel.KindsAreContiguous([Row("a.mp4", MediaKind.Video), Row("b.mp4", MediaKind.Video), Row("c.png", MediaKind.Image)]));
        Assert.False(ShellViewModel.KindsAreContiguous([Row("a.mp4", MediaKind.Video), Row("b.png", MediaKind.Image), Row("c.mp4", MediaKind.Video)]));
        Assert.True(ShellViewModel.KindsAreContiguous([]));
    }

    /// <summary>
    /// 2026-11-22 ギャラリーと並べる: フォルダー画面でも、左のギャラリーで選んだファイルを右のビューアに出す。左で見ているファイルを消すと、
    /// 先に次の画像を出してから消す（開いているファイルを放す。ビューアは閉じない）。
    /// </summary>
    [Fact]
    public async Task Split_InTheFolderScreen_SelectingShowsIt_AndDeletingTheViewedOpensTheNext()
    {
        var (shell, dialogs) = await FolderScreen(CgFolder);
        Assert.Equal(["001.png", "002.png", "003.png"], Names(shell.Works));
        await shell.OpenItemCommand.ExecuteAsync(shell.Works[0]);
        shell.SplitWithGallery = true;
        Assert.True(shell.IsSplitShown);
        Assert.Equal("001.png", NameOf(shell.SelectedItem as WorkRow)); // 見ている画像をギャラリーでも選ぶ

        shell.SetGalleryActive(true);
        shell.SelectedItem = shell.Works[1];
        var deadline = Environment.TickCount64 + 10_000;
        while (NameOf(shell.ViewerCurrent) != "002.png")
        {
            Assert.True(Environment.TickCount64 < deadline, "ビューアが選んだ画像に移りませんでした");
            await Task.Delay(5);
        }

        await shell.DiskFileActionCommand.ExecuteAsync("delete");

        Assert.Null(dialogs.Confirmed);
        Assert.False(File.Exists(Path.Combine(CgFolder, "002.png")));
        Assert.NotNull(shell.Viewer);
        Assert.Equal("003.png", NameOf(shell.ViewerCurrent));
        Assert.Equal(["001.png", "003.png"], Names(shell.Works));
        Assert.Equal("003.png", NameOf(shell.SelectedItem as WorkRow));
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    /// <summary>確認を聞かれたら覚える（確認なしで行うことを確かめる）。</summary>
    private sealed class Dialogs : IDialogService
    {
        public string? Confirmed { get; private set; }

        public RecycleBinViewModel? Bin { get; private set; }

        public void ShowRecycleBin(RecycleBinViewModel bin) => Bin = bin;

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText)
        {
            Confirmed = heading;
            return true;
        }
    }

    /// <summary>画面の部品（XAML）を作るテスト。ほかの画面のテストと並べて動かさない（<see cref="ViewCollection"/>）。中身は上のメソッド。</summary>
    [Collection(ViewCollection.Name)]
    public sealed class OnScreen : IDisposable
    {
        private readonly FolderOrganizeTests _tests = new();

        public void Dispose() => _tests.Dispose();

        [Fact]
        public void Delete_ScrollsTheListToTheNextItem() => _tests.Delete_ScrollsTheListToTheNextItem();
    }
}
