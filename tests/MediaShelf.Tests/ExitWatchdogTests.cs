using MediaShelf.App.Services;

namespace MediaShelf.Tests;

public class ExitWatchdogTests
{
    [Fact]
    public void Start_EndsTheProcessAfterTheLimit_Once()
    {
        using var ended = new ManualResetEventSlim();
        var count = 0;
        var order = new System.Collections.Concurrent.ConcurrentQueue<string>();
        // 終わらせる前に手がかりを残す。残すのに失敗しても、必ず終わらせる
        Assert.True(ExitWatchdog.Start(TimeSpan.FromMilliseconds(50),
            () => { order.Enqueue("終わらせる"); Interlocked.Increment(ref count); ended.Set(); },
            () => { order.Enqueue("手がかり"); throw new InvalidOperationException("残せない"); }));
        // 2 度目の閉じる操作では、見張りを増やさない
        Assert.False(ExitWatchdog.Start(TimeSpan.FromMilliseconds(50), () => Interlocked.Increment(ref count)));
        Assert.True(ended.Wait(TimeSpan.FromSeconds(5)));
        Thread.Sleep(200);
        Assert.Equal(1, count);
        Assert.Equal(["手がかり", "終わらせる"], order);
    }
}
