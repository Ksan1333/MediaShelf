using System.Security.Cryptography;

namespace MediaShelf.Organizing;

/// <summary>重複を探す対象の 1 ファイル。Key は呼ぶ側の識別子（DB のファイルの ID）、Stamp は更新日時の文字列（覚えた結果が今も使えるかを見る）。</summary>
public sealed record DuplicateCandidate(string Key, string FullPath, long Size, string Stamp);

/// <summary>覚えておく読んだ結果。Quick は大きさ＋先頭と末尾、Full は全体のハッシュ（まだ読んでいなければ null）。</summary>
public sealed record ContentHash(string Key, long Size, string Stamp, string? Quick, string? Full);

/// <summary>中身がまったく同じファイルの組（2 件以上）。</summary>
public sealed record DuplicateGroup(string Hash, long Size, IReadOnlyList<DuplicateCandidate> Files)
{
    /// <summary>1 件だけ残したときに空く大きさ。</summary>
    public long ReclaimableBytes => Size * (Files.Count - 1);
}

/// <summary>探した結果。Unreadable は読めなかったファイル、Cancelled は途中でやめた（それまでに読んだ分は覚えてある）。</summary>
public sealed record DuplicateSearchResult(IReadOnlyList<DuplicateGroup> Groups, int Candidates, IReadOnlyList<string> Unreadable, bool Cancelled);

/// <summary>進み具合。Step は手順の番号（1 ファイルを数える・2 先頭と末尾を読む・3 全体を読む）。Total が 0 の間は割合が分からない。</summary>
public sealed record DuplicateProgress(string Phase, int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes, string Current, int Step = 0, double? File = null)
{
    public const int Steps = 3;
}

/// <summary>
/// 中身がまったく同じファイルを探す（v1.12.0。2026-11-10 ユーザー希望「MediaShelf に重複ファイルがないか探して一覧に出す機能が欲しい」）。ファイルは読むだけで変えない。
/// 大きさ → 大きさ＋先頭と末尾 64 KB → 全体の SHA-256 の順に絞るので、大きさが同じものだけを読む。読んだ結果は onHashed で返し、
/// 次からは大きさと更新日時が同じなら読み直さない（止めても続きから）。
/// </summary>
public static class DuplicateFinder
{
    /// <summary>先頭と末尾で読む大きさ。これの 2 倍までのファイルは先頭と末尾で全体を読んだことになる。</summary>
    public const int EdgeBytes = 64 * 1024;

    private const int BufferSize = 1024 * 1024;

    /// <param name="turn">1 ファイルを読む前に順番を待つもの（パスと、読む処理を受け取る。裏の作業の列）。なければすぐ読む。</param>
    public static DuplicateSearchResult Find(IReadOnlyList<DuplicateCandidate> candidates, IReadOnlyDictionary<string, ContentHash> known,
        Action<ContentHash>? onHashed = null, IProgress<DuplicateProgress>? progress = null, CancellationToken cancellationToken = default,
        Action<string, Action>? turn = null)
    {
        turn ??= static (_, read) => read();
        var unreadable = new List<string>();
        var hashes = new Dictionary<string, ContentHash>();
        foreach (var candidate in candidates)
        {
            if (known.TryGetValue(candidate.Key, out var hash) && hash.Size == candidate.Size && hash.Stamp == candidate.Stamp)
                hashes[candidate.Key] = hash;
        }

        void Remember(ContentHash hash)
        {
            hashes[hash.Key] = hash;
            onHashed?.Invoke(hash);
        }

        // ① 大きさが同じもの（0 バイトは中身がないので除く）
        var sameSize = candidates.Where(c => c.Size > 0).GroupBy(c => c.Size).Where(g => g.Count() > 1).ToList();

        // ② 先頭と末尾
        var needQuick = sameSize.SelectMany(g => g).Where(c => hashes.GetValueOrDefault(c.Key)?.Quick is null).ToList();
        var quickTotal = needQuick.Sum(c => Math.Min(c.Size, 2L * EdgeBytes));
        int done = 0;
        long doneBytes = 0;
        try
        {
            foreach (var candidate in needQuick)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new DuplicateProgress("先頭と末尾を読む", done, needQuick.Count, doneBytes, quickTotal, candidate.FullPath, 2));
                string? quick = null;
                turn(candidate.FullPath, () => quick = TryQuickHash(candidate));
                if (quick is not null)
                {
                    // 小さいファイルは全体を読んだので、全体のハッシュも決まる（見張りが先に取ったものがあれば、それを使う）
                    Remember(new ContentHash(candidate.Key, candidate.Size, candidate.Stamp, quick, hashes.GetValueOrDefault(candidate.Key)?.Full ?? (candidate.Size <= 2L * EdgeBytes ? quick : null)));
                }
                else
                    unreadable.Add(candidate.FullPath);
                done++;
                doneBytes += Math.Min(candidate.Size, 2L * EdgeBytes);
            }

            // ③ 先頭と末尾まで同じものの全体
            var sameQuick = sameSize.SelectMany(g => g)
                .Where(c => hashes.GetValueOrDefault(c.Key)?.Quick is not null)
                .GroupBy(c => (c.Size, hashes[c.Key].Quick))
                .Where(g => g.Count() > 1)
                .SelectMany(g => g)
                .ToList();
            var needFull = sameQuick.Where(c => hashes[c.Key].Full is null).ToList();
            var fullTotal = needFull.Sum(c => c.Size);
            done = 0;
            doneBytes = 0;
            foreach (var candidate in needFull)
            {
                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new DuplicateProgress("全体を読む", done, needFull.Count, doneBytes, fullTotal, candidate.FullPath, 3, 0));
                var before = doneBytes;
                string? full = null;
                turn(candidate.FullPath, () => full = TryFullHash(candidate,
                    read => progress?.Report(new DuplicateProgress("全体を読む", done, needFull.Count, before + read, fullTotal, candidate.FullPath, 3,
                        candidate.Size > 0 ? 100.0 * Math.Min(read, candidate.Size) / candidate.Size : 100)), cancellationToken));
                if (full is not null)
                    Remember(hashes[candidate.Key] with { Full = full });
                else
                    unreadable.Add(candidate.FullPath);
                done++;
                doneBytes += candidate.Size;
            }

            var groups = sameQuick
                .Where(c => hashes[c.Key].Full is not null)
                .GroupBy(c => (c.Size, hashes[c.Key].Full))
                .Where(g => g.Count() > 1)
                .Select(g => new DuplicateGroup(g.Key.Full!, g.Key.Size, g.OrderBy(c => c.FullPath, StringComparer.OrdinalIgnoreCase).ToList()))
                .OrderByDescending(g => g.ReclaimableBytes)
                .ThenBy(g => g.Files[0].FullPath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return new DuplicateSearchResult(groups, candidates.Count, unreadable, false);
        }
        catch (OperationCanceledException)
        {
            return new DuplicateSearchResult([], candidates.Count, unreadable, true);
        }
    }

    /// <summary>大きさ＋先頭 64 KB＋末尾 64 KB のハッシュ（2 倍以下のファイルは全体）。読めなければ null。</summary>
    private static string? TryQuickHash(DuplicateCandidate candidate)
    {
        try
        {
            using var stream = Open(candidate.FullPath);
            if (stream.Length != candidate.Size)
                return null; // 走査のあとで変わった（次の走査で直る）
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (stream.Length <= 2L * EdgeBytes)
            {
                // 全体の SHA-256 と同じ値にする（小さいファイルは全体のハッシュとしても使う）
                var all = new byte[stream.Length];
                stream.ReadExactly(all);
                hash.AppendData(all);
                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            var buffer = new byte[EdgeBytes];
            hash.AppendData(BitConverter.GetBytes(stream.Length));
            stream.ReadExactly(buffer);
            hash.AppendData(buffer);
            stream.Position = stream.Length - EdgeBytes;
            stream.ReadExactly(buffer);
            hash.AppendData(buffer);
            return "q" + Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>全体の SHA-256。読めなければ null。中止すると OperationCanceledException。</summary>
    private static string? TryFullHash(DuplicateCandidate candidate, Action<long> reading, CancellationToken cancellationToken)
    {
        try
        {
            using var stream = Open(candidate.FullPath);
            if (stream.Length != candidate.Size)
                return null;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[BufferSize];
            long read = 0;
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Core.Jobs.JobPause.Checkpoint();
                hash.AppendData(buffer, 0, count);
                read += count;
                reading(read);
            }
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
}
