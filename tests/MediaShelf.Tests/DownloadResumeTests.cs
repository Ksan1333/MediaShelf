using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.Tests;

/// <summary>
/// 2026-11-12 ユーザー報告「The response ended prematurely, with at least 29904832 additional bytes expected」:
/// 受け取りの途中で通信が切れたら、続き（Range）から取り直す。ネットにはつながず、途中で切れる応答を作って確かめる。
/// </summary>
public sealed class DownloadResumeTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static readonly byte[] Data = [.. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))];

    /// <summary>from バイト目から返し、cutAfter バイトを渡したところで通信が切れる応答。</summary>
    private static HttpResponseMessage Response(long from, int? cutAfter, bool partial, string type = "application/octet-stream")
    {
        var body = Data.AsMemory((int)from).ToArray();
        var response = new HttpResponseMessage(partial ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new StreamContent(new CuttingStream(body, cutAfter)),
        };
        response.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        if (partial)
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, Data.Length - 1, Data.Length);
        return response;
    }

    [Fact]
    public async Task ConnectionDropped_IsResumedFromWhereItStopped()
    {
        var path = _temp.Combine("a.part");
        var asked = new List<long>();
        var log = new List<string>();
        using var first = Response(0, cutAfter: 100_000, partial: false);
        await DownloadService.ReceiveAsync(first, (from, _) =>
        {
            asked.Add(from);
            return Task.FromResult(Response(from, cutAfter: asked.Count == 1 ? 50_000 : null, partial: true));
        }, path, _ => { }, log.Add, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(Data, File.ReadAllBytes(path));
        Assert.Equal([100_000L, 150_000L], asked);
        Assert.Equal(2, log.Count);
    }

    [Fact]
    public async Task ServerWithoutRange_StartsOver()
    {
        var path = _temp.Combine("b.part");
        using var first = Response(0, cutAfter: 100_000, partial: false);
        await DownloadService.ReceiveAsync(first, (_, _) => Task.FromResult(Response(0, null, partial: false)),
            path, _ => { }, _ => { }, TimeSpan.Zero, CancellationToken.None);

        Assert.Equal(Data, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task KeepsDropping_FailsWithAJapaneseMessage()
    {
        var path = _temp.Combine("c.part");
        using var first = Response(0, cutAfter: 1_000, partial: false);
        var ex = await Assert.ThrowsAsync<IOException>(() => DownloadService.ReceiveAsync(first,
            (from, _) => Task.FromResult(Response(from, cutAfter: 1_000, partial: true)),
            path, _ => { }, _ => { }, TimeSpan.Zero, CancellationToken.None));
        Assert.StartsWith("通信が途中で切れました", ex.Message);
    }

    [Fact]
    public async Task PageInsteadOfTheRest_IsNotMixedIntoTheFile()
    {
        var path = _temp.Combine("d.part");
        using var first = Response(0, cutAfter: 1_000, partial: false);
        var ex = await Assert.ThrowsAsync<IOException>(() => DownloadService.ReceiveAsync(first,
            (_, _) => Task.FromResult(Response(0, null, partial: false, type: "text/html")),
            path, _ => { }, _ => { }, TimeSpan.Zero, CancellationToken.None));
        Assert.Contains("ページが返ってきました", ex.Message);
    }

    /// <summary>cutAfter バイトを読ませたところで、HttpClient と同じく IOException を出すストリーム。</summary>
    private sealed class CuttingStream(byte[] data, int? cutAfter) : Stream
    {
        private int _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (cutAfter is { } cut && _position >= cut)
                throw new IOException($"The response ended prematurely, with at least {data.Length - _position} additional bytes expected.");
            var limit = cutAfter is { } c ? Math.Min(c, data.Length) : data.Length;
            var n = Math.Min(count, limit - _position);
            Array.Copy(data, _position, buffer, offset, n);
            _position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
