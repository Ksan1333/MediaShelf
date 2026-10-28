using System.IO;
using MediaShelf.App.ViewModels;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.App.Services;

/// <summary>サービスの組み立て。データ領域は既定で %LOCALAPPDATA%\MediaShelf（§5.15）。</summary>
public static class AppComposition
{
    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelf");

    public static LibraryService CreateLibrary(string dataDirectory)
    {
        var database = new CatalogDatabase(Path.Combine(dataDirectory, "library.db"));
        database.Migrate();
        return new LibraryService(new CatalogStore(database), new WindowsVolumeCatalog(), new DirectoryWalker(new ZipInspector()),
            new WindowsRecycleBin(), new OperationJournal(Path.Combine(dataDirectory, "journal", "operations.jsonl")));
    }

    public static ThumbnailService CreateThumbnails(string dataDirectory) =>
        new(Path.Combine(dataDirectory, "thumbs"), new WindowsShellThumbnailProvider());

    public static ShellViewModel CreateShell(string dataDirectory, LibraryService library, ThumbnailService thumbnails) =>
        new(library, new ShellFileOpener(), new WpfDialogService(), thumbnails,
            new ViewSettingsStore(Path.Combine(dataDirectory, "settings.json")), dataDirectory: dataDirectory);
}
