using System.Globalization;

namespace MediaShelf.Organizing;

/// <summary>ごみ箱フォルダーの中の 1 回分（.mediashelf-trash\&lt;日時&gt;）。Files・Bytes は中のファイルの数と大きさ。</summary>
public sealed record BackupTrashRun(string Name, string FullPath, int Files, long Bytes);

/// <summary>
/// 完全バックアップのごみ箱フォルダー（2026-11-20 完全バックアップの改善の段階①）。バックアップ先の組のフォルダーの中の
/// .mediashelf-trash\&lt;日時&gt;\&lt;元の相対パス&gt; へ、バックアップ元にないもの・置き換えた古い方を移す。
/// 同じドライブの中の名前の付け替えなので一瞬で済み、Windows のごみ箱の確認の画面（上限を超えると「完全に削除しますか」が出て、後ろに隠れたまま止まっていた）も出ない。
/// 元の場所へは、エクスプローラーで移し戻せる。1 回の実行（1 つの組）につき 1 つの日時のフォルダーを使い、何も移さなければ作らない。
/// 移すたびにジャーナル（操作 backup-trash）に残す。
/// </summary>
public sealed class BackupTrash(string backupFolder, DateTime localNow, OperationJournal? journal = null)
{
    public const string Operation = "backup-trash";

    /// <summary>バックアップ先の組のフォルダーの中のごみ箱フォルダー。</summary>
    public static string FolderOf(string backupFolder) => Path.Combine(backupFolder, BackupSync.TrashFolderName);

    /// <summary>この回の日時のフォルダー（まだ何も移していなければ null）。</summary>
    public string? RunFolder { get; private set; }

    /// <summary>
    /// バックアップ先の relative（組のフォルダーからの相対パス）を、この回のフォルダーの同じ相対パスへ移す。
    /// もうなければ何もしない（Error も TrashPath も null）。移せなければ理由（元の場所に残る）。
    /// </summary>
    public (string? Error, string? TrashPath) MoveIn(string relative)
    {
        var from = Path.Combine(backupFolder, relative);
        var isDirectory = Directory.Exists(from);
        if (!isDirectory && !File.Exists(from))
            return (null, null);
        string to;
        try
        {
            RunFolder ??= NewRunFolder();
            to = Unused(Path.Combine(RunFolder, relative));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"ごみ箱フォルダーを作れませんでした: {ex.Message}（元の場所に残しました）", null);
        }
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(from, to) };
        journal?.Append(new JournalEntry(id, DateTime.UtcNow, Operation, "planned", moves));
        try
        {
            if (isDirectory)
                Directory.Move(from, to);
            else
                File.Move(from, to, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            journal?.Append(new JournalEntry(id, DateTime.UtcNow, Operation, "failed", moves, ex.Message));
            return ($"ごみ箱フォルダーへ移せませんでした（使用中かもしれません）: {ex.Message}（元の場所に残しました）", null);
        }
        journal?.Append(new JournalEntry(id, DateTime.UtcNow, Operation, "done", moves));
        return (null, to);
    }

    /// <summary>
    /// この回のフォルダーの中にファイルが 1 つも残っていなければ消す（2026-11-20 段階③: 移す先を空けるためにずらしたものを、すべて別の場所へ移し終えたとき）。
    /// ごみ箱フォルダーもそれで空になれば消す。消したら RunFolder は null。消せなければそのまま残す。
    /// </summary>
    public void RemoveRunFolderIfEmpty()
    {
        if (RunFolder is null)
            return;
        try
        {
            if (Directory.Exists(RunFolder) && Directory.EnumerateFiles(RunFolder, "*", SearchOption.AllDirectories).Any())
                return;
            if (Directory.Exists(RunFolder))
                Directory.Delete(RunFolder, recursive: true);
            RunFolder = null;
            var folder = FolderOf(backupFolder);
            if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 残しておいても害はない
        }
    }

    /// <summary>MoveIn で移したものを元の場所へ戻す（置き換えを確定できなかったとき）。戻せなければ理由。</summary>
    public static string? MoveBack(string trashPath, string original)
    {
        try
        {
            if (File.Exists(original) || Directory.Exists(original))
                return "元の場所に同じ名前のものがあります";
            if (Directory.Exists(trashPath))
                Directory.Move(trashPath, original);
            else
                File.Move(trashPath, original, overwrite: false);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    /// <summary>ごみ箱フォルダーの中の回（古い順。日時の名前なので名前の順）。中のファイルの数と大きさを数える（リンクの先は数えない）。</summary>
    public static IReadOnlyList<BackupTrashRun> List(string backupFolder)
    {
        var folder = FolderOf(backupFolder);
        var runs = new List<BackupTrashRun>();
        try
        {
            if (!Directory.Exists(folder))
                return runs;
            foreach (var run in new DirectoryInfo(folder).EnumerateDirectories())
            {
                if (run.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    continue;
                var (files, bytes) = Measure(run);
                runs.Add(new BackupTrashRun(run.Name, run.FullName, files, bytes));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 読めた分だけ返す
        }
        runs.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return runs;
    }

    /// <summary>空きを作るために消す回: 古い順に、足りない分（shortage バイト）に届くまで。全部消しても届かなければ全部。</summary>
    public static IReadOnlyList<BackupTrashRun> OldestFor(IReadOnlyList<BackupTrashRun> runs, long shortage)
    {
        var picked = new List<BackupTrashRun>();
        long freed = 0;
        foreach (var run in runs)
        {
            if (freed >= shortage)
                break;
            picked.Add(run);
            freed += run.Bytes;
        }
        return picked;
    }

    /// <summary>回を完全に削除する（戻せない。ジャーナルの操作 backup-delete）。消せなければ理由。</summary>
    public static string? Delete(BackupTrashRun run, OperationJournal? journal = null)
    {
        var id = Guid.NewGuid().ToString("D");
        var moves = new List<PlannedMove> { new(run.FullPath, "") };
        journal?.Append(new JournalEntry(id, DateTime.UtcNow, "backup-delete", "planned", moves));
        string? error = null;
        try
        {
            if (Directory.Exists(run.FullPath))
                DeleteTree(run.FullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
        }
        journal?.Append(new JournalEntry(id, DateTime.UtcNow, "backup-delete", error is null ? "done" : "failed", moves, error));
        return error;
    }

    /// <summary>フォルダーを中身ごと消す。読み取り専用のファイルがあって消せなければ、属性を外してもう一度だけ試す。</summary>
    private static void DeleteTree(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (UnauthorizedAccessException)
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                if (file.Attributes.HasFlag(FileAttributes.ReadOnly))
                    file.Attributes &= ~FileAttributes.ReadOnly;
            }
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>この回のフォルダーを決める（日時の名前。同じ秒にもうあれば _2・_3… を付ける）。</summary>
    private string NewRunFolder()
    {
        var stamp = localNow.ToString("yyyy-MM-dd_HHmmss", CultureInfo.InvariantCulture);
        var folder = FolderOf(backupFolder);
        var path = Path.Combine(folder, stamp);
        for (var i = 2; Directory.Exists(path) || File.Exists(path); i++)
            path = Path.Combine(folder, $"{stamp}_{i}");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>この回の中で同じパスにもう移していたら（ふつうはない）、名前に「 (2)」などを付けて重ならないようにする。</summary>
    private static string Unused(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
            return path;
        var folder = Path.GetDirectoryName(path)!;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = Path.Combine(folder, $"{name} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }
    }

    private static (int Files, long Bytes) Measure(DirectoryInfo directory)
    {
        int files = 0;
        long bytes = 0;
        var stack = new Stack<DirectoryInfo>([directory]);
        while (stack.TryPop(out var current))
        {
            try
            {
                foreach (var entry in current.EnumerateFileSystemInfos())
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 読めないフォルダーは数えない
            }
        }
        return (files, bytes);
    }
}
