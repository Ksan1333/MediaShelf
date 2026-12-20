using System.Globalization;
using System.Security.Cryptography;
using MediaShelf.Core.Catalog;

namespace MediaShelf.Organizing;

/// <summary>
/// 壊れたファイルの見張り（docs/design/features/integrity.md）。ファイルを最後まで読んで指紋（SHA-256）を取り、前に取ったものと比べる。ファイルは変えない。
/// 大きさか更新日時が変わっていれば持ち主の変更とみなして取り直し、どちらも同じなのに中身が違えば「壊れた疑い」にする。
/// </summary>
public static class FileWatcher
{
    /// <summary>前に調べてからこの日数がたったら、読み直す。</summary>
    public static readonly TimeSpan RecheckAfter = TimeSpan.FromDays(90);

    private const int BufferSize = 4 * 1024 * 1024;

    public static string StampOf(DateTime lastWriteUtc) => lastWriteUtc.Ticks.ToString(CultureInfo.InvariantCulture);

    /// <summary>今読むべきか。includeProblems は「調べる」を押したとき（問題のあるものは、直ったかを毎回確かめる）。</summary>
    public static bool IsDue(WatchedFile? before, long size, string stamp, DateTime nowUtc, bool includeProblems) =>
        before is null || before.Size != size || before.ModifiedAt != stamp || nowUtc - before.CheckedAtUtc >= RecheckAfter
        || (includeProblems && before.State != WatchState.Ok);

    /// <summary>
    /// 1 つのファイルを調べる。null は今は決められないもの（消えた・使用中・読んでいる間に変わった）で、次のときに読む。
    /// </summary>
    /// <param name="before">前に見張りで読んだ結果。</param>
    /// <param name="knownFull">見張りでは読んでいないが、重複を探したときに取った全体の指紋（大きさと更新日時が今と同じもの）。</param>
    /// <param name="openProblem">開けるかを試す。開けない理由を返す（null は開けた）。初めて読んだものと、前に開けなかったものだけに使う。</param>
    public static WatchedFile? Check(string path, WatchedFile? before, string? knownFull, Func<string, string?> openProblem, DateTime nowUtc,
        IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            return null;
        var (size, stamp) = (file.Length, StampOf(file.LastWriteTimeUtc));
        var same = before is not null && before.Size == size && before.ModifiedAt == stamp ? before : null;
        var expected = same is not null ? same.Full : knownFull;
        string hash;
        try
        {
            hash = HashOf(path, progress, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // ほかのアプリが使っている・消えたものは、壊れているのではない。権限がないものも中身は分からない
            if (ex is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException || (ex.HResult & 0xFFFF) is 32 or 33 || !File.Exists(path))
                return null;
            return new WatchedFile(path, size, stamp, expected, WatchState.Unreadable, nowUtc, same?.OkAtUtc, ex.Message);
        }
        file.Refresh();
        if (!file.Exists || file.Length != size || StampOf(file.LastWriteTimeUtc) != stamp)
            return null;
        if (expected is not null && expected != hash)
            return new WatchedFile(path, size, stamp, expected, WatchState.Broken, nowUtc, same?.OkAtUtc);
        if (same is { State: WatchState.Ok })
            return same with { Path = path, CheckedAtUtc = nowUtc, OkAtUtc = nowUtc, Detail = null, CopyPath = null };
        cancellationToken.ThrowIfCancellationRequested();
        // 中身は前と同じでも、もともと開けないものは「読めない」のまま
        return openProblem(path) is { } problem
            ? new WatchedFile(path, size, stamp, hash, WatchState.Unreadable, nowUtc, same?.OkAtUtc, problem)
            : new WatchedFile(path, size, stamp, hash, WatchState.Ok, nowUtc, nowUtc);
    }

    /// <summary>全体の SHA-256（小文字の 16 進。DuplicateFinder の全体の指紋と同じ値）。</summary>
    public static string HashOf(string path, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[(int)Math.Clamp(stream.Length, 4096, BufferSize)];
        long read = 0;
        int count;
        while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Core.Jobs.JobPause.Checkpoint();
            hash.AppendData(buffer, 0, count);
            progress?.Report(read += count);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
