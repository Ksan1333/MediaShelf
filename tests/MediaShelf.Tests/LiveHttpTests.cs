using System.IO;
using System.Net;
using System.Net.Http;
using MediaShelf.App.Services;

namespace MediaShelf.Tests;

/// <summary>黙ってしまった通信を、いつまでも待たない。</summary>
public sealed class LiveHttpTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);

    private sealed class Silent : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    private sealed class NoAnswer : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task Silence_IsABrokenTransfer_ButCancellingIsNot()
    {
        using var stream = new Silent();
        await Assert.ThrowsAsync<IOException>(async () => await stream.ReadLiveAsync(new byte[8], CancellationToken.None, Short));
        using var stop = new CancellationTokenSource(Short);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.ReadLiveAsync(new byte[8], stop.Token));
    }

    [Fact]
    public async Task NoAnswer_IsARequestError_ButCancellingIsNot()
    {
        using var http = new HttpClient(new LiveHttp.AnswerLimit(new NoAnswer(), Short)) { Timeout = Timeout.InfiniteTimeSpan };
        await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("http://localhost/"));
        using var patient = new HttpClient(new LiveHttp.AnswerLimit(new NoAnswer())) { Timeout = Timeout.InfiniteTimeSpan };
        using var stop = new CancellationTokenSource(Short);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => patient.GetAsync("http://localhost/", stop.Token));
    }
}
