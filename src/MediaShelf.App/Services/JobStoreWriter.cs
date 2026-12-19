using System.Data.Common;
using MediaShelf.Core.Jobs;

namespace MediaShelf.App.Services;

/// <summary>裏の作業の列を DB に残す。書くのは裏で 1 つずつ（画面が DB を待たない。走査中などで書けなければ、その回は残さない）。</summary>
/// <param name="store">使うときに読む（画面を作った時点では、ライブラリに触らない）。</param>
public sealed class JobStoreWriter(Func<IJobStore> store) : IJobStore
{
    private readonly Lock _gate = new();
    private Task _last = Task.CompletedTask;

    public IReadOnlyList<JobRecord> Load()
    {
        Wait(TimeSpan.FromSeconds(30));
        try
        {
            return store().Load();
        }
        catch (DbException)
        {
            return [];
        }
    }

    public void Save(JobRecord job) => Later(() => store().Save(job));

    public void Delete(string id) => Later(() => store().Delete(id));

    /// <summary>閉じる前に、書き終わるのを待つ。</summary>
    public bool Wait(TimeSpan longest)
    {
        Task last;
        lock (_gate)
            last = _last;
        return last.Wait(longest);
    }

    private void Later(Action write)
    {
        lock (_gate)
            _last = _last.ContinueWith(_ =>
            {
                try
                {
                    write();
                }
                catch (DbException)
                {
                    // 残せなくても、作業は続ける（閉じると続きからにならないだけ）
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }
}
