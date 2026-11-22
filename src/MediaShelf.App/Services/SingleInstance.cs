namespace MediaShelf.App.Services;

/// <summary>起動したときに、ほかの MediaShelf が動いていたか（<see cref="SingleInstance.Claim"/>）。</summary>
public enum SingleInstanceResult
{
    /// <summary>ほかに動いていない。この MediaShelf が動く。</summary>
    Owner,

    /// <summary>動いている MediaShelf に渡した（この MediaShelf は画面を出さずに終わる）。</summary>
    Passed,

    /// <summary>動いている MediaShelf が受け取らなかった（この MediaShelf は知らせて終わる）。</summary>
    NoAnswer,
}

/// <summary>
/// MediaShelf を 1 つだけ動かす（2026-11-22 ユーザー希望「2 回目に起動したときは、新しく開かずに 1 つ目の窓を前に出す」）。
/// 前は 2 つ目もそのまま開き、同じライブラリを 2 つの MediaShelf で使っていた（DB の版上げの間にもう一度起動すると、上げ終わったあと 2 つ開いた）。
/// 利用者ごとの名前付きミューテックスを、動いている間ずっと持つ。持てなければ、動いている MediaShelf に名前付きパイプ（<see cref="OpenFileChannel"/>）で
/// 「前に出て」（<see cref="OpenFileChannel.ActivateMessage"/>。ファイルを渡されたときはそのパス）を送る。動いている MediaShelf は起動の最初から受け取る
/// （データを写す・DB を更新している間も）。閉じる途中で受け取れないときは、ミューテックスが空くか受け取るまで少し待つ。
/// ミューテックスはスレッドのものなので、Claim と Dispose は同じスレッドで呼ぶ。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    /// <summary>ミューテックスの名前（利用者ごと）。テストでは別の名前を使う。</summary>
    public static string DefaultMutexName => @"Local\MediaShelf.Instance." + Environment.UserName;

    /// <summary>動いている MediaShelf が受け取るまで待つ長さの既定。</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(10);

    private Mutex? _mutex;

    private SingleInstance(Mutex? mutex, SingleInstanceResult result)
    {
        _mutex = mutex;
        Result = result;
    }

    public SingleInstanceResult Result { get; }

    /// <summary>
    /// この MediaShelf だけが動くようにする。ほかの MediaShelf が動いていれば message を渡す（受け取ったら Passed、wait まで受け取らなければ NoAnswer）。
    /// </summary>
    public static SingleInstance Claim(string message, TimeSpan? wait = null, string? mutexName = null, string? pipeName = null, int sendTimeoutMs = 1500)
    {
        var mutex = new Mutex(false, mutexName ?? DefaultMutexName);
        var deadline = Environment.TickCount64 + (long)(wait ?? DefaultWait).TotalMilliseconds;
        var result = SingleInstanceResult.NoAnswer;
        while (true)
        {
            if (TryTake(mutex))
                return new SingleInstance(mutex, SingleInstanceResult.Owner);
            if (OpenFileChannel.TrySend(message, sendTimeoutMs, pipeName))
            {
                result = SingleInstanceResult.Passed;
                break;
            }
            // 動いている MediaShelf が閉じる途中（待ち受けをやめた）・起動したばかり（まだ待ち受けていない）
            if (Environment.TickCount64 >= deadline)
                break;
            Thread.Sleep(200);
        }
        mutex.Dispose();
        return new SingleInstance(null, result);
    }

    private static bool TryTake(Mutex mutex)
    {
        try
        {
            return mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            return true; // 前の MediaShelf が落ちた（ミューテックスはこちらが取った）
        }
    }

    public void Dispose()
    {
        if (_mutex is null)
            return;
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 取ったのと別のスレッド。閉じれば、ほかのプロセスからは取れる
        }
        _mutex.Dispose();
        _mutex = null;
    }
}
