using System.Net;
using MediaShelf.Collecting;

namespace MediaShelf.Collecting.Tests;

/// <summary>Pawchive の一時的な 404 などを、少し待ってやり直す（2026-11-12）。</summary>
public sealed class TransientRetryTests
{
    private static readonly TimeSpan[] NoWait = [TimeSpan.Zero, TimeSpan.Zero];

    [Fact]
    public async Task A404ThatGoesAway_Succeeds()
    {
        var calls = 0;
        var retries = new List<int>();
        var result = await TransientRetry.RunAsync(() =>
        {
            calls++;
            return calls < 3 ? throw new HttpRequestException("x", null, HttpStatusCode.NotFound) : Task.FromResult("ok");
        }, CancellationToken.None, retries.Add, NoWait);

        Assert.Equal("ok", result);
        Assert.Equal(3, calls);
        Assert.Equal([1, 2], retries);
    }

    [Fact]
    public async Task AFailureThatStays_IsThrownAfterTheLastTry()
    {
        var calls = 0;
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => TransientRetry.RunAsync(() =>
        {
            calls++;
            throw new HttpRequestException("x", null, HttpStatusCode.BadGateway);
        }, CancellationToken.None, delays: NoWait));

        Assert.Equal(3, calls);
        Assert.Equal(HttpStatusCode.BadGateway, ex.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)] // 混み合っている: サイトごと一時停止するので、やり直さない
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task OtherErrors_AreNotRetried(HttpStatusCode code)
    {
        var calls = 0;
        await Assert.ThrowsAsync<HttpRequestException>(() => TransientRetry.RunAsync(() =>
        {
            calls++;
            throw new HttpRequestException("x", null, code);
        }, CancellationToken.None, delays: NoWait));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void Canceling_IsNotRetried()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.False(TransientRetry.IsTransient(new TaskCanceledException(), cts.Token));
        Assert.True(TransientRetry.IsTransient(new TaskCanceledException(), CancellationToken.None)); // 時間切れ
        Assert.True(TransientRetry.IsTransient(new HttpRequestException("切れた"), CancellationToken.None));
    }
}
