using System.IO;
using MediaShelf.Data;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Services;

/// <summary>掃除できるもの（設定 › データ › データの掃除）。大きさはバイト。</summary>
public sealed record CleanupReport(int Thumbnails, long ThumbnailBytes, MissingRecords Missing, DatabaseSize Database)
{
    /// <summary>見つからない作品の記録のうち、消す数。</summary>
    public int Records(bool includeMarked) => includeMarked ? Missing.Total : Missing.Total - Missing.Marked;

    /// <summary>
    /// 見つからない作品の記録を消して詰めたときに減る大きさの見積もり。1 件ずつの大きさは数えず、DB の使っている分を件数で割る
    /// （持ち主の DB の写しでは、見積もり 1.06GB・実際 1.11GB）。
    /// </summary>
    public long EstimateRecordBytes(bool includeMarked) =>
        Missing.Works == 0 ? 0 : (long)(Database.Used * (Records(includeMarked) / (double)Missing.Works));
}

/// <summary>掃除で消すもの。MarkedRecords は、手で付けた情報のある記録も消すか（MissingRecords のときだけ）。</summary>
public sealed record CleanupChoice(bool Thumbnails, bool MissingRecords, bool MarkedRecords, bool Compact);

public enum CleanupStage { Thumbnails, Records, Compact }

/// <summary>掃除の進み具合。Total が 0 なら、どこまで進んだか分からない。</summary>
public sealed record CleanupProgress(CleanupStage Stage, int Done = 0, int Total = 0);

/// <summary>
/// 掃除の結果: 消したサムネイルと記録の数、ディスクに戻った大きさ。途中で中止した・できなかったときも、それまでにした分が入る。
/// </summary>
public sealed record CleanupResult(int Thumbnails = 0, int Records = 0, long FreedBytes = 0, bool Cancelled = false, string? Error = null);

// データの掃除（2026-12-15）: 今の作品に使っていないサムネイル・見つからない作品の記録・DB の中の空き。
// 作品のファイルには触らない。自動では行わず、設定の画面で調べて、選んだものだけを消す。
public sealed partial class LibraryService
{
    /// <summary>掃除できるものを調べる（何も変えない）。keep は、まだ「元に戻す」で戻せる作品（数えない・消さない）。</summary>
    public CleanupReport MeasureCleanup(ThumbnailService? thumbnails, IReadOnlyCollection<string> keep, CancellationToken cancellationToken = default)
    {
        var (count, bytes) = thumbnails?.MeasureUnused(store.ReadThumbnailSources(), cancellationToken) ?? (0, 0L);
        cancellationToken.ThrowIfCancellationRequested();
        return new CleanupReport(count, bytes, store.CountMissingWorks(keep), store.GetDatabaseSize());
    }

    /// <summary>
    /// 選んだものを消す（裏のスレッドで呼ぶ）。走査・ファイルの操作の書き込みとは重ねない。
    /// 中止すると、サムネイルは消した分だけ消え、記録は 1 件も消えず、DB は詰める前のまま残る。
    /// </summary>
    public CleanupResult Clean(CleanupChoice choice, ThumbnailService? thumbnails, IReadOnlyCollection<string> keep,
        IProgress<CleanupProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var result = new CleanupResult();
        try
        {
            if (choice.Thumbnails && thumbnails is not null)
            {
                progress?.Report(new CleanupProgress(CleanupStage.Thumbnails));
                var (files, bytes) = thumbnails.RemoveUnused(store.ReadThumbnailSources(), Relay(CleanupStage.Thumbnails), cancellationToken);
                result = result with { Thumbnails = files, FreedBytes = bytes };
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (!choice.MissingRecords && !choice.Compact)
                return result;
            lock (_fileChangeGate)
            {
                var before = store.GetDatabaseSize().Total;
                if (choice.MissingRecords)
                {
                    progress?.Report(new CleanupProgress(CleanupStage.Records));
                    try
                    {
                        result = result with { Records = store.RemoveMissingWorks(choice.MarkedRecords, keep, Relay(CleanupStage.Records), cancellationToken) };
                    }
                    finally
                    {
                        Interlocked.Increment(ref _fileChanges); // 読んでいる途中の走査は、消す前の記録をもとに書かないよう読み直す
                    }
                }
                if (choice.Compact)
                {
                    progress?.Report(new CleanupProgress(CleanupStage.Compact));
                    store.CompactDatabase(cancellationToken);
                    result = result with { FreedBytes = result.FreedBytes + Math.Max(0, before - store.GetDatabaseSize().Total) };
                }
            }
            return result;
        }
        catch (OperationCanceledException)
        {
            return result with { Cancelled = true };
        }
        catch (SqliteException ex)
        {
            LogDatabaseFailure("データの掃除", ex);
            return result with { Error = IsDatabaseBusy(ex) ? "データベースがほかの処理で使われています。少し待ってからもう一度試してください" : ex.Message };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return result with { Error = ex.Message };
        }

        IProgress<(int Done, int Total)>? Relay(CleanupStage stage) => progress is null ? null : new StageProgress(progress, stage);
    }

    private sealed class StageProgress(IProgress<CleanupProgress> inner, CleanupStage stage) : IProgress<(int Done, int Total)>
    {
        public void Report((int Done, int Total) value) => inner.Report(new CleanupProgress(stage, value.Done, value.Total));
    }
}
