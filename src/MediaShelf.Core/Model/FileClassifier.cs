namespace MediaShelf.Core.Model;

public enum FileCategory
{
    Other,
    Video,
    Audio,
    Image,
    Archive,
    Pdf,
    Executable,
    Script,
    Subtitle,
    Metadata,
    Ignored,
    /// <summary>Flash（SWF）。Ruffle で起動するゲーム（ADR 0005）。</summary>
    Flash,
}

/// <summary>拡張子・ファイル名からファイルの種類を決める。中身は読まない。</summary>
public static class FileClassifier
{
    private static readonly Dictionary<string, FileCategory> ByExtension = Build(
        (FileCategory.Video, [".mp4", ".mkv", ".webm", ".avi", ".mov", ".wmv", ".mpg", ".mpeg", ".ts", ".m2ts", ".flv", ".m4v"]),
        (FileCategory.Audio, [".mp3", ".wav", ".flac", ".m4a", ".ogg", ".opus", ".aac", ".wma"]),
        (FileCategory.Image, [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".heic", ".heif", ".avif", ".tif", ".tiff"]),
        // RAR・7z（と漫画用の名前の CBR・CB7）も書庫（2026-11-28。ADR 0009。分割された RAR の一部は除く）
        (FileCategory.Archive, [".zip", ".cbz", ".rar", ".cbr", ".7z", ".cb7"]),
        (FileCategory.Pdf, [".pdf"]),
        (FileCategory.Executable, [".exe", ".msi", ".com", ".scr"]),
        (FileCategory.Script, [".bat", ".cmd", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".lnk", ".url", ".reg", ".msc", ".cpl", ".jar"]),
        (FileCategory.Subtitle, [".srt", ".ass", ".ssa", ".vtt", ".sub", ".lrc"]),
        (FileCategory.Metadata, [".json", ".nfo"]),
        (FileCategory.Flash, [".swf"]));

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", ".ds_store",
    };

    public static FileCategory Classify(string fileName)
    {
        if (IgnoredNames.Contains(fileName) || Platform.MemoBookFile.Is(fileName))
            return FileCategory.Ignored;
        var category = ByExtension.GetValueOrDefault(Path.GetExtension(fileName), FileCategory.Other);
        // 分割された RAR の一部（「名前.part2.rar」）は 1 つだけでは読めないので、書庫にしない（作品にもしない）
        return category == FileCategory.Archive && ArchiveFormats.IsSplitRar(fileName) ? FileCategory.Other : category;
    }

    /// <summary>「既定のアプリで開く」で開いてはいけない（実行される）ファイル。</summary>
    public static bool IsLaunchBlocked(string fileName) =>
        Classify(fileName) is FileCategory.Executable or FileCategory.Script or FileCategory.Flash;

    private static Dictionary<string, FileCategory> Build(params (FileCategory Category, string[] Extensions)[] groups)
    {
        var map = new Dictionary<string, FileCategory>(StringComparer.OrdinalIgnoreCase);
        foreach (var (category, extensions) in groups)
            foreach (var extension in extensions)
                map[extension] = category;
        return map;
    }
}
