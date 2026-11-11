namespace MediaShelf.Collecting;

/// <summary>保存先の空き容量の扱い。足りなくなったら、そのサイトのダウンロードを一時停止する。</summary>
public static class DiskSpace
{
    /// <summary>これより空きが少なければ、新しいダウンロードを始めない（2 GB）。</summary>
    public const long MinFreeBytes = 2L * 1024 * 1024 * 1024;

    public static bool IsLow(long? freeBytes) => freeBytes is { } f && f < MinFreeBytes;

    public static string Format(long bytes) => $"{bytes / (1024.0 * 1024 * 1024):0.0} GB";

    /// <summary>エラー文が「ディスクがいっぱい」を表しているか（yt-dlp・ffmpeg・Windows の言い方）。</summary>
    public static bool IsDiskFullMessage(string? text) =>
        text is not null && (
            text.Contains("No space left", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Errno 28", StringComparison.OrdinalIgnoreCase)
            || text.Contains("WinError 112", StringComparison.OrdinalIgnoreCase)
            || text.Contains("not enough space on the disk", StringComparison.OrdinalIgnoreCase)
            || text.Contains("disk full", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ディスクに十分な空き領域がありません", StringComparison.Ordinal));

    /// <summary>一時停止したときの説明。</summary>
    public static string StopMessage(string folder, long? freeBytes) =>
        $"保存先の空き容量が足りません（{RootOf(folder)} の空き {(freeBytes is { } f ? Format(f) : "不明")}、必要 {Format(MinFreeBytes)} 以上）。"
        + "空きを作ってから「再開」を押してください。";

    static string RootOf(string folder) => Path.GetPathRoot(folder) is { Length: > 0 } r ? (r.Length > 1 ? r.TrimEnd('\\', '/') : r) : folder;
}
