using System.Security.Cryptography;

namespace MediaShelf.Organizing;

/// <summary>移動の実行で使うファイルシステムの性質（テストで差し替える）。</summary>
public interface IMoveEnvironment
{
    /// <summary>2 つのパスが同じボリュームにあるか（同じなら名前の付け替えで移す）。</summary>
    bool SameVolume(string a, string b);

    /// <summary>パスのドライブの空き容量（バイト）。わからなければ null。</summary>
    long? FreeSpace(string path);
}

/// <summary>実際のドライブを調べる。</summary>
public sealed class FileSystemMoveEnvironment : IMoveEnvironment
{
    public static FileSystemMoveEnvironment Instance { get; } = new();

    public bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    public long? FreeSpace(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root ? new DriveInfo(root).AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>コピーの段階（2026-11-20 完全バックアップの改善の段階①: 写したあとの書き込みの確定と照合の間も、進み具合を出す）。</summary>
public enum CopyPhase
{
    /// <summary>一時の名前へ写している。</summary>
    Copy,

    /// <summary>写したものをディスクへ確定させている。</summary>
    Flush,

    /// <summary>写したものを読み直して照合している。</summary>
    Verify,
}

/// <summary>コピーの進み具合。Done はいまの段階で済んだ大きさ（バイト）、Total は 1 回のコピーで扱う全体の大きさ。</summary>
public readonly record struct CopyProgress(CopyPhase Phase, long Done, long Total);

/// <summary>移動 1 件の結果。Error が null なら成功。Leftover は移動はできたが元を消せなかったものなど、手で片付けるもの。</summary>
public sealed record MoveResult(string? Error, string? Leftover = null)
{
    public bool Succeeded => Error is null;
}

/// <summary>
/// 作品 1 件の移動を実行する（§5.11 ③〜⑤）。Moves はフルパスの元 → 先（先頭が本体、続きが付属ファイル）。
/// 手順: 実行直前の再検証（元がある・先が空いている・空き容量）→ ジャーナル → 実行 → 結果をジャーナルへ。
/// 同じボリューム: 名前の付け替えで移し、途中で失敗したら済んだ分を戻す。
/// 別のボリューム: 先の隣に一時の名前（*.mediashelf-partial）でコピー → サイズと SHA-256 で照合 → 先の名前に付け替え → 元を消す。
/// 照合に失敗したら・取り消したら、一時のコピーを消して元はそのまま残す（元は照合が済むまで消さない）。上書きは一切しない。
/// </summary>
public sealed class MoveExecutor(OperationJournal journal, IMoveEnvironment? environment = null)
{
    public const string PartialSuffix = ".mediashelf-partial";
    private const int BufferSize = 1 << 20;

    private readonly IMoveEnvironment _environment = environment ?? FileSystemMoveEnvironment.Instance;

    /// <summary>
    /// コピーしながら求めた元の SHA-256（一時のコピーのパス → ハッシュ。v1.14.1）。照合で元を読み直さないため
    /// （USB の HDD どうしの完全バックアップで、元を 2 回読むのがいちばん重かった）。CopyVerifyCommit のたびに作り直す。
    /// </summary>
    private readonly Dictionary<string, byte[]> _sourceHashes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>テスト用: 1 ファイルをコピーし終えるたびに呼ぶ（一時のコピーのパス）。中断・照合の失敗を再現する。</summary>
    public Action<string>? AfterFileCopied { get; init; }

    /// <summary>別のボリュームへの移動か（コピーして照合してから元を消すやり方になる）。</summary>
    public bool IsCrossVolume(IReadOnlyList<PlannedMove> moves) => moves.Count > 0 && !_environment.SameVolume(moves[0].From, moves[0].To);

    public MoveResult Execute(IReadOnlyList<PlannedMove> moves, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        if (moves.Count == 0)
            return new MoveResult("移すものがありません");
        foreach (var move in moves)
        {
            if (!Exists(move.From))
                return new MoveResult($"「{Path.GetFileName(move.From)}」が見つかりません（計画のあとに移動・削除されました）");
            if (Exists(move.To))
                return new MoveResult($"移動先に「{Path.GetFileName(move.To)}」が作られていました（上書きしません）");
            if (Exists(move.To + PartialSuffix))
                return new MoveResult($"移動先に前回の途中のコピー「{Path.GetFileName(move.To + PartialSuffix)}」があります。整理の画面の「中断した操作」で片付けてください");
        }
        return IsCrossVolume(moves) ? CopyThenRemove(moves, CopyBytesOnly(progress), cancellationToken) : Rename(moves);
    }

    /// <summary>写した大きさだけを受け取る呼び出し元のために、コピーの段階の報告だけを渡す。</summary>
    private static IProgress<CopyProgress>? CopyBytesOnly(IProgress<long>? progress) =>
        progress is null ? null : new Relay<CopyProgress>(p =>
        {
            if (p.Phase == CopyPhase.Copy)
                progress.Report(p.Done);
        });

    private sealed class Relay<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private MoveResult Rename(IReadOnlyList<PlannedMove> moves)
    {
        var id = Guid.NewGuid().ToString("D");
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "move", "planned", moves));
        var done = new List<PlannedMove>();
        try
        {
            foreach (var move in moves)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
                if (Directory.Exists(move.From))
                    Directory.Move(move.From, move.To);
                else
                    File.Move(move.From, move.To, overwrite: false);
                done.Add(move);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var failed = new List<string>();
            for (var i = done.Count - 1; i >= 0; i--)
            {
                try
                {
                    if (Directory.Exists(done[i].To))
                        Directory.Move(done[i].To, done[i].From);
                    else
                        File.Move(done[i].To, done[i].From, overwrite: false);
                }
                catch (Exception back) when (back is IOException or UnauthorizedAccessException)
                {
                    failed.Add(done[i].To);
                }
            }
            var message = $"移動できませんでした（使用中かもしれません）: {ex.Message}"
                + (failed.Count == 0 ? (done.Count > 0 ? "（済んだ分は元に戻しました）" : "") : $"（元に戻せなかったもの: {string.Join("、", failed)}）");
            journal.Append(new JournalEntry(id, DateTime.UtcNow, "move", "failed", moves, message));
            return new MoveResult(message);
        }
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "move", "done", moves));
        return new MoveResult(null);
    }

    /// <summary>
    /// 元を残したままコピーする（D: 連動で、バックアップ先に元がないときに保管先からコピーする。§5.12「新規はコピー＋照合」）。
    /// 手順は別ドライブへの移動と同じ（一時の名前でコピー → 照合 → 確定）で、元は消さない。上書きはしない。
    /// </summary>
    public MoveResult Copy(IReadOnlyList<PlannedMove> moves, IProgress<CopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (moves.Count == 0)
            return new MoveResult("コピーするものがありません");
        foreach (var move in moves)
        {
            if (!Exists(move.From))
                return new MoveResult($"「{Path.GetFileName(move.From)}」が見つかりません");
            if (Exists(move.To))
                return new MoveResult($"コピー先に「{Path.GetFileName(move.To)}」があります（上書きしません）");
            if (Exists(move.To + PartialSuffix))
                return new MoveResult($"コピー先に前回の途中のコピー「{Path.GetFileName(move.To + PartialSuffix)}」があります。整理の画面の「中断した操作」で片付けてください");
        }
        var (failure, id) = CopyVerifyCommit("copy", moves, progress, cancellationToken);
        if (failure is not null)
            return failure;
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "copy", "done", moves));
        return new MoveResult(null);
    }

    /// <summary>
    /// 置き換える（2026-11-20 完全バックアップの改善の段階①）: 新しい方（move.From）を先の隣に一時の名前（*.mediashelf-partial）で写して照合 →
    /// moveOldAway で先にある古い方を退ける → 一時の名前を先の名前に付け替える。古い方は照合が済むまで動かさないので、
    /// 写せなかった・中止した・照合に失敗したときは、先は前のまま残る（どちらの版もない時間を作らない）。
    /// moveOldAway は退けられなかった理由を返す（退けたら null）。退けられなければ一時のコピーを消して、先は前のまま残す。
    /// </summary>
    public MoveResult Replace(PlannedMove move, Func<string?> moveOldAway, IProgress<CopyProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        if (!Exists(move.From))
            return new MoveResult($"「{Path.GetFileName(move.From)}」が見つかりません");
        if (Exists(move.To + PartialSuffix))
            return new MoveResult($"コピー先に前回の途中のコピー「{Path.GetFileName(move.To + PartialSuffix)}」があります。整理の画面の「中断した操作」で片付けてください");
        var (failure, id) = CopyVerifyCommit("copy", [move], progress, cancellationToken, moveOldAway);
        if (failure is not null)
            return failure;
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "copy", "done", [move]));
        return new MoveResult(null);
    }

    private MoveResult CopyThenRemove(IReadOnlyList<PlannedMove> moves, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        var (failure, id) = CopyVerifyCommit("copy-move", moves, progress, cancellationToken);
        if (failure is not null)
            return failure;
        var leftovers = new List<string>();
        foreach (var move in moves)
        {
            try
            {
                if (Directory.Exists(move.From))
                    Directory.Delete(move.From, recursive: true);
                else
                    File.Delete(move.From);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                leftovers.Add(move.From);
            }
        }
        var leftover = leftovers.Count == 0 ? null : $"移動先へのコピーは済みましたが、元を消せなかったものがあります（使用中かもしれません。手で消してください）: {string.Join("、", leftovers)}";
        journal.Append(new JournalEntry(id, DateTime.UtcNow, "copy-move", "done", moves, leftover));
        return new MoveResult(null, leftover);
    }

    /// <summary>
    /// 一時の名前でコピー → 照合 → 先の名前に確定する（元は消さない）。失敗したら一時のコピーを消して結果を返す。
    /// 成功したら (null, ジャーナルの Id)。ジャーナルは copied まで書く（done は呼び出し側）。
    /// beforeCommit は照合が済んでから確定する前に呼ぶ（置き換えで古い方を退ける）。理由を返したら確定せずに一時のコピーを消す。
    /// 進み具合は、写す・確定させる・照合するの段階ごとに、その段階で済んだ大きさを渡す。
    /// </summary>
    private (MoveResult? Failure, string Id) CopyVerifyCommit(string operation, IReadOnlyList<PlannedMove> moves,
        IProgress<CopyProgress>? progress, CancellationToken cancellationToken, Func<string?>? beforeCommit = null)
    {
        long total;
        try
        {
            total = moves.Sum(m => SizeOf(m.From));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (new MoveResult($"元のファイルを読めません: {ex.Message}"), "");
        }
        if (_environment.FreeSpace(moves[0].To) is { } free && free < total + (16L << 20))
            return (new MoveResult($"移動先のドライブの空き容量が足りません（必要 {FormatBytes(total)}、空き {FormatBytes(free)}）"), "");

        var id = Guid.NewGuid().ToString("D");
        journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "planned", moves));
        var partials = new List<string>();
        long copied = 0;
        _sourceHashes.Clear();
        try
        {
            foreach (var move in moves)
            {
                var partial = move.To + PartialSuffix;
                Directory.CreateDirectory(Path.GetDirectoryName(move.To)!);
                partials.Add(partial);
                if (Directory.Exists(move.From))
                    CopyDirectory(move.From, partial, ref copied, total, progress, cancellationToken);
                else
                    CopyFile(move.From, partial, ref copied, total, progress, cancellationToken);
            }
            // v1.14.1: ディスクへの書き込みの確定は 1 件ごとではなく、全部写してからまとめて行う（小さいファイルが多いと 1 件ごとの待ちが積み重なる）。
            // 確定してから照合し、照合が済んでから先の名前にする（途中で止まっても一時の名前のまま）
            FlushCopies(total, progress, cancellationToken);
            long verified = 0;
            foreach (var move in moves)
            {
                if (Verify(move.From, move.To + PartialSuffix, ref verified, total, progress, cancellationToken) is { } mismatch)
                {
                    var message = $"コピーの照合に失敗しました（{mismatch}）。元はそのまま残しました";
                    var cleanup = RemovePartials(partials);
                    journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "failed", moves, message + cleanup));
                    return (new MoveResult(message + cleanup), id);
                }
            }
        }
        catch (OperationCanceledException)
        {
            var cleanup = RemovePartials(partials);
            journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "cancelled", moves, "取り消しました" + cleanup));
            return (new MoveResult("取り消しました。元はそのまま残しました" + cleanup), id);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var cleanup = RemovePartials(partials);
            var message = $"コピーできませんでした: {ex.Message}。元はそのまま残しました" + cleanup;
            journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "failed", moves, message));
            return (new MoveResult(message), id);
        }
        journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "copied", moves));

        if (beforeCommit?.Invoke() is { } blocked)
        {
            var cleanup = RemovePartials(partials);
            var message = $"先にある古い方を退けられませんでした（{blocked}）。先は前のまま残しました" + cleanup;
            journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "failed", moves, message));
            return (new MoveResult(message), id);
        }

        // 照合が済んだので確定する: 一時の名前を先の名前にする（同じボリュームの付け替え）。元を消すかは呼び出し側が決める
        foreach (var move in moves)
        {
            try
            {
                if (Exists(move.To))
                    throw new IOException($"移動先に「{Path.GetFileName(move.To)}」が作られていました（上書きしません）");
                var partial = move.To + PartialSuffix;
                if (Directory.Exists(partial))
                    Directory.Move(partial, move.To);
                else
                    File.Move(partial, move.To, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var message = $"コピーは照合できましたが、確定できませんでした: {ex.Message}。元はそのまま残しました（整理の画面の「中断した操作」で確かめてください）";
                journal.Append(new JournalEntry(id, DateTime.UtcNow, operation, "failed", moves, message));
                return (new MoveResult(message), id);
            }
        }
        return (null, id);
    }

    private void CopyDirectory(string from, string to, ref long copied, long total, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            CopyFile(file, Path.Combine(to, Path.GetRelativePath(from, file)), ref copied, total, progress, cancellationToken);
    }

    private void CopyFile(string from, string to, ref long copied, long total, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        using (var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan))
            using (var output = new FileStream(to, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                    copied += read;
                    progress?.Report(new CopyProgress(CopyPhase.Copy, copied, total));
                }
            }
            _sourceHashes[to] = hash.GetHashAndReset();
        }
        File.SetLastWriteTimeUtc(to, File.GetLastWriteTimeUtc(from));
        AfterFileCopied?.Invoke(to);
        cancellationToken.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// 写したファイルをディスクへ確定させる（書き込みをしないで開くので、更新日時は変わらない）。消えていたものは照合で見つける。
    /// 1 ファイル確定させるたびに、確定させた大きさを進み具合に渡す（2026-11-20。前は大きなコピーのあと止まって見えた）。
    /// </summary>
    private void FlushCopies(long total, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        long flushed = 0;
        progress?.Report(new CopyProgress(CopyPhase.Flush, 0, total));
        foreach (var path in _sourceHashes.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
                continue;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
            {
                stream.Flush(flushToDisk: true);
                flushed += stream.Length;
            }
            progress?.Report(new CopyProgress(CopyPhase.Flush, flushed, total));
        }
    }

    /// <summary>元とコピーのファイルの並び・サイズ・SHA-256 を比べる。違えば理由。読み直した大きさを verified に足して進み具合に渡す。</summary>
    private string? Verify(string from, string copy, ref long verified, long total, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        if (File.Exists(from))
            return CompareFile(from, copy, ref verified, total, progress, cancellationToken);
        var sources = Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(from, f)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        var copies = Directory.Exists(copy)
            ? Directory.EnumerateFiles(copy, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(copy, f)).Order(StringComparer.OrdinalIgnoreCase).ToList()
            : [];
        if (!sources.SequenceEqual(copies, StringComparer.OrdinalIgnoreCase))
            return "ファイルの数が違います";
        foreach (var relative in sources)
        {
            if (CompareFile(Path.Combine(from, relative), Path.Combine(copy, relative), ref verified, total, progress, cancellationToken) is { } error)
                return error;
        }
        return null;
    }

    private string? CompareFile(string from, string copy, ref long verified, long total, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        if (!File.Exists(copy))
            return $"「{Path.GetFileName(from)}」のコピーがありません";
        if (new FileInfo(from).Length != new FileInfo(copy).Length)
            return $"「{Path.GetFileName(from)}」のサイズが違います";
        cancellationToken.ThrowIfCancellationRequested();
        // 元はコピーしながら求めたハッシュを使う（なければ読む）
        var source = _sourceHashes.TryGetValue(copy, out var known) ? known : Hash(from);
        return source.AsSpan().SequenceEqual(HashCopy(copy, ref verified, total, progress, cancellationToken)) ? null : $"「{Path.GetFileName(from)}」の SHA-256 が違います";
    }

    /// <summary>コピーを読み直して SHA-256 を求める。1 MB ごとに読んだ大きさを進み具合に渡し、中止を確かめる（大きなファイルの途中でも止まれる）。</summary>
    private static byte[] HashCopy(string path, ref long verified, long total, IProgress<CopyProgress>? progress, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        var buffer = new byte[BufferSize];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, read);
            verified += read;
            progress?.Report(new CopyProgress(CopyPhase.Verify, verified, total));
        }
        return hash.GetHashAndReset();
    }

    public static byte[] Hash(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan);
        return SHA256.HashData(stream);
    }

    /// <summary>一時のコピーを消す。消せなかったものがあれば、その旨の文（なければ空）。</summary>
    private static string RemovePartials(IEnumerable<string> partials)
    {
        var failed = new List<string>();
        foreach (var partial in partials)
        {
            try
            {
                if (Directory.Exists(partial))
                    Directory.Delete(partial, recursive: true);
                else if (File.Exists(partial))
                    File.Delete(partial);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add(partial);
            }
        }
        return failed.Count == 0 ? "" : $"（途中のコピーを消せませんでした: {string.Join("、", failed)}）";
    }

    private static long SizeOf(string path) => Directory.Exists(path)
        ? Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
        : new FileInfo(path).Length;

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    public static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.0} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
        >= 1L << 10 => $"{bytes / 1024.0:0.0} KB",
        _ => $"{bytes} B",
    };
}
