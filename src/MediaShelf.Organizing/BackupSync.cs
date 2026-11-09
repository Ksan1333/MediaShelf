using System.IO;

namespace MediaShelf.Organizing;

/// <summary>バックアップ先に足りないもの（ファイル、またはまるごと足りないフォルダー）。Path はバックアップ元のフォルダーからの相対パス。</summary>
public sealed record BackupSyncCopy(string Path, bool IsDirectory, int Files, long Bytes);

/// <summary>バックアップ先にだけあるもの（元では消した・移したもの）。</summary>
public sealed record BackupSyncExtra(string Path, bool IsDirectory, int Files);

/// <summary>バックアップ先をバックアップ元と同じにする計画。Different は同じ場所に同じ名前があるのに大きさ・更新日時が違うもの。</summary>
public sealed record BackupSyncPlan(
    IReadOnlyList<BackupSyncCopy> Copies,
    IReadOnlyList<BackupSyncExtra> Extras,
    IReadOnlyList<string> Different,
    int SameFiles,
    IReadOnlyList<string> Unreadable)
{
    public long CopyBytes => Copies.Sum(c => c.Bytes);

    public int CopyFiles => Copies.Sum(c => c.Files);

    public int ExtraFiles => Extras.Sum(e => e.Files);

    public bool IsInSync => Copies.Count == 0 && Extras.Count == 0;
}

/// <summary>バックアップ元のフォルダーとバックアップ先を比べる（ファイルは変えない。走査と同じく UI スレッドの外で呼ぶ）。</summary>
public static class BackupSync
{
    /// <summary>更新日時の差をこの秒数までは同じとみなす（FAT・exFAT は 2 秒単位）。</summary>
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>大きさと更新日時で同じと見てよいか（中身は読まない。中身まで確かめるのは ContentVerifier）。</summary>
    public static bool LooksSame((long Length, DateTime WrittenUtc) a, (long Length, DateTime WrittenUtc) b) =>
        a.Length == b.Length && (a.WrittenUtc - b.WrittenUtc).Duration() <= TimeTolerance;

    /// <summary>
    /// 比べる。sameFiles を渡すと、同じと見たファイル（相対パスと大きさ）をそこへ足す（中身の照合で読む分）。
    /// システムのファイル・フォルダー（ごみ箱・desktop.ini など）、リンク（ジャンクション）、途中のコピー（.mediashelf-partial）はどちら側も扱わない。
    /// </summary>
    public static BackupSyncPlan Plan(string sourceFolder, string backupFolder, CancellationToken cancellationToken = default,
        ICollection<(string Path, long Bytes)>? sameFiles = null)
    {
        var copies = new List<BackupSyncCopy>();
        var extras = new List<BackupSyncExtra>();
        var different = new List<string>();
        var unreadable = new List<string>();
        var same = 0;

        void Compare(string relative)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Combine(sourceFolder, relative);
            var backup = Combine(backupFolder, relative);
            Dictionary<string, FileSystemInfo> sourceEntries, backupEntries;
            try
            {
                sourceEntries = Entries(source);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(relative.Length == 0 ? "（バックアップ元のフォルダー）" : relative);
                return; // 読めないフォルダーは、バックアップ先の側も消す対象にしない
            }
            try
            {
                backupEntries = Entries(backup);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add("バックアップ先\\" + relative);
                return;
            }

            foreach (var (name, entry) in sourceEntries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                var path = Join(relative, name);
                backupEntries.TryGetValue(name, out var existing);
                if (entry is DirectoryInfo directory)
                {
                    if (existing is FileInfo)
                        different.Add(path + "\\");
                    else if (existing is DirectoryInfo)
                        Compare(path);
                    else if (Measure(directory, cancellationToken) is { } size)
                        copies.Add(new BackupSyncCopy(path, true, size.Files, size.Bytes));
                    else
                        unreadable.Add(path);
                }
                else if (entry is FileInfo file)
                {
                    if (existing is null)
                        copies.Add(new BackupSyncCopy(path, false, 1, file.Length));
                    else if (existing is FileInfo copy && LooksSame((copy.Length, copy.LastWriteTimeUtc), (file.Length, file.LastWriteTimeUtc)))
                    {
                        same++;
                        sameFiles?.Add((path, file.Length));
                    }
                    else
                        different.Add(path);
                }
            }

            foreach (var (name, entry) in backupEntries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                var path = Join(relative, name);
                if (sourceEntries.ContainsKey(name))
                    continue;
                extras.Add(entry is DirectoryInfo directory
                    ? new BackupSyncExtra(path, true, Measure(directory, cancellationToken)?.Files ?? 0)
                    : new BackupSyncExtra(path, false, 1));
            }
        }

        Compare("");
        return new BackupSyncPlan(copies, extras, different, same, unreadable);
    }

    /// <summary>フォルダーの中身（名前 → 情報。大文字小文字は区別しない）。扱わないものは除く。</summary>
    private static Dictionary<string, FileSystemInfo> Entries(string folder)
    {
        var entries = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (IsIgnored(entry))
                continue;
            entries[entry.Name] = entry;
        }
        return entries;
    }

    private static bool IsIgnored(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.System)
        || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
        || entry.Name.EndsWith(MoveExecutor.PartialSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>フォルダーの中のファイルの数と大きさ。読めなければ null。</summary>
    private static (int Files, long Bytes)? Measure(DirectoryInfo directory, CancellationToken cancellationToken)
    {
        try
        {
            int files = 0;
            long bytes = 0;
            var stack = new Stack<DirectoryInfo>([directory]);
            while (stack.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var entry in current.EnumerateFileSystemInfos())
                {
                    if (IsIgnored(entry))
                        continue;
                    if (entry is DirectoryInfo sub)
                        stack.Push(sub);
                    else if (entry is FileInfo file)
                    {
                        files++;
                        bytes += file.Length;
                    }
                }
            }
            return (files, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Join(string relative, string name) => relative.Length == 0 ? name : relative + "\\" + name;

    private static string Combine(string folder, string relative) => relative.Length == 0 ? folder : Path.Combine(folder, relative);
}
