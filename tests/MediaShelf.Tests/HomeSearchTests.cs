using System.IO;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.App.Views;
using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>
/// ホームの検索欄（2026-12-15）: 前は使えない検索欄を淡色で出しているだけだった。言葉を入れて Enter を押すと、「メディア別」へ移って全部の作品から探す。
/// ファイル名はすべて架空。
/// </summary>
[Collection(ViewCollection.Name)]
public sealed class HomeSearchTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public HomeSearchTests()
    {
        var volumes = new FakeVolumeCatalog();
        volumes.Set("vol-e", _temp.Combine("E"));
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), volumes, new DirectoryWalker(new ZipInspector()));
        foreach (var name in new[] { @"10_video\架空の海.mp4", @"10_video\架空の山.mp4", @"20_audio\架空の海の音.mp3" })
            _temp.WriteFile(Path.Combine("E", "Library", name));
        _library.AddRoot(_temp.Combine("E", "Library"));
        _library.ScanRoot(_library.GetRoots().Single());
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private (ShellView View, ShellViewModel Shell) OpenHome()
    {
        var shell = TestShell.Flat(new ShellViewModel(_library, new NullOpener(), new Dialogs()));
        shell.Reload();
        var view = new ShellView { DataContext = shell };
        shell.ShowHome();
        UiThread.Layout(view, 1280, 800);
        return (view, shell);
    }

    private static void OnUi(Action body) => UiThread.Run(async () =>
    {
        await Task.Yield(); // 失敗を、スレッドの外へ飛ばさずに返す
        body();
    });

    [Fact]
    public void Enter_SearchesTheWholeLibrary() => OnUi(() =>
    {
        var (view, shell) = OpenHome();
        var box = (TextBox)view.FindPart("GallerySearchBox")!;
        Assert.Equal(Visibility.Visible, box.Visibility);
        Assert.False(shell.ShowPlaceholderSearch);
        Assert.Equal("ライブラリ全体を検索（Enter）", shell.SearchHint);
        Assert.Same(box, view.SearchBoxOf(shell)); // Ctrl+F で移る先

        Assert.False(view.Nav.SearchFromHome(shell)); // 何も入れていなければ、ホームのまま
        Assert.True(shell.IsHomePage);

        box.Text = "架空の海"; // 打っている間（少し待ってから渡る）も、ホームのまま
        shell.SearchText = "架空の海";
        Assert.True(shell.IsHomePage);

        Assert.True(view.Nav.SearchFromHome(shell));
        Assert.Equal("メディア別", shell.SelectedNav.Label);
        Assert.Equal("架空の海", shell.SearchText);
        Assert.Equal(["架空の海", "架空の海の音"], shell.Works.Select(w => w.Title).Order(StringComparer.Ordinal)); // 動画からも音声からも
        Assert.StartsWith("メディア別", shell.SearchHint);
        Assert.False(view.Nav.SearchFromHome(shell)); // ホームのときだけ
    });

    /// <summary>一覧に残っていたお気に入り・評価の絞り込みは外す（全体から探すつもりなので）。年齢区分は、見せないために使っていることがあるので残す。</summary>
    [Fact]
    public void Enter_ClearsTheFiltersThatWouldHideTheResult() => OnUi(() =>
    {
        var (view, shell) = OpenHome();
        shell.SelectedNav = shell.NavItems.First(n => n.Label == "メディア別");
        (shell.FavoritesOnly, shell.ShowR18) = (true, false);
        Assert.Empty(shell.Works);
        shell.ShowHome();

        shell.SearchText = "架空の山";
        Assert.True(view.Nav.SearchFromHome(shell));
        Assert.False(shell.FavoritesOnly);
        Assert.False(shell.ShowR18);
        Assert.Equal(["架空の山"], shell.Works.Select(w => w.Title));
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
