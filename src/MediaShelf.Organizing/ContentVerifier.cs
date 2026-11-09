using System.IO;

namespace MediaShelf.Organizing;

/// <summary>1 つのファイルを読み比べた結果。</summary>
public enum VerifyOutcome
{
    /// <summary>中身が同じ。</summary>
    Same,

    /// <summary>大きさも更新日時も同じなのに、中身が違う。</summary>
    Different,

    /// <summary>バックアップ元を読めない。</summary>
    SourceUnreadable,

    /// <summary>バックアップ先を読めない。</summary>
    TargetUnreadable,

    /// <summary>比べている間に変わった・消えた（壊れたのではないので問題にしない）。</summary>
    Changed,
}

/// <summary>
/// 大きさと更新日時では気づけない破損を見つけるために、両方のファイルを最後まで読み比べる（2026-11-10 ユーザー希望「壊れたファイルに気づかないは直してください」）。
/// ファイルは変えない。どちらが正しいかは分からないので、直さずに結果だけを返す。
/// </summary>
public static class ContentVerifier
{
    private const int BufferSize = 4 * 1024 * 1024;

    /// <summary>読み比べる。progress には比べ終えた大きさを渡す。中止すると OperationCanceledException。</summary>
    public static (VerifyOutcome Outcome, string? Detail) Compare(string source, string target, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var (sourceBefore, targetBefore) = (Stamp(source), Stamp(target));
        if (sourceBefore is null || targetBefore is null || !BackupSync.LooksSame(sourceBefore.Value, targetBefore.Value))
            return (VerifyOutcome.Changed, null);

        // 読めなかった・違ったときも、その間にファイルが変わったのなら壊れたとは言わない
        (VerifyOutcome, string?) Settle(VerifyOutcome outcome, string? detail) =>
            Stamp(source) == sourceBefore && Stamp(target) == targetBefore ? (outcome, detail) : (VerifyOutcome.Changed, null);

        FileStream sourceStream, targetStream;
        try
        {
            sourceStream = Open(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Settle(VerifyOutcome.SourceUnreadable, ex.Message);
        }
        using (sourceStream)
        {
            try
            {
                targetStream = Open(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Settle(VerifyOutcome.TargetUnreadable, ex.Message);
            }
            using (targetStream)
            {
                var sourceBuffer = new byte[BufferSize];
                var targetBuffer = new byte[BufferSize];
                long done = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 別のドライブなので同時に読む（順に読むと、それぞれの速さの半分しか出ない）
                    var targetRead = Task.Run(() => Read(targetStream, targetBuffer));
                    var (sourceCount, sourceError) = Read(sourceStream, sourceBuffer);
                    var (targetCount, targetError) = targetRead.GetAwaiter().GetResult();
                    if (sourceError is not null)
                        return Settle(VerifyOutcome.SourceUnreadable, sourceError.Message);
                    if (targetError is not null)
                        return Settle(VerifyOutcome.TargetUnreadable, targetError.Message);
                    if (sourceCount != targetCount || !sourceBuffer.AsSpan(0, sourceCount).SequenceEqual(targetBuffer.AsSpan(0, targetCount)))
                        return Settle(VerifyOutcome.Different, null);
                    if (sourceCount == 0)
                        return Settle(VerifyOutcome.Same, null);
                    done += sourceCount;
                    progress?.Report(done);
                }
            }
        }
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);

    private static (int Count, Exception? Error) Read(FileStream stream, byte[] buffer)
    {
        try
        {
            return (stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, ex);
        }
    }

    /// <summary>今の大きさと更新日時。なければ null。</summary>
    private static (long Length, DateTime WrittenUtc)? Stamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
