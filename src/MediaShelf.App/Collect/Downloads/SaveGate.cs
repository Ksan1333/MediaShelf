namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 動画を開いている間、保存の書き込みを待たせる。作品と保存先が同じ外付けの HDD にあると、書き込みの合間に読むことになり、
/// 最初のコマが出るまで 10 秒以上かかることがある（2026-12-17 に測った。空いていれば 1 秒ほど）。
/// </summary>
public static class SaveGate
{
    private static readonly Lock Gate = new();
    private static TaskCompletionSource? _opened;
    private static Timer? _limit;

    /// <summary>止めた・通した（どのスレッドからも来る）。</summary>
    public static event Action? Changed;

    public static bool IsHeld
    {
        get
        {
            lock (Gate)
                return _opened is not null;
        }
    }

    /// <summary>書き込みを待たせる。<see cref="Release"/> を呼ばなくても、atMost が過ぎれば通す。</summary>
    public static void Hold(TimeSpan atMost)
    {
        bool began;
        lock (Gate)
        {
            began = _opened is null;
            _opened ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _limit ??= new Timer(_ => Release());
            _limit.Change(atMost, Timeout.InfiniteTimeSpan);
        }
        if (began)
            Changed?.Invoke();
    }

    public static void Release()
    {
        TaskCompletionSource opened;
        lock (Gate)
        {
            if (_opened is null)
                return;
            (opened, _opened) = (_opened, null);
            _limit?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        opened.SetResult();
        Changed?.Invoke();
    }

    /// <summary>通れるまで待つ。</summary>
    public static Task WaitAsync(CancellationToken ct)
    {
        lock (Gate)
            return _opened is { } opened ? opened.Task.WaitAsync(ct) : Task.CompletedTask;
    }
}
