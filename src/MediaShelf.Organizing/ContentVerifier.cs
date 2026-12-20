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
        var (outcome, detail) = CompareBytes(source, target, progress, cancellationToken);
        return Stamp(source) == sourceBefore && Stamp(target) == targetBefore ? (outcome, detail) : (VerifyOutcome.Changed, null);
    }

    /// <summary>
    /// 更新日時を問わずに中身だけを読み比べる（v1.12.0: 重複ファイルをごみ箱へ移す直前に、残す方と同じか確かめる）。
    /// 大きさが違えば読まずに Different。読み比べている間に変わったかは見ないので、呼ぶ側で判断する。
    /// </summary>
    public static (VerifyOutcome Outcome, string? Detail) CompareBytes(string source, string target, IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        FileStream sourceStream, targetStream;
        try
        {
            sourceStream = Open(source);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (VerifyOutcome.SourceUnreadable, ex.Message);
        }
        using (sourceStream)
        {
            try
            {
                targetStream = Open(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (VerifyOutcome.TargetUnreadable, ex.Message);
            }
            using (targetStream)
            {
                if (sourceStream.Length != targetStream.Length)
                    return (VerifyOutcome.Different, null);
                var sourceBuffer = new byte[BufferSize];
                var targetBuffer = new byte[BufferSize];
                long done = 0;
                while (true)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Core.Jobs.JobPause.Checkpoint();
                    // 別のドライブなら同時に読む方が速い（順に読むと、それぞれの速さの半分しか出ない）
                    var targetRead = Task.Run(() => Read(targetStream, targetBuffer));
                    var (sourceCount, sourceError) = Read(sourceStream, sourceBuffer);
                    var (targetCount, targetError) = targetRead.GetAwaiter().GetResult();
                    if (sourceError is not null)
                        return (VerifyOutcome.SourceUnreadable, sourceError.Message);
                    if (targetError is not null)
                        return (VerifyOutcome.TargetUnreadable, targetError.Message);
                    if (sourceCount != targetCount || !sourceBuffer.AsSpan(0, sourceCount).SequenceEqual(targetBuffer.AsSpan(0, targetCount)))
                        return (VerifyOutcome.Different, null);
                    if (sourceCount == 0)
                        return (VerifyOutcome.Same, null);
                    done += sourceCount;
                    progress?.Report(done);
                }
            }
        }
    }

    /// <summary>
    /// 先頭・中ほど・末尾を sampleBytes ずつ読み比べる（2026-11-20 完全バックアップの改善の段階③の規則 5: 大きさ・日時・拡張子だけが同じ置き場のファイルを、
    /// 移してよいか確かめる）。大きさが違えば false。sampleBytes の 3 倍以下なら全部を読み比べる。どちらかを読めなければ false。
    /// </summary>
    public static bool SamplesEqual(string source, string target, int sampleBytes)
    {
        try
        {
            using var a = Open(source);
            using var b = Open(target);
            var length = a.Length;
            if (length != b.Length)
                return false;
            if (length <= 3L * sampleBytes)
                return SameRange(a, b, 0, (int)length);
            return SameRange(a, b, 0, sampleBytes)
                && SameRange(a, b, length / 2 - sampleBytes / 2, sampleBytes)
                && SameRange(a, b, length - sampleBytes, sampleBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool SameRange(FileStream a, FileStream b, long offset, int count)
    {
        var x = new byte[count];
        var y = new byte[count];
        a.Position = offset;
        b.Position = offset;
        return a.ReadAtLeast(x, count, throwOnEndOfStream: false) == count && b.ReadAtLeast(y, count, throwOnEndOfStream: false) == count && x.AsSpan().SequenceEqual(y);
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
