using MediaShelf.Core.Model;

namespace MediaShelf.Organizing;

/// <summary>展開するファイル 1 つ。Entry は ZIP の中での名前、RelativePath は展開先の中でのパス（区切りは \）。</summary>
public sealed record ExtractEntry(string Entry, string RelativePath, long SizeBytes);

/// <summary>
/// ZIP の展開の計画（v0.38.0。§5.8・2026-10-30 ユーザー決定: ZIP の隣に同じ名前のフォルダーで展開する）。
/// Error があれば展開しない。StrippedFolder は中身がすべて 1 つのフォルダーに入っていたときのその名前（二重のフォルダーにしない）。
/// </summary>
public sealed record ExtractPlan(string ZipPath, string Destination, IReadOnlyList<ExtractEntry> Files, IReadOnlyList<string> Folders,
    string? StrippedFolder, string? Error)
{
    public long TotalBytes => Files.Sum(f => f.SizeBytes);

    public bool IsValid => Error is null;
}

/// <summary>
/// ZIP を展開する（§5.11 の手順: 計画 → 検証 → ジャーナル → 実行）。元の ZIP は読むだけで変えない。
/// 先に「展開先.mediashelf-partial」へ書き出し、全部書けたら展開先の名前にする。展開先がすでにあれば上書きせず止める。
/// 中のファイルは実行しない。
/// </summary>
public static class ZipExtractor
{
    /// <summary>エントリ数の上限（壊れた ZIP・極端に多いもので止まらないように）。</summary>
    public const int MaxEntries = 200_000;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>展開先（ZIP の隣の、拡張子を除いた名前のフォルダー）。</summary>
    public static string DestinationOf(string zipPath) =>
        Path.Combine(Path.GetDirectoryName(zipPath)!, Path.GetFileNameWithoutExtension(zipPath).TrimEnd(' ', '.'));

    /// <summary>計画を作って確かめる。availableBytes は展開先のドライブの空き（null なら調べない）。</summary>
    public static ExtractPlan Plan(string zipPath, long? availableBytes = null)
    {
        var destination = DestinationOf(zipPath);
        ExtractPlan Fail(string error) => new(zipPath, destination, [], [], null, error);

        if (!File.Exists(zipPath))
            return Fail("ZIP が見つかりません");
        if (Path.GetFileName(destination).Length == 0)
            return Fail("展開先のフォルダー名を決められません（ZIP の名前を確かめてください）");
        if (Directory.Exists(destination) || File.Exists(destination))
            return Fail($"同じ名前のフォルダーがすでにあります（{Path.GetFileName(destination)}）。上書きはしません");
        if (Directory.Exists(destination + MoveExecutor.PartialSuffix) || File.Exists(destination + MoveExecutor.PartialSuffix))
            return Fail("前回の途中の展開が残っています。お手入れの「バックアップ」の「途中で止まった操作」で片付けてから、もう一度展開してください");

        List<(string Entry, string Name, long Size, bool IsFolder)> items;
        try
        {
            using var archive = ZipNames.OpenRead(zipPath);
            if (archive.Entries.Count > MaxEntries)
                return Fail($"ZIP の中のファイルが多すぎます（{archive.Entries.Count:N0} 個。{MaxEntries:N0} 個まで）");
            items = [];
            foreach (var entry in archive.Entries)
            {
                if (entry.IsEncrypted)
                    return Fail("パスワード付きの ZIP は展開できません");
                var name = entry.FullName.Replace('/', '\\').TrimEnd('\\');
                if (name.Length == 0)
                    continue;
                items.Add((entry.FullName, name, entry.Length, ZipNames.IsDirectory(entry)));
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return Fail("ZIP を読めません: " + ex.Message);
        }
        if (!items.Any(i => !i.IsFolder))
            return Fail("ZIP の中にファイルがありません");

        // すべてが 1 つのフォルダーに入っていれば、そのフォルダーの中身を展開先に置く（「名前\名前\Game.exe」にしない）
        var tops = items.Select(i => i.Name.Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var stripped = tops.Count == 1 && items.Where(i => !i.IsFolder).All(i => i.Name.Contains('\\')) ? tops[0] : null;

        var files = new List<ExtractEntry>();
        var folders = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (entry, name, size, isFolder) in items)
        {
            var relative = stripped is null ? name : name.Length > stripped.Length ? name[(stripped.Length + 1)..] : "";
            if (relative.Length == 0)
                continue;
            if (CheckPath(relative) is { } reason)
                return Fail($"ZIP の中に展開できない名前があります（{name}）: {reason}");
            if (isFolder)
            {
                folders.Add(relative);
                continue;
            }
            if (!seen.Add(relative))
                return Fail($"ZIP の中に同じ名前のファイルが 2 つあります（{name}）");
            files.Add(new ExtractEntry(entry, relative, size));
            for (var parent = Path.GetDirectoryName(relative); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                folders.Add(parent);
        }
        if (files.Any(f => folders.Contains(f.RelativePath)))
            return Fail("ZIP の中に、ファイルとフォルダーで同じ名前のものがあります");

        var plan = new ExtractPlan(zipPath, destination, files, folders.ToList(), stripped, null);
        // 空きは中身の合計＋1%（ファイルシステムの分）
        if (availableBytes is { } free && plan.TotalBytes + plan.TotalBytes / 100 > free)
            return plan with { Error = $"空き容量が足りません（展開に {Format(plan.TotalBytes)}、空き {Format(free)}）" };
        return plan;
    }

    /// <summary>
    /// 展開する。ジャーナルに予定を書いてから、途中のフォルダーへ書き出し、1 つずつ大きさを照合して、最後に展開先の名前にする。
    /// 失敗・取り消しのときは途中のフォルダーを消す（ZIP と、ほかのファイルには触れない）。失敗の理由を返す（成功なら null）。
    /// </summary>
    public static string? Execute(ExtractPlan plan, OperationJournal? journal, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (plan.Error is { } planError)
            return planError;
        // 計画のあとに作られていないか、直前にもう一度確かめる
        if (Directory.Exists(plan.Destination) || File.Exists(plan.Destination))
            return $"同じ名前のフォルダーがすでにあります（{Path.GetFileName(plan.Destination)}）。上書きはしません";
        var partial = plan.Destination + MoveExecutor.PartialSuffix;
        if (Directory.Exists(partial) || File.Exists(partial))
            return "前回の途中の展開が残っています";

        var id = Guid.NewGuid().ToString("N");
        var moves = new[] { new PlannedMove(plan.ZipPath, plan.Destination) };
        journal?.Append(new JournalEntry(id, DateTime.UtcNow, "extract", "planned", moves));
        try
        {
            Directory.CreateDirectory(partial);
            foreach (var folder in plan.Folders)
                Directory.CreateDirectory(Path.Combine(partial, folder));
            using (var archive = ZipNames.OpenRead(plan.ZipPath))
            {
                var entries = archive.Entries.ToLookup(e => e.FullName, StringComparer.Ordinal);
                long done = 0;
                var buffer = new byte[1 << 20];
                foreach (var file in plan.Files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = entries[file.Entry].FirstOrDefault()
                        ?? throw new InvalidDataException($"ZIP の中身が計画のあとで変わりました（{file.Entry}）");
                    var target = Path.Combine(partial, file.RelativePath);
                    long written;
                    using (var input = entry.Open())
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        // 大きなファイルの途中でも、取り消し・裏の作業の休みに応える
                        int read;
                        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            Core.Jobs.JobPause.Checkpoint();
                            output.Write(buffer, 0, read);
                            progress?.Report(done + output.Length);
                        }
                        written = output.Length;
                    }
                    if (written != entry.Length)
                        throw new InvalidDataException($"展開した大きさが合いません（{file.RelativePath}）");
                    TrySetTime(target, entry.LastWriteTime);
                    done += written;
                    progress?.Report(done);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            Directory.Move(partial, plan.Destination);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OperationCanceledException)
        {
            var message = ex is OperationCanceledException ? "取り消しました" : ex.Message;
            var cleaned = TryDelete(partial);
            journal?.Append(new JournalEntry(id, DateTime.UtcNow, "extract", cleaned ? "failed" : "planned", moves, message));
            return ex is OperationCanceledException
                ? "展開を取り消しました" + (cleaned ? "" : "（途中のフォルダーを消せませんでした）")
                : "展開できませんでした: " + message + (cleaned ? "" : "（途中のフォルダーを消せませんでした）");
        }
        journal?.Append(new JournalEntry(id, DateTime.UtcNow, "extract", "done", moves));
        return null;
    }

    /// <summary>展開先の中でのパスとして使えるか。使えなければ理由。</summary>
    private static string? CheckPath(string relative)
    {
        if (Path.IsPathRooted(relative) || relative.Contains(':'))
            return "ドライブや絶対パスを含みます";
        foreach (var part in relative.Split('\\'))
        {
            if (part.Length == 0 || part is "." or "..")
                return "「..」などの名前を含みます";
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return "使えない文字を含みます";
            if (part.EndsWith(' ') || part.EndsWith('.'))
                return "名前の最後が空白か「.」です";
            if (ReservedNames.Contains(Path.GetFileNameWithoutExtension(part)))
                return "Windows で使えない名前です";
        }
        return null;
    }

    private static void TrySetTime(string path, DateTimeOffset time)
    {
        try
        {
            if (time.Year >= 1980)
                File.SetLastWriteTimeUtc(path, time.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 日時は付けられなくてもよい
        }
    }

    private static bool TryDelete(string partial)
    {
        try
        {
            if (Directory.Exists(partial))
                Directory.Delete(partial, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string Format(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / (double)(1L << 30):0.0} GB" : $"{bytes / (double)(1L << 20):0.0} MB";
}
