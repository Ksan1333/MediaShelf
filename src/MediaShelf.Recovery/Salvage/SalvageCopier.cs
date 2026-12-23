using System.Security.Cryptography;

namespace MediaShelf.Recovery.Salvage;

/// <summary>取り出すパーティション 1 つ。Folder は、書き出し先の中の段（1 つだけなら空。<c>\</c> で区切れる）。</summary>
public sealed record SalvagePart(ISalvageFiles Files, string Folder);

/// <summary>進み具合。Bytes は読み終えた大きさ（飛ばした分・失敗した分も含む）。</summary>
/// <param name="File">今のファイルの進み具合（0〜100）。</param>
public readonly record struct SalvageProgress(string Current, long Files, long Bytes, int Problems, bool IsChecking, double File = 100);

/// <summary>取り出せなかったもの・一部だけのもの。</summary>
public sealed record SalvageProblem(string Path, string Reason);

/// <summary>取り出しの結果。Stopped は、途中で止めた理由（最後まで進んだら null）。</summary>
public sealed record SalvageReport(long Copied, long CopiedBytes, long Skipped, IReadOnlyList<SalvageProblem> Failed, IReadOnlyList<SalvageProblem> Partial, string? Stopped, bool Cancelled)
{
    public bool IsComplete => Stopped is null && !Cancelled;
}

/// <summary>
/// 選んだファイルを、元のフォルダーの形のまま書き出す。隣に一時の名前で写し、ディスクへ確定させ、読み直して写したときの SHA-256 と比べ、
/// 日時を付けてから名前を付ける（MoveExecutor.CopyFiles と同じ流れ。元は Helper の向こうなので、こちらで書く）。上書きはしない。
/// 同じ名前・大きさ・更新日時のものがもうあれば済みとして飛ばすので、途中で止めても続きからできる。
/// </summary>
public sealed class SalvageCopier
{
    public const string PartialSuffix = ".mediashelf-partial";
    public const string RecordName = "救出の記録.txt";
    private const int FailuresBeforeCheck = 5;

    /// <summary>確定と照合をまとめて行う大きさと数。</summary>
    public long BatchBytes { get; init; } = 64L << 20;
    public int BatchFiles { get; init; } = 100;

    /// <summary>1 回に読む大きさ。</summary>
    internal int ChunkSize { get; init; } = ReadArgs.MaxCount;

    /// <summary>テスト用: 1 ファイルを写し終えるたびに呼ぶ（一時の名前）。</summary>
    internal Action<string>? AfterFileCopied { get; init; }

    private sealed record Pending(string Temp, string Target, string Source, long Size, byte[] Hash, DateTime Created, DateTime Modified, int Bad);

    private sealed class Run
    {
        public long Copied, CopiedBytes, Skipped, Files, Bytes, Waiting;
        public int FailuresInRow;
        public readonly List<SalvageProblem> Failed = [], Partial = [];
        public readonly List<Pending> Batch = [];
        public readonly HashSet<string> Used = new(StringComparer.OrdinalIgnoreCase); // この回に使った名前（別のファイルを「済み」と間違えないように）
        public readonly Dictionary<string, string> Folders = new(StringComparer.Ordinal);
        public int Problems => Failed.Count + Partial.Count;
    }

    /// <summary>destination は、この取り出しのためのフォルダー。keepPartial なら、読めない所のあるファイルも「名前.partial.拡張子」で残す。</summary>
    public async Task<SalvageReport> CopyAsync(IReadOnlyList<SalvagePart> parts, string destination, bool keepPartial,
        IProgress<SalvageProgress>? progress = null, CancellationToken ct = default)
    {
        var run = new Run();
        string? stopped = null;
        var cancelled = false;
        try
        {
            Directory.CreateDirectory(destination);
            foreach (var part in parts)
            {
                var root = part.Folder.Split('\\', StringSplitOptions.RemoveEmptyEntries).Aggregate(destination, (at, name) => Path.Combine(at, SalvageNames.Safe(name)));
                void Unread(string path, string reason) => run.Failed.Add(new(Shown(part, path.Length == 0 ? "（一番上のフォルダー）" : path), reason));
                await foreach (var file in part.Files.FilesAsync(Unread, ct).ConfigureAwait(false))
                {
                    await CopyOneAsync(run, part, file, root, keepPartial, progress, ct).ConfigureAwait(false);
                    if (run.Waiting >= BatchBytes || run.Batch.Count >= BatchFiles)
                        Commit(run, progress);
                    if (run.FailuresInRow >= FailuresBeforeCheck)
                    {
                        run.FailuresInRow = 0;
                        await EnsureAliveAsync(part.Files, ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        catch (SalvageSourceLostException ex)
        {
            stopped = ex.Message;
        }
        catch (DestinationException ex)
        {
            stopped = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            stopped = $"書き出し先に書けません: {ex.Message}";
        }
        try
        {
            Commit(run, progress); // 止めても、写し終えたものは残す
        }
        catch (DestinationException ex)
        {
            stopped ??= ex.Message;
        }
        foreach (var left in run.Batch)
            TryDelete(left.Temp);
        var report = new SalvageReport(run.Copied, run.CopiedBytes, run.Skipped, run.Failed, run.Partial, stopped, cancelled);
        WriteRecord(destination, report);
        return report;
    }

    private async Task CopyOneAsync(Run run, SalvagePart part, SalvageFile file, string root, bool keepPartial, IProgress<SalvageProgress>? progress, CancellationToken ct)
    {
        var shown = Shown(part, file.Path);
        var before = run.Bytes;
        var expected = file.Entry.Size;
        void Report() => progress?.Report(new(shown, run.Files, run.Bytes, run.Problems, false,
            expected > 0 ? Math.Clamp(100.0 * (run.Bytes - before) / expected, 0, 100) : 100));
        Report();
        string? temp = null;
        try
        {
            var slash = file.Path.LastIndexOf('\\');
            var wanted = Path.Combine(FolderFor(run, root, slash < 0 ? "" : file.Path[..slash]), SalvageNames.Safe(file.Path[(slash + 1)..]));
            // 索引の大きさ・日時は古いことがあるので、中身を開いて分かる正しい値で比べる
            var chunk = await part.Files.ReadAsync(file, 0, ChunkSize, ct).ConfigureAwait(false);
            expected = chunk.Size;
            if (IsDone(run, wanted, chunk) || IsDone(run, SalvageNames.Insert(wanted, ".partial"), chunk))
            {
                run.Skipped++;
                run.FailuresInRow = 0;
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(wanted)!);
            temp = wanted + PartialSuffix;
            for (var n = 1; run.Batch.Any(b => b.Temp.Equals(temp, StringComparison.OrdinalIgnoreCase)); n++)
                temp = $"{wanted} ({n}){PartialSuffix}";
            var bad = 0;
            byte[] hash;
            await using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                for (long at = 0; ;)
                {
                    at += chunk.Data.Length;
                    // 書いている間に、次の塊を読んでおく
                    var ahead = at < chunk.Size ? part.Files.ReadAsync(file, at, (int)Math.Min(ChunkSize, chunk.Size - at), ct) : null;
                    try
                    {
                        sha.AppendData(chunk.Data);
                        await output.WriteAsync(chunk.Data, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        _ = ahead?.ContinueWith(t => t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                        throw;
                    }
                    bad += chunk.Bad;
                    run.Bytes += chunk.Data.Length;
                    Report();
                    if (ahead is null)
                        break;
                    chunk = await ahead.ConfigureAwait(false);
                    if (chunk.Data.Length == 0)
                        throw new SalvageReadException("ファイルの中身が途中で終わっています");
                }
                hash = sha.GetHashAndReset();
            }
            AfterFileCopied?.Invoke(temp);
            if (bad > 0 && !keepPartial)
            {
                TryDelete(temp);
                run.Failed.Add(new(shown, BadText(bad)));
                return; // 読めない所があっただけで、ディスクは答えている
            }
            var target = Free(run, bad > 0 ? SalvageNames.Insert(wanted, ".partial") : wanted);
            run.Used.Add(target);
            run.Batch.Add(new(temp, target, shown, chunk.Size, hash, chunk.CreatedUtc, chunk.ModifiedUtc, bad));
            run.Waiting += chunk.Size;
            run.FailuresInRow = 0;
        }
        catch (SalvageReadException ex)
        {
            if (temp is not null)
                TryDelete(temp);
            run.Failed.Add(new(shown, ex.Message));
            run.FailuresInRow++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (temp is not null)
                TryDelete(temp);
            ThrowIfUnusable(ex, root);
            run.Failed.Add(new(shown, $"書き出せませんでした: {ex.Message}"));
        }
        catch when (temp is not null) // 中止・ディスクが外れた
        {
            TryDelete(temp);
            throw;
        }
        finally
        {
            run.Files++;
            run.Bytes = before + expected; // 途中でやめたものも、全体の割合では済んだ分に入れる
            Report();
        }
    }

    /// <summary>まとめて確定させ、読み直して照合し、日時と名前を付ける。</summary>
    private static void Commit(Run run, IProgress<SalvageProgress>? progress)
    {
        foreach (var file in run.Batch.ToList())
        {
            progress?.Report(new(file.Source, run.Files, run.Bytes, run.Problems, true));
            try
            {
                using (var stream = new FileStream(file.Temp, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    stream.Flush(flushToDisk: true);
                using (var stream = File.OpenRead(file.Temp))
                {
                    if (stream.Length != file.Size || !SHA256.HashData(stream).AsSpan().SequenceEqual(file.Hash))
                        throw new IOException("書いたものを読み直すと、中身が違いました");
                }
                SetTimes(file);
                File.Move(file.Temp, file.Target, overwrite: false);
                run.Copied++;
                run.CopiedBytes += file.Size;
                if (file.Bad > 0)
                    run.Partial.Add(new(file.Source, BadText(file.Bad)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ThrowIfUnusable(ex, Path.GetDirectoryName(file.Target)!);
                TryDelete(file.Temp);
                run.Failed.Add(new(file.Source, $"書き出せませんでした: {ex.Message}"));
            }
            run.Batch.Remove(file);
        }
        run.Waiting = 0;
    }

    private static void SetTimes(Pending file)
    {
        // exFAT・FAT は 1980 年より前を書けない。日時が付かないだけで、中身は捨てない
        foreach (var (set, time) in new (Action<string, DateTime> Set, DateTime Time)[] { (File.SetCreationTimeUtc, file.Created), (File.SetLastWriteTimeUtc, file.Modified) })
        {
            try
            {
                if (time.Year >= 1601)
                    set(file.Temp, time);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException)
            {
            }
        }
    }

    /// <summary>前の回に、この名前（か「名前 (1)」…）で取り出してあるか。</summary>
    private static bool IsDone(Run run, string wanted, ReadResult source)
    {
        for (var n = 0; ; n++)
        {
            var path = n == 0 ? wanted : SalvageNames.Insert(wanted, $" ({n})");
            if (run.Used.Contains(path))
                continue;
            var there = new FileInfo(path);
            if (!there.Exists)
                return false;
            // 形で探したものには日時がない。名前にディスクの場所が入っているので、大きさだけで比べる
            if (there.Length == source.Size && (source.ModifiedUtc.Year < 1601 || (there.LastWriteTimeUtc - source.ModifiedUtc).Duration() <= TimeSpan.FromSeconds(2)))
            {
                run.Used.Add(path);
                return true;
            }
        }
    }

    /// <summary>元のフォルダーを置く場所。使えない字を直した名前が、隣のファイルと同じになったら、後ろに「_」を足す。</summary>
    private static string FolderFor(Run run, string root, string folder)
    {
        if (folder.Length == 0)
            return root;
        var key = root + "|" + folder;
        if (run.Folders.TryGetValue(key, out var known))
            return known;
        var slash = folder.LastIndexOf('\\');
        var path = Path.Combine(FolderFor(run, root, slash < 0 ? "" : folder[..slash]), SalvageNames.Safe(folder[(slash + 1)..]));
        while (run.Used.Contains(path) || File.Exists(path))
            path += "_";
        return run.Folders[key] = path;
    }

    private static string Free(Run run, string wanted)
    {
        for (var n = 0; ; n++)
        {
            var path = n == 0 ? wanted : SalvageNames.Insert(wanted, $" ({n})");
            if (!run.Used.Contains(path) && !Path.Exists(path))
                return path;
        }
    }

    /// <summary>読めないファイルが続いたら、ディスクがまだ答えるかを確かめる（外れていたら、残りを 1 件ずつ失敗にしない）。</summary>
    private static async Task EnsureAliveAsync(ISalvageFiles files, CancellationToken ct)
    {
        try
        {
            await files.PingAsync(ct).ConfigureAwait(false);
        }
        catch (SalvageReadException ex)
        {
            throw new SalvageSourceLostException($"ディスクを読めなくなりました（{ex.Message}）。つなぎ直してから、同じ書き出し先でもう一度始めると続きから進みます");
        }
    }

    private static void ThrowIfUnusable(Exception ex, string folder)
    {
        if ((ex.HResult & 0xFFFF) is 39 or 112) // ERROR_HANDLE_DISK_FULL・ERROR_DISK_FULL
            throw new DestinationException("書き出し先の空きがなくなりました。空きを増やしてもう一度始めると続きから進みます");
        if (!Directory.Exists(Path.GetPathRoot(Path.GetFullPath(folder))))
            throw new DestinationException("書き出し先のディスクが見つからなくなりました。つなぎ直してもう一度始めると続きから進みます");
    }

    private static string Shown(SalvagePart part, string path) => part.Folder.Length == 0 ? path : part.Folder + "\\" + path;

    private static string BadText(long bad) => $"ディスクに読めない所があります（{Math.Max(1, bad / 1024):N0} KB）";

    /// <summary>何を取り出し、何を取り出せなかったかを、書き出し先に残す（続けて行ったら、後ろに足す）。</summary>
    private static void WriteRecord(string folder, SalvageReport report)
    {
        var lines = new List<string>
        {
            $"■ {DateTime.Now:yyyy/MM/dd HH:mm} {(report.Cancelled ? "中止しました" : report.Stopped is { } why ? "途中で止まりました: " + why : "終わりました")}",
            $"取り出したもの {report.Copied:N0} 件（{report.CopiedBytes:N0} バイト）・前に取り出してあったもの {report.Skipped:N0} 件",
        };
        foreach (var (title, items) in new[] { ("読めた分だけ取り出したもの（名前に .partial が付きます）", report.Partial), ("取り出せなかったもの", report.Failed) })
        {
            if (items.Count == 0)
                continue;
            lines.Add($"{title} {items.Count:N0} 件");
            lines.AddRange(items.Select(i => $"  {i.Path} … {i.Reason}"));
        }
        lines.Add("");
        try
        {
            File.AppendAllLines(Path.Combine(folder, RecordName), lines, System.Text.Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 結果は画面にも出る
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>書き出し先が使えない（空きがない・外れた）。</summary>
    private sealed class DestinationException(string message) : Exception(message);
}
