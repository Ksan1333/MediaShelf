using MediaShelf.Core.Model;
using MediaShelf.Core.Platform;

namespace MediaShelf.Organizing;

/// <summary>ルートからの相対パスでの移動 1 件（ごみ箱へ移すときは To が空）。</summary>
public sealed record PlannedMove(string From, string To);

/// <summary>計画したときのファイルの状態。実行の直前に変わっていないか確かめる（§5.11 ③）。</summary>
public sealed record FileStamp(string RelativePath, long Size, DateTime ModifiedUtc);

/// <summary>名前の変更の計画。Moves の先頭が作品本体、続きが付属ファイル（字幕・JSON・表紙）。</summary>
public sealed record RenamePlan(string RootPath, string FromSourcePath, string ToSourcePath,
    IReadOnlyList<PlannedMove> Moves, IReadOnlyList<FileStamp> Stamps, string? Error)
{
    public bool IsValid => Error is null;

    public static RenamePlan Invalid(string error) => new("", "", "", [], [], error);
}

/// <summary>ごみ箱へ移す計画。Paths の先頭が作品本体、続きが付属ファイル。</summary>
public sealed record DeletePlan(string RootPath, IReadOnlyList<string> Paths, long TotalBytes,
    IReadOnlyList<FileStamp> Stamps, string? Error)
{
    public bool IsValid => Error is null;

    public static DeletePlan Invalid(string error) => new("", [], 0, [], error);
}

/// <summary>
/// 作品 1 件の名前の変更・ごみ箱への移動（§5.11 / §5.13）。
/// 手順は 計画（対象・衝突の一覧）→ 実行直前の再検証 → ジャーナル → 実行 → 結果の記録。
/// 同じ名前のファイルがあれば上書きせずに中止する。途中で失敗したら、済んだ分を元の名前に戻す。
/// </summary>
public static class WorkFileOperations
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM0", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT0", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Windows のファイル名として使えるか。使えなければ理由を返す。</summary>
    public static string? ValidateName(string name)
    {
        if (name.Length == 0)
            return "名前を入力してください";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return "次の文字は使えません: \\ / : * ? \" < > |";
        if (name.EndsWith('.') || name.EndsWith(' '))
            return "名前の最後に「.」や空白は使えません";
        if (ReservedNames.Contains(name.Split('.')[0].TrimEnd()))
            return $"「{name}」は Windows の予約名なので使えません";
        if (name.Length > 255)
            return "名前が長すぎます（255 文字まで）";
        return null;
    }

    /// <summary>
    /// 名前の変更を計画する。newName はファイル作品なら拡張子なし（拡張子は変えない）、フォルダー作品ならフォルダー名。
    /// 付属ファイル（本体と同じ名前で始まるもの）も合わせて改名する。
    /// </summary>
    public static RenamePlan PlanRename(string rootPath, string sourcePath, WorkUnit unit, IEnumerable<string> assetPaths, string newName)
    {
        newName = newName.Trim();
        if (ValidateName(newName) is { } error)
            return RenamePlan.Invalid(error);

        var parent = Path.GetDirectoryName(sourcePath) ?? "";
        var isFolder = unit == WorkUnit.Folder;
        var oldName = unit == WorkUnit.File ? Path.GetFileNameWithoutExtension(sourcePath) : Path.GetFileName(sourcePath);
        if (newName == oldName)
            return RenamePlan.Invalid("名前が変わっていません");

        var target = Path.Combine(parent, unit == WorkUnit.File ? newName + Path.GetExtension(sourcePath) : newName);
        // ファイルの束（v0.44.0）は束の名前のファイルそのものが無いので、束のファイルを 1 つずつ「束の名前」の部分だけ変える
        var moves = unit == WorkUnit.Group ? [] : new List<PlannedMove> { new(sourcePath, target) };
        if (!isFolder)
        {
            foreach (var asset in assetPaths)
            {
                var fileName = Path.GetFileName(asset);
                if (string.Equals(asset, sourcePath, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(Path.GetDirectoryName(asset) ?? "", parent, StringComparison.OrdinalIgnoreCase)
                    || !fileName.StartsWith(oldName, StringComparison.OrdinalIgnoreCase))
                    continue;
                moves.Add(new PlannedMove(asset, Path.Combine(parent, newName + fileName[oldName.Length..])));
            }
        }

        var stamps = new List<FileStamp>();
        foreach (var move in moves)
        {
            var from = Path.Combine(rootPath, move.From);
            var to = Path.Combine(rootPath, move.To);
            if (Stamp(rootPath, move.From) is not { } stamp)
            {
                if (move == moves[0] && unit != WorkUnit.Group)
                    return RenamePlan.Invalid($"「{move.From}」が見つかりません。再走査してください");
                continue;
            }
            stamps.Add(stamp);
            // 大文字小文字だけの変更は同じファイルなので衝突ではない
            if (Exists(to) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                return RenamePlan.Invalid($"「{Path.GetFileName(move.To)}」は既にあります（上書きしません）");
            if (to.Length >= 260 && from.Length < 260)
                return RenamePlan.Invalid("パスが長すぎます（260 文字以上になるとほかのアプリで開けないことがあります）");
        }
        if (stamps.Count == 0)
            return RenamePlan.Invalid($"「{oldName}」のファイルが見つかりません。再走査してください");
        if (moves.Select(m => m.To).Distinct(StringComparer.OrdinalIgnoreCase).Count() != moves.Count)
            return RenamePlan.Invalid("付属ファイルの新しい名前が重なります");

        return new RenamePlan(rootPath, sourcePath, target, moves.Where(m => stamps.Any(s => s.RelativePath == m.From)).ToList(), stamps, null);
    }

    /// <summary>ごみ箱へ移す計画。ごみ箱が使えないドライブでは計画を作らない（完全削除はしない）。</summary>
    public static DeletePlan PlanDelete(string rootPath, string sourcePath, WorkUnit unit, IEnumerable<string> assetPaths, IRecycleBin recycleBin) =>
        PlanDeleteCore(rootPath, sourcePath, unit, assetPaths, recycleBin);

    /// <summary>完全削除の計画（設定で許可したときだけ使う。§5.13）。ごみ箱の有無は見ない。</summary>
    public static DeletePlan PlanPermanentDelete(string rootPath, string sourcePath, WorkUnit unit, IEnumerable<string> assetPaths) =>
        PlanDeleteCore(rootPath, sourcePath, unit, assetPaths, null);

    private static DeletePlan PlanDeleteCore(string rootPath, string sourcePath, WorkUnit unit, IEnumerable<string> assetPaths, IRecycleBin? recycleBin)
    {
        if (unit == WorkUnit.Group)
        {
            // ファイルの束（v0.44.0）: 束のファイルを全部移す
            var files = assetPaths.Select(a => Stamp(rootPath, a)).OfType<FileStamp>().ToList();
            if (files.Count == 0)
                return DeletePlan.Invalid($"「{Path.GetFileName(sourcePath)}」のファイルが見つかりません。再走査してください");
            if (recycleBin?.CheckAvailable(Path.Combine(rootPath, files[0].RelativePath)) is { } unavailable)
                return DeletePlan.Invalid(unavailable);
            return new DeletePlan(rootPath, files.Select(s => s.RelativePath).ToList(), files.Sum(s => s.Size), files, null);
        }
        if (Stamp(rootPath, sourcePath) is not { } main)
            return DeletePlan.Invalid($"「{sourcePath}」が見つかりません。再走査してください");
        if (recycleBin?.CheckAvailable(Path.Combine(rootPath, sourcePath)) is { } reason)
            return DeletePlan.Invalid(reason);

        var stamps = new List<FileStamp> { main };
        if (unit == WorkUnit.File)
        {
            foreach (var asset in assetPaths.Where(a => !string.Equals(a, sourcePath, StringComparison.OrdinalIgnoreCase)))
            {
                if (Stamp(rootPath, asset) is { } stamp)
                    stamps.Add(stamp);
            }
        }
        var total = unit == WorkUnit.Folder ? FolderSize(Path.Combine(rootPath, sourcePath)) : stamps.Sum(s => s.Size);
        return new DeletePlan(rootPath, stamps.Select(s => s.RelativePath).ToList(), total, stamps, null);
    }

    /// <summary>名前の変更を実行する。失敗したら理由を返す（済んだ分は元に戻す）。</summary>
    public static string? ExecuteRename(RenamePlan plan, OperationJournal journal)
    {
        if (!plan.IsValid)
            return plan.Error;
        if (Reverify(plan.RootPath, plan.Stamps) is { } changed)
            return changed;
        foreach (var move in plan.Moves)
        {
            var from = Path.Combine(plan.RootPath, move.From);
            var to = Path.Combine(plan.RootPath, move.To);
            if (Exists(to) && !string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
                return $"「{Path.GetFileName(move.To)}」が作られていました（上書きしません）";
        }

        var id = Guid.NewGuid().ToString("D");
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "rename", "planned", plan.Moves));
        var done = new List<PlannedMove>();
        try
        {
            foreach (var move in plan.Moves)
            {
                Move(Path.Combine(plan.RootPath, move.From), Path.Combine(plan.RootPath, move.To));
                done.Add(move);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var rollback = Rollback(plan.RootPath, done);
            var message = $"名前を変更できませんでした: {ex.Message}" + (rollback is null ? "（元に戻しました）" : $"（元に戻せなかったもの: {rollback}）");
            journal.Append(new JournalEntry(id, DateTime.UtcNow, "rename", "failed", plan.Moves, message));
            return message;
        }
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "rename", "done", plan.Moves));
        return null;
    }

    /// <summary>ごみ箱へ移す。失敗したら理由を返す。</summary>
    public static string? ExecuteDelete(DeletePlan plan, IRecycleBin recycleBin, OperationJournal journal)
    {
        if (!plan.IsValid)
            return plan.Error;
        if (Reverify(plan.RootPath, plan.Stamps) is { } changed)
            return changed;

        var id = Guid.NewGuid().ToString("D");
        var moves = plan.Paths.Select(p => new PlannedMove(p, "")).ToList();
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "recycle", "planned", moves));
        List<string> paths = [.. plan.Paths.Select(p => Path.Combine(plan.RootPath, p))];
        var error = HeldFiles.While(paths, () => recycleBin.MoveToRecycleBin(paths));
        if (error is null && plan.Paths.Any(p => Exists(Path.Combine(plan.RootPath, p))))
            error = "ごみ箱へ移せなかったファイルがあります";
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "recycle", error is null ? "done" : "failed", moves, error));
        return error;
    }

    /// <summary>
    /// 完全に削除する（ごみ箱を通さない。元に戻せない）。設定で許可し、確認の画面で決定したときだけ呼ぶ。
    /// 途中で失敗したら理由を返す（消えた分は戻らないので、残ったものを理由に書く）。
    /// </summary>
    public static string? ExecutePermanentDelete(DeletePlan plan, OperationJournal journal)
    {
        if (!plan.IsValid)
            return plan.Error;
        if (Reverify(plan.RootPath, plan.Stamps) is { } changed)
            return changed;

        var id = Guid.NewGuid().ToString("D");
        var moves = plan.Paths.Select(p => new PlannedMove(p, "")).ToList();
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "delete", "planned", moves));
        var failed = new List<string>();
        string? firstError = null;
        foreach (var path in plan.Paths)
        {
            var full = Path.Combine(plan.RootPath, path);
            try
            {
                if (Directory.Exists(full))
                    FileMarks.DeleteFolder(full);
                else if (File.Exists(full))
                    FileMarks.DeleteFile(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(path);
                firstError ??= ex.Message;
            }
        }
        var error = failed.Count == 0 ? null : $"削除できなかったものがあります（{string.Join("、", failed)}）: {firstError}";
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "delete", error is null ? "done" : "failed", moves, error));
        return error;
    }

    private static string? Reverify(string rootPath, IReadOnlyList<FileStamp> stamps)
    {
        foreach (var stamp in stamps)
        {
            if (Stamp(rootPath, stamp.RelativePath) != stamp)
                return $"「{stamp.RelativePath}」が計画のあとに変更されました。もう一度やりなおしてください";
        }
        return null;
    }

    private static string? Rollback(string rootPath, List<PlannedMove> done)
    {
        var failed = new List<string>();
        for (var i = done.Count - 1; i >= 0; i--)
        {
            try
            {
                Move(Path.Combine(rootPath, done[i].To), Path.Combine(rootPath, done[i].From));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(done[i].To);
            }
        }
        return failed.Count == 0 ? null : string.Join("、", failed);
    }

    /// <summary>上書きしない移動。大文字小文字だけの変更は、一時的な名前を経由する。</summary>
    private static void Move(string from, string to)
    {
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            var temp = from + ".mediashelf-" + Guid.NewGuid().ToString("N")[..8];
            MoveRaw(from, temp);
            MoveRaw(temp, to);
            return;
        }
        MoveRaw(from, to);
    }

    private static void MoveRaw(string from, string to)
    {
        if (Directory.Exists(from))
            HeldFiles.MoveFolder(from, to);
        else
            File.Move(from, to, overwrite: false);
    }

    private static bool Exists(string fullPath) => File.Exists(fullPath) || Directory.Exists(fullPath);

    private static FileStamp? Stamp(string rootPath, string relativePath)
    {
        var full = Path.Combine(rootPath, relativePath);
        if (File.Exists(full))
        {
            var info = new FileInfo(full);
            return new FileStamp(relativePath, info.Length, info.LastWriteTimeUtc);
        }
        return Directory.Exists(full) ? new FileStamp(relativePath, 0, Directory.GetLastWriteTimeUtc(full)) : null;
    }

    private static long FolderSize(string fullPath)
    {
        try
        {
            return new DirectoryInfo(fullPath).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true })
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }
}
