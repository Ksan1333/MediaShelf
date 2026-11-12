using MediaShelf.App.Services;
using Xunit;

namespace MediaShelf.Tests;

public class ExitWatchdogTests
{
    [Fact]
    public void Start_EndsTheProcessAfterTheLimit_Once()
    {
        using var ended = new ManualResetEventSlim();
        var count = 0;
        Assert.True(ExitWatchdog.Start(TimeSpan.FromMilliseconds(50), () => { Interlocked.Increment(ref count); ended.Set(); }));
        // 2 度目の閉じる操作では、見張りを増やさない
        Assert.False(ExitWatchdog.Start(TimeSpan.FromMilliseconds(50), () => Interlocked.Increment(ref count)));
        Assert.True(ended.Wait(TimeSpan.FromSeconds(5)));
        Thread.Sleep(200);
        Assert.Equal(1, count);
    }
}
