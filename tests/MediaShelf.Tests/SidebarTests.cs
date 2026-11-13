using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Platform;
using MediaShelf.Data;
using MediaShelf.Scanning;

namespace MediaShelf.Tests;

/// <summary>2026-11-13 ユーザー希望「サイドバーを閉じれるようにしてほしい」。</summary>
public sealed class SidebarTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly LibraryService _library;

    public SidebarTests()
    {
        var database = new CatalogDatabase(_temp.Combine("data", "library.db"));
        database.Migrate();
        _library = new LibraryService(new CatalogStore(database), new FakeVolumeCatalog(), new DirectoryWalker(new ZipInspector()));
    }

    public void Dispose() => _temp.Dispose();

    private ShellViewModel CreateShell() =>
        new(_library, new NullOpener(), new Dialogs(), settings: new ViewSettingsStore(_temp.Combine("data", "settings.json")));

    [Fact]
    public void ClosedSidebar_StaysClosedAfterARestart()
    {
        var shell = CreateShell();
        Assert.False(shell.IsSidebarCollapsed);
        Assert.Equal("サイドバーを閉じる (Ctrl+B)", shell.SidebarToggleText);

        shell.ToggleSidebarCommand.Execute(null);
        Assert.True(shell.IsSidebarCollapsed);
        Assert.Equal("サイドバーを開く (Ctrl+B)", shell.SidebarToggleText);
        Assert.True(CreateShell().IsSidebarCollapsed);

        shell.ToggleSidebarCommand.Execute(null);
        Assert.False(CreateShell().IsSidebarCollapsed);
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
