using System.IO;
using MediaShelf.Collecting;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;
using MediaShelf.Data;
using MediaShelf.Organizing;
using MediaShelf.Playback;
using MediaShelf.Platform;
using MediaShelf.Scanning;

namespace MediaShelf.App.Services;

/// <summary>
/// サービスの組み立て。データ領域は %USERPROFILE%\.ksanhub\MediaShelf（自作アプリのデータをまとめる場所）。
/// v0.4.0 までは %LOCALAPPDATA%\MediaShelf に置いていたが、そこはインストーラー（Velopack）のインストール先と同じで、
/// インストールのたびに消えていた（ADR 0003 の追記）。v0.5.0〜v1.11.0 は %LOCALAPPDATA%\MediaShelfData。
/// </summary>
public static class AppComposition
{
    public static string DefaultDataDirectory =>
        Path.Combine(MediaShelf.Collecting.KsanHome.Of(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "MediaShelf");

    /// <summary>v0.5.0〜v1.11.0 のデータ領域。</summary>
    public static string PreviousDataDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaShelfData");

    /// <summary>
    /// 使うデータ領域。新しい場所がまだなく、前の場所（%LOCALAPPDATA%\MediaShelfData）にあれば、フォルダーごと移す
    /// （同じドライブなので名前を変えるだけ。サムネイルなども含めてそのまま）。
    /// 使用中などで移せなければ、今回は前の場所を使い、次に開いたときにまた試す。
    /// </summary>
    public static (string Directory, bool Moved) ResolveDataDirectory(string previousDirectory, string dataDirectory)
    {
        if (Directory.Exists(dataDirectory) || !Directory.Exists(previousDirectory))
            return (dataDirectory, false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dataDirectory))!);
            Directory.Move(previousDirectory, dataDirectory);
            return (dataDirectory, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (previousDirectory, false);
        }
    }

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

    /// <summary>DB を移す前の複製の置き場: KsanHub のバックアップの保存先の mediashelf\app-backups（ドライブがなければ null＝DB の横）。</summary>
    public static string? MigrationBackupDirectory =>
        MediaShelf.Collecting.KsanHome.AppBackups(
            MediaShelf.Collecting.KsanHome.Of(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)), "mediashelf");

    /// <summary>ライブラリの DB（まだ移さない）。</summary>
    public static CatalogDatabase CreateDatabase(string dataDirectory, string? migrationBackupDirectory = null) =>
        new(Path.Combine(dataDirectory, "library.db")) { BackupDirectory = migrationBackupDirectory };

    public static LibraryService CreateLibrary(string dataDirectory, string? migrationBackupDirectory = null)
    {
        var database = CreateDatabase(dataDirectory, migrationBackupDirectory);
        database.Migrate();
        return CreateLibrary(dataDirectory, database);
    }

    /// <summary>移し終えた DB でライブラリを作る（アプリは、版を上げるときの窓を出して裏で移してから呼ぶ。2026-11-22）。</summary>
    public static LibraryService CreateLibrary(string dataDirectory, CatalogDatabase database)
    {
        var memos = new DriveFileMemos(new StreamFileMemos());
        AppDomain.CurrentDomain.ProcessExit += (_, _) => memos.Dispose(); // ためてある控えを書いてから終わる
        return new LibraryService(new CatalogStore(database), new WindowsVolumeCatalog(), new DirectoryWalker(new ZipInspector(cacheFile: Path.Combine(dataDirectory, "archives.cache"))),
            new WindowsRecycleBin(), new OperationJournal(Path.Combine(dataDirectory, "journal", "operations.jsonl")))
        {
            VideoReaderFactory = () => LibraryService.FfmpegOf(dataDirectory) is { } ffmpeg ? new FfmpegVideoReader(ffmpeg) : null,
            FileIds = new WindowsFileIdReader(), // 2026-11-20 完全バックアップの改善の段階④（規則 2）
            Memos = memos,
        };
    }

    /// <summary>
    /// MediaPick のデータを collect.db へ取り込む（統合の段階2。<see cref="CollectImport"/>）。結果は collect-import.log に残す。
    /// 初めて取り込んだときと、取り込めなかったときだけ、知らせる文を返す（MediaPick を使っている間の取り込み直しは知らせない）。
    /// </summary>
    public static string? ImportMediaPick(string dataDirectory)
    {
        var first = !File.Exists(Path.Combine(dataDirectory, CollectImport.FileName));
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        CollectImportResult result;
        try
        {
            result = CollectImport.Run(CollectImport.MediaPickFolder(home), dataDirectory);
        }
        catch (Exception ex)
        {
            result = new CollectImportResult(false, $"MediaPick のデータを取り込めませんでした: {ex.Message}", new Dictionary<string, (long, long)>(), 0);
        }
        var failed = !result.Imported && result.Message.Contains("取り込めません", StringComparison.Ordinal);
        if (result.Imported || failed)
        {
            try
            {
                var lines = new List<string> { $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {result.Message}" };
                lines.AddRange(result.Counts.Select(c => $"  {c.Key}: 元 {c.Value.Source:N0} → 取り込み {c.Value.Copied:N0}{(c.Value.Source == c.Value.Copied ? "" : "  ← 合わない")}"));
                if (result.Imported)
                    lines.Add($"  作者の画像: {result.Avatars:N0} 個を写した");
                File.AppendAllLines(Path.Combine(dataDirectory, "collect-import.log"), lines);
            }
            catch (IOException) { }
        }
        return (result.Imported && (first || !result.CountsMatch)) || failed ? result.Message : null;
    }

    /// <summary>「作る」のデータと生成エンジン（起動はしない）。生成のデータは <see cref="CreateFolder"/>。前の場所（.ksanhub\Kiln）にあれば、ここで移す。</summary>
    public static Create.CreateHub CreateCreateHub(string dataDirectory)
    {
        var home = MediaShelf.Collecting.KsanHome.Of(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        CreateFolder.Prepare(home);
        return new(home, dataDirectory, new WindowsRecycleBin());
    }

    public static ThumbnailService CreateThumbnails(string dataDirectory) =>
        new(Path.Combine(dataDirectory, "thumbs"), new WindowsShellThumbnailProvider());

    public static ShellViewModel CreateShell(string dataDirectory, LibraryService library, ThumbnailService thumbnails)
    {
        // 2026-11-20 フリーズ対策 #3: ドライブの一覧・名前・空きは、起動したときから裏で読んでおく（フォルダー画面を開いたときに待たない）
        var drives = new DriveCache();
        _ = drives.RefreshAsync();
        return new(library, new ShellFileOpener(), new WpfDialogService(), thumbnails,
            new ViewSettingsStore(Path.Combine(dataDirectory, "settings.json")), dataDirectory: dataDirectory,
            players: new MpvPlayerFactory(Path.Combine(dataDirectory, "shaders"), seconds => Collect.CrashLog.Write($"動画が読み込みを待って止まった {seconds:0.0} 秒"),
                () => Collect.CrashLog.Write("動画の再生中に GPU のドライバーが落ちた（次に開く動画は作り直す）")), games: new ProcessGameLauncher(),
            flashPlayer: Path.Combine(AppContext.BaseDirectory, "ruffle", "ruffle.exe"), // ADR 0005
            drives: drives)
        {
            PinnedSource = new ExplorerPinnedFolders(), // 2026-12-16: エクスプローラーのお気に入り
            RefreshFoldersOnOpen = true, // 2026-11-13: 開いたフォルダーの変化を読む（テスト・見本の画面では読まない）
            FallbackLibraryHome = ShellViewModel.DefaultLibraryHome, // 2026-12-17: メディアのフォルダーを MediaShelf が作る（テスト・見本の画面では作らない）
            ScrubVideoCards = true, // 2026-11-22: 動画のカードの上でマウスを左右に動かすとコマを出す
            YieldSaves = true, // 2026-12-17: 動画を開いている間は、保存の書き込みを待たせる
            WarmVideo = VideoHead.Warm, // 次の動画の始まりと索引を、先に読んでおく
            WatchFileChanges = true, // 2026-11-22: ファイルの変更を見張って自動で反映する（テスト・見本の画面では見張らない）
        };
    }
}
