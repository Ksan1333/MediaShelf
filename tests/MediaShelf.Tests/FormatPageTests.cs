using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// v0.46.0 / v0.47.0: サイドバーの項目（v0.47.0 から設定で自分で足す。絞り方はフォルダー・種類・形式。新しい形式も足す。v0.46.0 は 2026-10-30 ユーザー希望: ファンサイトから落としたものだけを見る画面をサイドバーに。自分の形式も設定から足せるように一般化）と、
/// ガイドの「初期設定の手伝い」が押しても何も起きなかった不具合。ファイル名はすべて架空。
/// </summary>
public sealed class FormatPageTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;

    public FormatPageTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel Shell(IDialogService? dialogs = null) =>
        new(_library, new NullOpener(), dialogs ?? new NullDialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));

    private static IReadOnlyList<string> Labels(ShellViewModel shell) => shell.NavItems.Select(n => n.Label).ToList();

    /// <summary>架空のライブラリ: ファンサイトの形式のフォルダー（投稿 2 件）、マンガ 2 冊（作者 A・B）、動画 1 本。</summary>
    private void Library()
    {
        var rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_0.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_1.jpg");
        Write(rootPath, @"5_fan\架空作者B\架空の投稿フォルダー\a.jpg");
        Write(rootPath, @"30_manga\架空作者A\架空のまんが 第1巻.zip");
        Write(rootPath, @"30_manga\架空作者B\別のまんが 第1巻.zip");
        Write(rootPath, @"10_video\架空の動画.mp4");
        var root = _library.AddRoot(rootPath).Root!;
        _library.SetFolderSetting(new FolderSetting(root.Id, "5_fan", null, null, FormatId: FolderFormats.FanPostsId));
        _library.ScanRoot(Assert.Single(_library.GetRoots()));
    }

    /// <summary>v0.55.1（2026-11-04 ユーザー決定）: 設定の「サイドバーの項目」はやめた。新しい形式を作ってもサイドバーに足さず、前の版の項目は出さずに設定ファイルに残す。</summary>
    [Fact]
    public void NewFormat_IsNotAddedToTheSidebar_AndOldSidebarItemsAreKeptInTheSettings() => OnUiThread(async () =>
    {
        Library();
        var settingsPath = _temp.Combine("data", "settings.json");
        var old = new SidebarEntry("old", "ファン", FormatId: FolderFormats.FanPostsId);
        new ViewSettingsStore(settingsPath).Save(new ViewSettings(SidebarItems: [old]));
        var dialogs = new FormatDialogs { Texts = new(["{タイトル}_{番号}", "架空の形式"]) };
        var shell = Shell(dialogs);
        shell.Reload();
        Assert.DoesNotContain(shell.NavItems, n => n.Label == "ファン");

        await shell.CreateFolderFormatCommand.ExecuteAsync(null);
        Assert.DoesNotContain(shell.NavItems, n => n.Label == "架空の形式");
        Assert.Contains("形式「架空の形式」を作りました", shell.StatusText);

        dialogs.ConfirmResult = true;
        await shell.DeleteFolderFormatCommand.ExecuteAsync(shell.FolderFormatRows.Single(r => r.Name == "架空の形式"));
        Assert.Equal(old, Assert.Single(new ViewSettingsStore(settingsPath).Load().SidebarItems!));
    });

    /// <summary>アプリと同じく、画面のスレッド（await のあとも同じスレッドに戻る）で動かす。サイドバーの一覧はそのスレッドでしか変えられない。</summary>
    private static void OnUiThread(Func<Task> body)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext());
            var frame = new System.Windows.Threading.DispatcherFrame();
            body().ContinueWith(t => { error = t.Exception?.GetBaseException(); frame.Continue = false; }, TaskScheduler.FromCurrentSynchronizationContext());
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
    }

    [Fact]
    public void GuideInTheSample_LastButtonShowsTheWorks_InsteadOfDoingNothing()
    {
        var shell = Shell();
        shell.IsSample = true;
        shell.OpenGuide(shell.GuideChapters.Count - 1);
        Assert.Equal("作品を見る", shell.GuideNextText);

        shell.GuideNextCommand.Execute(null);

        Assert.Equal("すべて", shell.SelectedNav.Label);
        shell.SetupLibraryCommand.Execute(null);
        Assert.Contains("サンプルでは初期設定をしません", shell.StatusText);
    }

    /// <summary>v0.50.0（2026-10-30 ユーザー決定「束をマンガにするだけ」）: 番号で束ねた画像の投稿はマンガになり、番号の順のページとして開く。</summary>
    [Fact]
    public void NumberedPost_IsAManga_AndOpensAsPagesInNumberOrder()
    {
        var rootPath = _temp.Combine("E", "Library");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_10.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_2.jpg");
        Write(rootPath, @"5_fan\架空作者A\2024-08-11_架空の投稿_1.jpg");
        Library();
        var post = _library.ListWorks().Single(w => w.SourcePath == @"5_fan\架空作者A\2024-08-11_架空の投稿");

        Assert.Equal((MediaKind.Manga, WorkUnit.Group), (post.Kind, post.Unit));
        Assert.True(ShellViewModel.CanOpenInApp(post));
        var (book, error) = _library.OpenBook(post, _library.GetRoots());
        Assert.Null(error);
        using (book)
            Assert.Equal(["0", "1", "2", "10"], book!.Pages.Select(p => Path.GetFileNameWithoutExtension(p).Split('_')[^1]));
    }

    private static void Write(string root, string relative)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // マンガ: 画像の入った ZIP
            using var zip = System.IO.Compression.ZipFile.Open(path, System.IO.Compression.ZipArchiveMode.Create);
            using var entry = zip.CreateEntry("001.jpg").Open();
            entry.Write([1, 2, 3]);
            return;
        }
        File.WriteAllBytes(path, [1, 2, 3, (byte)relative.Length]);
    }

    private sealed class NullOpener : IFileOpener
    {
        public OpenResult Open(string fullPath) => OpenResult.Opened;

        public OpenResult Reveal(string fullPath) => OpenResult.Opened;
    }

    private sealed class FormatDialogs : IDialogService
    {
        public Queue<string> Texts { get; init; } = [];

        public bool ConfirmResult { get; set; }

        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => ConfirmResult;

        public string? PromptText(string heading, string message, string initial, string confirmText,
            IReadOnlyList<string> suggestions, Func<string, string?> validate) => Texts.TryDequeue(out var text) ? text : null;
    }

    private sealed class NullDialogs : IDialogService
    {
        public string? PickFolder(string title) => null;

        public string? PromptRename(string heading, string currentName, string? extension, Func<string, RenamePreview> preview) => null;

        public bool Confirm(string heading, string message, IReadOnlyList<string> details, string confirmText) => false;
    }
}
