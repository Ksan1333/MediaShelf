using System.IO;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>統合の段階3: 集めるで保存した作品を、再走査なしでライブラリへ入れる。名前はすべて架空。</summary>
public sealed class CollectIntakeTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeVolumeCatalog _volumes = new();
    private readonly LibraryService _library;
    private readonly string _rootPath;

    public CollectIntakeTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), _volumes, new DirectoryWalker(new ZipInspector()));
        _rootPath = _temp.Combine("E", "Library");
        _volumes.Set("vol-e", _temp.Combine("E"));
    }

    public void Dispose() => _temp.Dispose();

    private string Write(string relative)
    {
        var path = Path.Combine(_rootPath, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]);
        return path;
    }

    [Fact]
    public void Scopes_AreTheFoldersOfSavedFiles_InsideRegisteredFolders()
    {
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        var roots = _library.GetRoots();
        var scopes = ShellViewModel.SavedFolderScopes(roots,
        [
            Path.Combine(_rootPath, @"2_manga\作者^架空の作家\架空の本.zip"),
            Path.Combine(_rootPath, @"2_manga\作者^架空の作家\架空の本2.zip"),
            Path.Combine(_rootPath, @"6_voice\作者^架空のサークル\RJ000001"), // フォルダーを保存したときは、その親を読む
            Path.Combine(_rootPath, "直下の架空の動画.mp4"),
            _temp.Combine("外", "架空の外の画像.jpg"), // 登録フォルダーの外は入れない
        ]);
        var (root, folders) = Assert.Single(scopes);
        Assert.Equal(roots.Single().Root.Id, root.Root.Id);
        Assert.Equal(["", @"2_manga\作者^架空の作家", @"6_voice\作者^架空のサークル"], folders.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void SavedFiles_AppearInTheLibrary_WithoutRescanningTheRest() => UiThread.Run(async () =>
    {
        Write(@"2_manga\作者^架空の作家\前からある架空の本.zip");
        Write(@"写真\架空の写真.jpg");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);

        var saved = Write(@"2_manga\作者^架空の作家\新しく保存した架空の本.zip");
        Write(@"写真\走査していない架空の写真.jpg"); // ほかのフォルダーは読まない
        await shell.TakeInSavedAsync([saved]);
        await shell.WhenSavedTakenIn();

        var titles = _library.ListWorks().Select(w => w.Title).ToList();
        Assert.Contains("新しく保存した架空の本", titles);
        Assert.Contains("前からある架空の本", titles);
        Assert.DoesNotContain("走査していない架空の写真", titles);
        Assert.Contains(shell.Works, r => r.Title == "新しく保存した架空の本"); // 画面の一覧にも出る
    });

    /// <summary>
    /// 2026-11-17 ユーザー指摘「MediaShelf が重い。集める機能を集約したのがまずかったのか？」: 保存のあとはライブラリ全体を読み直さず、
    /// 保存したフォルダーの作品だけを入れ替える。並びは全体を読み直したときと同じで、変わっていない作品の行（選択も）はそのまま残る。
    /// </summary>
    [Fact]
    public void SavedFiles_AreMergedInOrder_KeepingUnchangedRows() => UiThread.Run(async () =>
    {
        Write(@"2_manga\作者^架空の作家\架空の本 1.zip");
        Write(@"2_manga\作者^架空の作家\架空の本 3.zip");
        Write(@"動画\架空の動画 2.mp4");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        await shell.ApplyAutoTagsAsync(); // 起動のときと同じく、前からある作品には自動のタグを付けてある
        shell.Reload();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);
        var video = shell.Works.Single(r => r.Title == "架空の動画 2");
        var book = shell.Works.Single(r => r.Title == "架空の本 1");
        shell.SelectedItem = video;

        var saved = Write(@"2_manga\作者^架空の作家\架空の本 2.zip");
        await shell.TakeInSavedAsync([saved]);
        await shell.WhenSavedTakenIn();

        Assert.Same(video, shell.Works.Single(r => r.Title == "架空の動画 2")); // 読み直していない（行を作り直していない）
        Assert.Same(book, shell.Works.Single(r => r.Title == "架空の本 1")); // 同じフォルダーでも、変わっていない作品の行はそのまま
        Assert.Same(video, shell.SelectedItem);
        var full = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        full.Reload();
        Assert.Equal(full.Works.Select(r => r.Title), shell.Works.Select(r => r.Title)); // 全体を読み直したときと同じ並び
        Assert.Equal(["架空の動画 2", "架空の本 1", "架空の本 2", "架空の本 3"], shell.Works.Select(r => r.Title).Order(StringComparer.Ordinal));
    });

    /// <summary>保存したフォルダーから消えた作品（再ダウンロードで前のファイルをごみ箱へ移したなど）は、一覧からも除く。</summary>
    [Fact]
    public void SavedFolder_WorkThatIsGone_LeavesTheList() => UiThread.Run(async () =>
    {
        var old = Write(@"2_manga\作者^架空の作家\架空の古い本.zip");
        Write(@"2_manga\作者^架空の作家\架空の残る本.zip");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        shell.Reload();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);

        File.Delete(old);
        var saved = Write(@"2_manga\作者^架空の作家\架空の新しい本.zip");
        await shell.TakeInSavedAsync([saved]);
        await shell.WhenSavedTakenIn();

        Assert.Equal(["架空の新しい本", "架空の残る本"], shell.Works.Select(r => r.Title).Order(StringComparer.Ordinal));
    });

    /// <summary>
    /// 2026-11-17: 今の画面の一覧に出ない作品だけを保存したときは、一覧を作り直さない（画像の一覧を見ているときに本を保存した、など）。
    /// 一覧に出る作品を保存したときは、その作品が並ぶ。
    /// </summary>
    [Fact]
    public void SavedWork_NotOnThisPage_LeavesTheListAsIs() => UiThread.Run(async () =>
    {
        Write(@"写真\架空の写真 1.jpg");
        Write(@"2_manga\作者^架空の作家\架空の本 1.zip");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        await shell.ApplyAutoTagsAsync();
        shell.Reload();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);
        shell.SetMediaShown(BuiltinMedia.Image, true); // 画像は初期で隠すメディア
        shell.SelectedNav = shell.NavItems.Single(n => n.Label == "画像");
        var items = shell.Items;

        await shell.TakeInSavedAsync([Write(@"2_manga\作者^架空の作家\架空の本 2.zip")]);
        await shell.WhenSavedTakenIn();

        Assert.Same(items, shell.Items); // 作り直していない
        Assert.Contains(_library.ListWorks(), w => w.Title == "架空の本 2"); // ライブラリには入った
        Assert.Equal(3, shell.Roots.Single().WorkCount); // 設定の「ルート」の作品の数は数え直す（写真 1・本 1・本 2）

        await shell.TakeInSavedAsync([Write(@"写真\架空の写真 2.jpg")]);
        await shell.WhenSavedTakenIn();

        Assert.Equal(["架空の写真 1", "架空の写真 2"], shell.Works.Select(r => r.Title));
    });

    /// <summary>
    /// 2026-11-17: ホームを見ているときに保存しても、段（お気に入り・続きから・最近使った）に出ない作品なら段は作り直さず、上の数だけ数え直す。
    /// </summary>
    [Fact]
    public void SavedWork_OnTheHome_RecountsWithoutRebuildingTheCards() => UiThread.Run(async () =>
    {
        Write(@"2_manga\作者^架空の作家\架空の本 1.zip");
        Directory.CreateDirectory(_rootPath);
        _library.AddRoot(_rootPath);
        _library.ScanRoot(_library.GetRoots().Single());
        _library.SetFavorite(_library.ListWorks(), true);
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json"))));
        await shell.ApplyAutoTagsAsync();
        shell.Reload();
        shell.SavedIntakeDelay = TimeSpan.FromMilliseconds(10);
        shell.ShowHome();
        await shell.WhenHomeLoaded();
        var sections = shell.HomeSections;
        Assert.Equal(1, shell.HomeStats.Single(s => s.Label == "作品").Count);

        await shell.TakeInSavedAsync([Write(@"2_manga\作者^架空の作家\架空の本 2.zip")]);
        await shell.WhenSavedTakenIn();
        await shell.WhenHomeLoaded();

        Assert.Same(sections, shell.HomeSections);
        Assert.Equal(2, shell.HomeStats.Single(s => s.Label == "作品").Count);
    });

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
