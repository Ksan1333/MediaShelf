using System.IO;

namespace MediaShelf.Organizing;

/// <summary>バックアップ先に足りないもの（ファイル、またはまるごと足りないフォルダー）。Path はバックアップ元のフォルダーからの相対パス。</summary>
public sealed record BackupSyncCopy(string Path, bool IsDirectory, int Files, long Bytes);

/// <summary>バックアップ先にだけあるもの（元では消した・移したもの）。Bytes は中のファイルの大きさの合計（読めなければ 0）。</summary>
public sealed record BackupSyncExtra(string Path, bool IsDirectory, int Files, long Bytes = 0);

/// <summary>
/// バックアップ元で名前が変わった（または別のフォルダーへ移った）と見たもの。From はバックアップ先にある古い相対パス、To はバックアップ元の新しい相対パス。
/// フォルダーは中のファイルの相対パス・大きさ・更新日時がすべて同じとき、ファイルは 1 MiB 以上で大きさ・更新日時・拡張子が同じ 1 対 1 の組のとき（実行の直前に中身を読み比べる）。
/// CaseOnly は大文字小文字だけの違い（中身は名前どおりに比べ続ける）。
/// </summary>
public sealed record BackupSyncRename(string From, string To, bool IsDirectory, int Files, long Bytes, bool CaseOnly = false);

/// <summary>バックアップ先をバックアップ元と同じにする計画。Different は同じ場所に同じ名前があるのに大きさ・更新日時が違うもの。</summary>
public sealed record BackupSyncPlan(
    IReadOnlyList<BackupSyncCopy> Copies,
    IReadOnlyList<BackupSyncExtra> Extras,
    IReadOnlyList<string> Different,
    int SameFiles,
    IReadOnlyList<string> Unreadable,
    IReadOnlyList<BackupSyncRename>? Renames = null)
{
    /// <summary>バックアップ先で名前を変えるもの（コピーし直さない）。</summary>
    public IReadOnlyList<BackupSyncRename> Renames { get; init; } = Renames ?? [];

    /// <summary>
    /// バックアップ先で見つけた途中のコピー（*.mediashelf-partial。バックアップ先のフォルダーからの相対パス）。比べる対象にはしない。
    /// 前の実行が止まった（中止・強制終了）ときに残るもので、残っていると同じ名前のコピーが毎回失敗するので、行う前に片付ける。
    /// </summary>
    public IReadOnlyList<string> Partials { get; init; } = [];

    /// <summary>名前を変えるものの中のファイルの数（大文字小文字だけの違いは数えない）。</summary>
    public int RenameFiles => Renames.Where(r => !r.CaseOnly).Sum(r => r.Files);

    public long CopyBytes => Copies.Sum(c => c.Bytes);

    public int CopyFiles => Copies.Sum(c => c.Files);

    public int ExtraFiles => Extras.Sum(e => e.Files);

    public long ExtraBytes => Extras.Sum(e => e.Bytes);

    public bool IsInSync => Copies.Count == 0 && Extras.Count == 0 && Renames.Count == 0;
}

/// <summary>比べている間の進み具合: 読んだフォルダーの数とファイルの数（バックアップ元とバックアップ先の合計）。</summary>
public readonly record struct BackupScanProgress(int Folders, int Files);

/// <summary>バックアップ元のフォルダーとバックアップ先を比べる（ファイルは変えない。走査と同じく UI スレッドの外で呼ぶ）。</summary>
public static class BackupSync
{
    /// <summary>
    /// バックアップ先のフォルダーのいちばん上に置く、MediaShelf のごみ箱フォルダー（2026-11-20 完全バックアップの改善の段階①）。
    /// バックアップ元にないもの・置き換えた古い方を、Windows のごみ箱の代わりにここへ移す（同じドライブの中の名前の付け替え）。どちら側でも比べない。
    /// </summary>
    public const string TrashFolderName = ".mediashelf-trash";

    /// <summary>更新日時の差をこの秒数までは同じとみなす（FAT・exFAT は 2 秒単位）。</summary>
    private static readonly TimeSpan TimeTolerance = TimeSpan.FromSeconds(2);

    /// <summary>
    /// ファイルの名前が変わったと見るのはこの大きさ以上だけ（小さいファイルは大きさ・更新日時が偶然そろいやすく、コピーし直しても速いため）。
    /// フォルダーは中のファイルの相対パスまで比べるので、大きさは問わない。
    /// </summary>
    public const long MinRenameFileBytes = 1024 * 1024;

    /// <summary>大きさと更新日時で同じと見てよいか（中身は読まない。中身まで確かめるのは ContentVerifier）。</summary>
    public static bool LooksSame((long Length, DateTime WrittenUtc) a, (long Length, DateTime WrittenUtc) b) =>
        a.Length == b.Length && (a.WrittenUtc - b.WrittenUtc).Duration() <= TimeTolerance;

    /// <summary>
    /// 比べる。sameFiles を渡すと、同じと見たファイル（相対パスと大きさ）をそこへ足す（中身の照合で読む分）。
    /// システムのファイル・フォルダー（ごみ箱・desktop.ini など）、リンク（ジャンクション）、途中のコピー（.mediashelf-partial）はどちら側も扱わない。
    /// いちばん上のごみ箱フォルダー（.mediashelf-trash）も比べない。バックアップ先で見つけた途中のコピーは Partials に入れる（片付けるため）。
    /// progress には、読んだフォルダーの数とファイルの数を渡す（2026-11-20。比べている間、止まって見えないように）。
    /// </summary>
    public static BackupSyncPlan Plan(string sourceFolder, string backupFolder, CancellationToken cancellationToken = default,
        ICollection<(string Path, long Bytes)>? sameFiles = null, IProgress<BackupScanProgress>? progress = null)
    {
        var copies = new List<BackupSyncCopy>();
        var extras = new List<BackupSyncExtra>();
        var different = new List<string>();
        var unreadable = new List<string>();
        var renames = new List<BackupSyncRename>();
        var partials = new List<string>();
        var copyInfo = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
        var extraInfo = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
        var scan = new ScanCounter(progress);
        var same = 0;

        void Compare(string relative)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = Combine(sourceFolder, relative);
            var backup = Combine(backupFolder, relative);
            Dictionary<string, FileSystemInfo> sourceEntries, backupEntries;
            try
            {
                sourceEntries = Entries(source, scan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add(relative.Length == 0 ? "（バックアップ元のフォルダー）" : relative);
                return; // 読めないフォルダーは、バックアップ先の側も消す対象にしない
            }
            try
            {
                backupEntries = Entries(backup, scan, partials, relative);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable.Add("バックアップ先\\" + relative);
                return;
            }
            if (relative.Length == 0)
            {
                // ごみ箱フォルダーはバックアップ先の中の MediaShelf の置き場なので、どちら側も比べない（余りとしてごみ箱フォルダーへ移したりしない）
                sourceEntries.Remove(TrashFolderName);
                backupEntries.Remove(TrashFolderName);
            }

            foreach (var (name, entry) in sourceEntries.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            {
                var path = Join(relative, name);
                backupEntries.TryGetValue(name, out var existing);
                // 大文字小文字だけ違う（Windows では同じ名前）: バックアップ先の名前もそろえる
                if (existing is not null && existing.GetType() == entry.GetType() && !string.Equals(existing.Name, name, StringComparison.Ordinal))
                    renames.Add(new BackupSyncRename(Join(relative, existing.Name), path, entry is DirectoryInfo, 0, 0, CaseOnly: true));
                if (entry is DirectoryInfo directory)
                {
                    if (existing is FileInfo)
                        different.Add(path + "\\");
                    else if (existing is DirectoryInfo)
                        Compare(path);
                    else if (Measure(directory, scan, cancellationToken) is { } size)
                    {
                        copies.Add(new BackupSyncCopy(path, true, size.Files, size.Bytes));
                        copyInfo[path] = directory;
                    }
                    else
                        unreadable.Add(path);
                }
                else if (entry is FileInfo file)
                {
                    if (existing is null)
                    {
                        copies.Add(new BackupSyncCopy(path, false, 1, file.Length));
                        copyInfo[path] = file;
                    }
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
                if (entry is DirectoryInfo directory)
                {
                    var size = Measure(directory, scan, cancellationToken);
                    extras.Add(new BackupSyncExtra(path, true, size?.Files ?? 0, size?.Bytes ?? 0));
                }
                else
                    extras.Add(new BackupSyncExtra(path, false, 1, ((FileInfo)entry).Length));
                extraInfo[path] = entry;
            }
        }

        Compare("");
        MatchRenames(copies, extras, copyInfo, extraInfo, renames, scan, cancellationToken);
        return new BackupSyncPlan(copies, extras, different, same, unreadable, renames) { Partials = partials };
    }

    /// <summary>読んだフォルダーとファイルを数えて、進み具合に渡す。</summary>
    private sealed class ScanCounter(IProgress<BackupScanProgress>? progress)
    {
        private int _folders;
        private int _files;

        public void Read(int files)
        {
            _folders++;
            _files += files;
            progress?.Report(new BackupScanProgress(_folders, _files));
        }
    }

    /// <summary>
    /// 足りないもの（Copies）とバックアップ先にだけあるもの（Extras）の中から、名前が変わっただけと見られる組を Renames へ移す
    /// （2026-11-19 ユーザー希望「フォルダの名前が変わった可能性を考慮できないものだろうか」。前は新しい名前を丸ごとコピーし、古い名前をごみ箱へ移していた）。
    /// どちら側も候補が 1 つだけの組に限る（同じ中身が 2 つ以上あると、どれがどれか分からないため）。
    /// </summary>
    private static void MatchRenames(List<BackupSyncCopy> copies, List<BackupSyncExtra> extras,
        Dictionary<string, FileSystemInfo> copyInfo, Dictionary<string, FileSystemInfo> extraInfo,
        List<BackupSyncRename> renames, ScanCounter scan, CancellationToken cancellationToken)
    {
        if (copies.Count == 0 || extras.Count == 0)
            return;
        var fingerprints = new Dictionary<FileSystemInfo, List<(string Path, long Length, DateTime WrittenUtc)>?>(ReferenceEqualityComparer.Instance);
        List<(string Path, long Length, DateTime WrittenUtc)>? FingerprintOf(FileSystemInfo info)
        {
            if (!fingerprints.TryGetValue(info, out var fingerprint))
                fingerprints[info] = fingerprint = info is DirectoryInfo directory ? Fingerprint(directory, scan, cancellationToken) : null;
            return fingerprint;
        }
        bool Matches(BackupSyncCopy copy, BackupSyncExtra extra)
        {
            if (copy.IsDirectory != extra.IsDirectory || !copyInfo.TryGetValue(copy.Path, out var source) || !extraInfo.TryGetValue(extra.Path, out var backup))
                return false;
            if (source is FileInfo sourceFile && backup is FileInfo backupFile)
                return sourceFile.Length >= MinRenameFileBytes
                    &&string.Equals(sourceFile.Extension, backupFile.Extension, StringComparison.OrdinalIgnoreCase)
                    && LooksSame((sourceFile.Length, sourceFile.LastWriteTimeUtc), (backupFile.Length, backupFile.LastWriteTimeUtc));
            // 空のフォルダーは中身で見分けられないので、名前が変わったとは見ない
            if (copy.Files == 0 || copy.Files != extra.Files || FingerprintOf(source) is not { } a || FingerprintOf(backup) is not { } b || a.Count != b.Count)
                return false;
            for (var i = 0; i < a.Count; i++)
                if (!string.Equals(a[i].Path, b[i].Path, StringComparison.OrdinalIgnoreCase) || !LooksSame((a[i].Length, a[i].WrittenUtc), (b[i].Length, b[i].WrittenUtc)))
                    return false;
            return true;
        }

        var candidates = copies.ToDictionary(c => c, c => extras.Where(e => Matches(c, e)).ToList());
        foreach (var copy in copies.ToList())
        {
            if (candidates[copy] is not [var extra] || candidates.Count(c => c.Value.Contains(extra)) != 1)
                continue;
            renames.Add(new BackupSyncRename(extra.Path, copy.Path, copy.IsDirectory, copy.Files, copy.Bytes));
            copies.Remove(copy);
            extras.Remove(extra);
        }
    }

    /// <summary>フォルダーの中のファイル（相対パス・大きさ・更新日時。相対パスの順）。読めなければ null。</summary>
    private static List<(string Path, long Length, DateTime WrittenUtc)>? Fingerprint(DirectoryInfo directory, ScanCounter scan, CancellationToken cancellationToken)
    {
        try
        {
            var files = new List<(string Path, long Length, DateTime WrittenUtc)>();
            var stack = new Stack<(DirectoryInfo Folder, string Relative)>([(directory, "")]);
            while (stack.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = files.Count;
                foreach (var entry in current.Folder.EnumerateFileSystemInfos())
                {
                    if (IsIgnored(entry))
                        continue;
                    var path = Join(current.Relative, entry.Name);
                    if (entry is DirectoryInfo sub)
                        stack.Push((sub, path));
                    else if (entry is FileInfo file)
                        files.Add((path, file.Length, file.LastWriteTimeUtc));
                }
                scan.Read(files.Count - before);
            }
            files.Sort((x, y) => StringComparer.OrdinalIgnoreCase.Compare(x.Path, y.Path));
            return files;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// フォルダーの中身（名前 → 情報。大文字小文字は区別しない）。扱わないものは除く。
    /// partials を渡すと、途中のコピー（.mediashelf-partial）をそこへ足す（relative はこのフォルダーの相対パス）。
    /// </summary>
    private static Dictionary<string, FileSystemInfo> Entries(string folder, ScanCounter scan, List<string>? partials = null, string relative = "")
    {
        var entries = new Dictionary<string, FileSystemInfo>(StringComparer.OrdinalIgnoreCase);
        var files = 0;
        foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
        {
            if (entry is FileInfo)
                files++;
            if (IsIgnored(entry))
            {
                if (partials is not null && IsPartial(entry) && !entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    partials.Add(Join(relative, entry.Name));
                continue;
            }
            entries[entry.Name] = entry;
        }
        scan.Read(files);
        return entries;
    }

    /// <summary>
    /// フォルダーの中で写すもの（2026-11-20 完全バックアップの改善の段階②: 足りないフォルダーを 1 ファイルずつ写すため）。比べるときと同じく、
    /// システムのファイル・フォルダー、リンク（ジャンクション）、途中のコピー（.mediashelf-partial）は入れない（前はフォルダーを丸ごと写していたので、比べるときに数えないものまで写していた）。
    /// Folders は中のフォルダー（親が先。relative 自身は入れない）、Files はファイルと大きさ。どちらも root からの相対パス。
    /// 読めなければ例外（IOException・UnauthorizedAccessException）。
    /// </summary>
    public static (IReadOnlyList<string> Folders, IReadOnlyList<(string Path, long Bytes)> Files) ListFolder(string root, string relative,
        CancellationToken cancellationToken = default)
    {
        var folders = new List<string>();
        var files = new List<(string Path, long Bytes)>();
        var queue = new Queue<string>([relative]);
        while (queue.TryDequeue(out var current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var entry in new DirectoryInfo(Combine(root, current)).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                if (IsIgnored(entry))
                    continue;
                var path = Join(current, entry.Name);
                if (entry is DirectoryInfo)
                {
                    folders.Add(path);
                    queue.Enqueue(path);
                }
                else if (entry is FileInfo file)
                    files.Add((path, file.Length));
            }
        }
        return (folders, files);
    }

    private static bool IsPartial(FileSystemInfo entry) => entry.Name.EndsWith(MoveExecutor.PartialSuffix, StringComparison.OrdinalIgnoreCase);

    private static bool IsIgnored(FileSystemInfo entry) =>
        entry.Attributes.HasFlag(FileAttributes.System)
        || entry.Attributes.HasFlag(FileAttributes.ReparsePoint)
        || IsPartial(entry);

    /// <summary>フォルダーの中のファイルの数と大きさ。読めなければ null。</summary>
    private static (int Files, long Bytes)? Measure(DirectoryInfo directory, ScanCounter scan, CancellationToken cancellationToken)
    {
        try
        {
            int files = 0;
            long bytes = 0;
            var stack = new Stack<DirectoryInfo>([directory]);
            while (stack.TryPop(out var current))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = files;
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
                scan.Read(files - before);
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
