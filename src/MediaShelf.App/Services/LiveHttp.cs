using System.IO;
using System.Net.Http;

namespace MediaShelf.App.Services;

/// <summary>黙ってしまった通信を、いつまでも待たない（大きいファイルを取る HttpClient には、全体の時間制限を付けられない）。</summary>
internal static class LiveHttp
{
    /// <summary>これだけ何も届かなければ、切れたとみなす。</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(60);

    /// <summary>次に届いた分を読む。</summary>
    /// <exception cref="IOException">limit のあいだ何も届かなかった。</exception>
    public static async ValueTask<int> ReadLiveAsync(this Stream source, Memory<byte> buffer, CancellationToken cancel, TimeSpan? limit = null)
    {
        var wait = limit ?? Silence;
        using var silent = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        silent.CancelAfter(wait);
        try
        {
            return await source.ReadAsync(buffer, silent.Token);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            throw new IOException($"通信が止まりました（{wait.TotalSeconds:0} 秒のあいだ何も届きませんでした）");
        }
    }

    /// <summary>返事の始まりを待つ時間だけを限る（中身を読む時間は限らない）。</summary>
    public sealed class AnswerLimit(HttpMessageHandler inner, TimeSpan? limit = null) : DelegatingHandler(inner)
    {
        private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(100);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var late = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            late.CancelAfter(_limit);
            try
            {
                return await base.SendAsync(request, late.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new HttpRequestException($"サーバーから返事がありません（{_limit.TotalSeconds:0} 秒待ちました）");
            }
        }
    }
}
