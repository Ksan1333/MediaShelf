using MediaShelf.App.Collect;
using MediaShelf.App.Services;

namespace MediaShelf.App.ViewModels;

/// <summary>
/// 重複のごみ箱で移したのに DB に残ったファイルを、あとでライブラリから外す（2026-11-22）。
/// 2026-11-21 22:17〜22:46 に AI のタグ付けと同時に重複をごみ箱へ移したとき、DB がずっと使用中で、移した 155 件がライブラリに残った
/// （前は再走査で「見つからない」になるだけで、ファイルだけの作品は一覧に残っていた）。
/// 移す前に覚えておき（LibraryService の pending-recycle.json）、DB から外せなかった分は 2 分ごとに試し直す。起動のときにも試す。
/// この版より前に残った分は、操作の記録から一度だけ探す（設定の RecycleJournalChecked）。
/// </summary>
public partial class ShellViewModel
{
    /// <summary>操作の記録から、前の版で DB に残った分を一度探したか（設定に覚える）。</summary>
    private bool _recycleJournalChecked;

    private bool _isReconcilingRecycles;

    private CancellationTokenSource? _recycleRetry;

    /// <summary>試し直した回数（外せたら 0 に戻す）。</summary>
    private int _recycleRetries;

    /// <summary>1 回の起動で試し直す回数の上限（2 分ごとに 1 時間。あとは次の起動で試す）。</summary>
    private const int MaxRecycleRetries = 30;

    /// <summary>DB が使用中で外せなかったとき、もう一度試すまでの間（テストでは短くする）。</summary>
    public TimeSpan RecycleRetryDelay { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>外せなかった分を、あとで試すのを待っているか。</summary>
    public bool IsRecycleRetryScheduled => _recycleRetry is not null;

    /// <summary>
    /// ごみ箱へ移したのに DB に残っているファイルを、ライブラリから外す（起動のときと、外せなかった分を試し直すとき）。
    /// 重複をごみ箱へ移している間は、移し終えてから試す。外せたら作品の一覧からも除き、状態の欄に件数を出す。
    /// </summary>
    public async Task ReconcileRecycledDuplicatesAsync()
    {
        if (_isReconcilingRecycles)
            return;
        if (_duplicateRecycleBatches > 0)
        {
            ScheduleRecycleRetry(); // 移している分の DB の更新とぶつけない（終わると RecycleDuplicatesAsync がまた試す）
            return;
        }
        _isReconcilingRecycles = true;
        var fromJournal = !_recycleJournalChecked && !IsDetachedWindow; // 記録から探すのはメインの窓だけ（設定に覚えるので）
        RecycleReconcileResult result;
        try
        {
            result = await Task.Run(() => _library.ReconcileRecycledDuplicates(fromJournal));
        }
        catch (Exception ex)
        {
            // 裏の片付けなので、何があっても起動・画面は止めない（記録を読めないなど。次の起動でまた試す）
            CrashLog.Write($"重複のごみ箱で移した分をあとでライブラリから外せなかった: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        finally
        {
            _isReconcilingRecycles = false;
        }
        if (result.DatabaseError is null)
        {
            _recycleRetries = 0;
            CancelRecycleRetry(); // 外せたので、待っている試し直しは要らない
            if (fromJournal)
            {
                _recycleJournalChecked = true;
                SaveSettings();
            }
        }
        else
            ScheduleRecycleRetry();
        if (result.Removed == 0)
            return;
        StatusText = $"前にごみ箱へ移した {result.Removed:N0} 件を、ライブラリからも外しました（DB が使用中で外せていなかった分）";
        await MergeWorksAsync(result.RemovedWorkIds);
    }

    /// <summary>RecycleRetryDelay のあとで試し直す（もう待っていれば何もしない。上限を超えたら次の起動まで待つ）。</summary>
    private void ScheduleRecycleRetry()
    {
        if (_recycleRetry is not null)
            return;
        if (++_recycleRetries > MaxRecycleRetries)
        {
            CrashLog.Write($"重複のごみ箱で移した分をライブラリから外すのを {MaxRecycleRetries} 回試しても DB に書けなかった（次の起動でまた試す）");
            return;
        }
        var cancel = _recycleRetry = new CancellationTokenSource();
        _ = RetryLaterAsync();

        async Task RetryLaterAsync()
        {
            try
            {
                await Task.Delay(RecycleRetryDelay, cancel.Token);
            }
            catch (OperationCanceledException)
            {
                return; // RetryRecyclesNow が先に試した
            }
            finally
            {
                if (ReferenceEquals(_recycleRetry, cancel))
                    _recycleRetry = null;
                cancel.Dispose();
            }
            await ReconcileRecycledDuplicatesAsync();
        }
    }

    /// <summary>重複をごみ箱へ移し終えたあと: DB に書けたなら、前に外せなかった分も待たずに今試す。外せなかったら試し直しを待つ。</summary>
    private void AfterRecycleBatch(DuplicateRecycleResult result)
    {
        if (result.DatabaseError is not null)
        {
            ScheduleRecycleRetry();
            return;
        }
        if (_recycleRetry is null || _duplicateRecycleBatches > 0)
            return;
        CancelRecycleRetry();
        _ = ReconcileRecycledDuplicatesAsync();
    }

    private void CancelRecycleRetry()
    {
        if (_recycleRetry is not { } waiting)
            return;
        _recycleRetry = null;
        try
        {
            waiting.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 待ち終えたところ（そちらの試しは、ほかの試しと重ならない: _isReconcilingRecycles）
        }
    }
}
