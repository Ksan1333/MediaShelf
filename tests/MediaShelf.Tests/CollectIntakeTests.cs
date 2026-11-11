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
