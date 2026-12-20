using MediaShelf.App.Services;

namespace MediaShelf.Tests;

public sealed class LatestFirstGateTests
{
    [Fact]
    public async Task Later_IsLetInFirst_AndTheOldestIsRefused()
    {
        var gate = new LatestFirstGate(1, capacity: 2);
        Assert.True(await gate.EnterAsync());
        var passed = gate.EnterAsync(); // 通り過ぎたカード
        await Task.Delay(120);
        var seen = gate.EnterAsync(); // 今見えているカード
        Assert.False(passed.IsCompleted || seen.IsCompleted);
        gate.Release();
        Assert.True(await seen.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(passed.IsCompleted);

        await Task.Delay(120);
        var third = gate.EnterAsync();
        await Task.Delay(120);
        var fourth = gate.EnterAsync(); // 3 つめが待つと、いちばん古いものは断られる
        Assert.False(await passed.WaitAsync(TimeSpan.FromSeconds(5)));
        gate.Release();
        Assert.True(await fourth.WaitAsync(TimeSpan.FromSeconds(5)));
        gate.Release();
        Assert.True(await third.WaitAsync(TimeSpan.FromSeconds(5)));
        gate.Release();
        Assert.True(await gate.EnterAsync()); // 席は戻っている
    }
}
