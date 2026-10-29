using System.IO;
using MediaShelf.App.ViewModels;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.App.Services;

/// <summary>
/// サービスの組み立て。データ領域は %LOCALAPPDATA%\MediaShelfData。
/// v0.4.0 までは %LOCALAPPDATA%\MediaShelf に置いていたが、そこはインストーラー（Velopack）のインストール先と同じで、
/// インストールのたびに消えていた（ADR 0003 の追記）。
/// </summary>
public static class AppComposition
{
    public static string DefaultDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelfData");

    /// <summary>v0.4.0 までのデータ領域（インストール先と同じ場所）。</summary>
    public static string LegacyDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelf");

    /// <summary>
    /// 新しいデータ領域にまだ DB がなく、以前の場所にあれば、DB・表示設定・ジャーナルを複製して引き継ぐ。
    /// 以前の場所のファイルは変えない。サムネイルはキャッシュなので複製せず、作り直す。引き継いだら true。
    /// </summary>
    public static bool CopyLegacyData(string legacyDirectory, string dataDirectory)
    {
        if (!CatalogDatabase.CopyDatabase(Path.Combine(legacyDirectory, "library.db"), Path.Combine(dataDirectory, "library.db")))
            return false;
        foreach (var relative in new[] { "settings.json", Path.Combine("journal", "operations.jsonl") })
        {
            var from = Path.Combine(legacyDirectory, relative);
            var to = Path.Combine(dataDirectory, relative);
            if (File.Exists(from) && !File.Exists(to))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.Copy(from, to);
            }
        }
        return true;
    }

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
            new ViewSettingsStore(Path.Combine(dataDirectory, "settings.json")), dataDirectory: dataDirectory,
            players: new MpvPlayerFactory(), games: new ProcessGameLauncher(),
            flashPlayer: Path.Combine(AppContext.BaseDirectory, "ruffle", "ruffle.exe")); // ADR 0005
}
