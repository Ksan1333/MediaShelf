using System.Diagnostics;
using System.IO;
using MediaShelf.App.Diagnostics;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Services;

/// <summary>
/// ガイドの「サンプルで試す」（§5.14。v0.42.0。2026-10-30 ユーザー決定: 架空のサンプルライブラリで試せる）。
/// 一時フォルダーの下に、架空ライブラリ（DemoLibrary）と専用のデータ領域（DB・設定・サムネイル）を作る。
/// ふだんのデータ領域とライブラリには触れない。閉じたら一時フォルダーごと消す（消せなければ次のサンプルの起動時に消す）。
/// </summary>
public static class SampleLibrary
{
    public const string Argument = "--sample";

    /// <summary>サンプルを置く場所（%TEMP%\MediaShelf.Sample）。この下の各フォルダーはアプリが作ったものだけ。</summary>
    public static string BaseDirectory => Path.Combine(Path.GetTempPath(), "MediaShelf.Sample");

    /// <summary>サンプルのアプリを別のプロセスで開く（ガイドのボタン）。開けなければ理由。</summary>
    public static string? Launch()
    {
        if (Environment.ProcessPath is not { } exe)
            return "このアプリの場所がわかりません";
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { Argument } });
            return null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ex.Message;
        }
    }

    /// <summary>
    /// 新しいサンプルの領域を作り、データ領域のパスを返す。前のサンプルの残り（使っていないもの）は先に消す。
    /// 受信箱・入れる先（メディアのフォルダー）・保管・R18 の見本の設定も入れる（走査は呼び出し側で行う）。
    /// </summary>
    public static string Create(Func<string, LibraryService> createLibrary)
    {
        RemoveLeftovers();
        var directory = Path.Combine(BaseDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(directory, "data");
        var root = DemoLibrary.Create(directory);
        var library = createLibrary(data);
        var added = library.AddRoot(root);
        if (added.Root is not { } record)
            throw new InvalidOperationException(added.Error);
        library.SetFolderSetting(new FolderSetting(record.Id, "10_video", FolderHandling.Inbox, null));
        library.SetFolderSetting(new FolderSetting(record.Id, "70_youtube", FolderHandling.Inbox, null));
        library.SetFolderSetting(new FolderSetting(record.Id, "50_game", FolderHandling.Keep, null));
        library.SetFolderSetting(new FolderSetting(record.Id, @"60_picture\架空のCG集", null, AgeRating.R18));
        // v1.0.1: 受信箱の「入れる先」を試せるよう、基本メディアの対象フォルダーを媒体のフォルダーにする
        // （動画 = 10_video・20_anime・70_youtube［受信箱のフォルダーは入れる先に出ない］、ドキュメント = 30_manga、音声 = 40_voice）
        foreach (var (id, folders) in SampleMediaFolders)
        {
            var media = library.GetMediaDefinitions().Single(m => m.Id == id);
            library.SaveMediaDefinition(media.Id, media.Name, media.Icon, media.OpenAs, media.Extensions, folders.Select(f => new MediaFolder(record.Id, f)).ToList(), null);
        }
        return data;
    }

    /// <summary>サンプルで基本メディアに入れる対象フォルダー（v1.0.1）。</summary>
    public static readonly IReadOnlyList<(string MediaId, string[] Folders)> SampleMediaFolders =
    [
        (BuiltinMedia.Video, ["10_video", "20_anime", "70_youtube"]),
        (BuiltinMedia.Document, ["30_manga"]),
        (BuiltinMedia.Audio, ["40_voice"]),
    ];

    /// <summary>サンプルの領域を消す（データ領域の 1 つ上。BaseDirectory の下にあるときだけ）。消せなければ false。</summary>
    public static bool Remove(string dataDirectory)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(dataDirectory));
        if (directory is null || !IsSampleDirectory(directory))
            return false;
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(directory, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>前のサンプルの残りを消す。ほかのサンプルが使っているもの（消せないもの）は残す。</summary>
    private static void RemoveLeftovers()
    {
        if (!Directory.Exists(BaseDirectory))
            return;
        foreach (var directory in Directory.EnumerateDirectories(BaseDirectory))
        {
            var data = Path.Combine(directory, "data");
            if (!IsInUse(Path.Combine(data, "library.db")))
                Remove(data);
        }
    }

    /// <summary>ほかのサンプルのアプリが DB を開いているか（開いていれば途中まで消してしまわないよう残す）。</summary>
    private static bool IsInUse(string database)
    {
        if (!File.Exists(database))
            return false;
        try
        {
            using var _ = new FileStream(database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsSampleDirectory(string directory)
    {
        var parent = Path.GetDirectoryName(directory);
        return parent is not null && string.Equals(Path.TrimEndingDirectorySeparator(parent),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(BaseDirectory)), StringComparison.OrdinalIgnoreCase);
    }
}
