using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.App.Services;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.Remote;

/// <summary>
/// スマホから見るサーバー（--server）と MediaShelf 本体の間の頼みごとの受け渡し（2026-12-17）。名前付きパイプで、この利用者のプロセスどうしだけがつながる。
/// 1 回つないで 1 つ頼む。頼む側は「長さ・JSON」、答える側は「状態・JSON の長さ・絵の長さ・JSON・絵」を送る。
/// </summary>
public static class DeskChannel
{
    private const int MaxRequest = 4 << 20;
    private const int MaxJson = 32 << 20;
    private const int MaxData = 32 << 20;

    /// <summary>まだ答えられない（起動の途中）。</summary>
    public const int NotReady = 425;

    public static string DefaultPipeName => "MediaShelf.Desk." + Environment.UserName;

    public static DeskReply Refuse(string message, int status = 409) => new(status, new JsonObject { ["message"] = message });

    /// <summary>待ち受ける（本体）。頼みごとごとに handle を裏で呼ぶ（いくつも重なる）。</summary>
    public static void Listen(Func<DeskRequest, CancellationToken, Task<DeskReply>> handle, CancellationToken cancel, string? pipeName = null) =>
        _ = Task.Run(async () =>
        {
            while (!cancel.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(pipeName ?? DefaultPipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(cancel);
                    var connected = pipe;
                    pipe = null;
                    _ = Task.Run(() => ServeAsync(connected, handle, cancel), CancellationToken.None);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // 一度つくれなかっただけで、待ち受けをやめない
                    try { await Task.Delay(500, cancel); }
                    catch (OperationCanceledException) { return; }
                }
                finally
                {
                    pipe?.Dispose();
                }
            }
        }, cancel);

    private static async Task ServeAsync(NamedPipeServerStream pipe, Func<DeskRequest, CancellationToken, Task<DeskReply>> handle, CancellationToken cancel)
    {
        await using (pipe)
        {
            try
            {
                DeskReply reply;
                try
                {
                    var length = await ReadLengthAsync(pipe, MaxRequest, cancel);
                    var bytes = new byte[length];
                    await pipe.ReadExactlyAsync(bytes, cancel);
                    var json = JsonNode.Parse(bytes) as JsonObject ?? throw new JsonException();
                    reply = await handle(new DeskRequest(json["op"] is JsonValue op && op.TryGetValue<string>(out var name) ? name : "", json["args"] as JsonObject ?? [],
                        json["hideR18"] is JsonValue hide && hide.TryGetValue<bool>(out var on) && on), cancel);
                }
                catch (Exception e) when (e is JsonException or InvalidDataException or FormatException)
                {
                    reply = Refuse("PC が頼みごとを読めませんでした", 400);
                }
                var body = Encoding.UTF8.GetBytes(reply.Json.ToJsonString());
                var data = reply.Data ?? [];
                var head = new byte[12];
                BinaryPrimitives.WriteInt32LittleEndian(head, reply.Status);
                BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(4), body.Length);
                BinaryPrimitives.WriteInt32LittleEndian(head.AsSpan(8), data.Length);
                await pipe.WriteAsync(head, cancel);
                await pipe.WriteAsync(body, cancel);
                if (data.Length > 0)
                    await pipe.WriteAsync(data, cancel);
                await pipe.FlushAsync(cancel);
                pipe.WaitForPipeDrain();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // 頼んだ側が先にやめた・終わるところ
            }
        }
    }

    /// <summary>頼む（サーバー）。本体の待ち受けにつながらなければ null。</summary>
    public static async Task<DeskReply?> SendAsync(DeskRequest request, CancellationToken cancel, string? pipeName = null, int connectMs = 2000)
    {
        var name = pipeName ?? DefaultPipeName;
        if (!OpenFileChannel.PipeExists(name))
            return null; // Connect は相手がいないと待ち続けるので、先に確かめる
        await using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(connectMs, cancel);
        }
        catch (Exception e) when (e is TimeoutException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(new JsonObject
            {
                ["op"] = request.Op, ["args"] = request.Args.DeepClone(), ["hideR18"] = request.HideR18,
            }.ToJsonString());
            var head = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(head, bytes.Length);
            await pipe.WriteAsync(head, cancel);
            await pipe.WriteAsync(bytes, cancel);
            await pipe.FlushAsync(cancel);
            var status = await ReadLengthAsync(pipe, 999, cancel);
            var bodyLength = await ReadLengthAsync(pipe, MaxJson, cancel);
            var dataLength = await ReadLengthAsync(pipe, MaxData, cancel);
            var body = new byte[bodyLength];
            await pipe.ReadExactlyAsync(body, cancel);
            var data = new byte[dataLength];
            await pipe.ReadExactlyAsync(data, cancel);
            return new DeskReply(status, JsonNode.Parse(body) as JsonObject ?? [], dataLength > 0 ? data : null);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
        {
            // 頼んだあとに切れた：したかどうか分からないので、もう一度は頼まない
            return Refuse("PC の MediaShelf が途中で閉じました。できたかどうかは、一覧を読み直して確かめてください");
        }
    }

    private static async Task<int> ReadLengthAsync(Stream stream, int max, CancellationToken cancel)
    {
        var bytes = new byte[4];
        await stream.ReadExactlyAsync(bytes, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(bytes);
        return length >= 0 && length <= max ? length : throw new InvalidDataException();
    }
}

/// <summary>サーバーの側：本体に頼む。閉じていれば、窓を出さずに起こす（2026-12-17 ユーザー回答「画面を出さずに自動で起こす」）。</summary>
internal sealed class DeskClient : IDesk
{
    private readonly object _lock = new();
    private DateTime _startedAt;

    public async Task<DeskReply?> CallAsync(DeskRequest request, CancellationToken ct)
    {
        var reply = await DeskChannel.SendAsync(request, ct);
        if (reply is { Status: not DeskChannel.NotReady })
            return reply;
        if (reply is null && !ServerControl.IsAppRunning())
        {
            lock (_lock)
            {
                // 起こしてから待ち受けるまでの間に、続けて起こさない
                if (DateTime.UtcNow - _startedAt > TimeSpan.FromSeconds(20))
                {
                    _startedAt = DateTime.UtcNow;
                    if (!ServerControl.StartApp(ServerControl.BackgroundArg))
                        return DeskChannel.Refuse("PC の MediaShelf を起こせませんでした。PC で MediaShelf を開いてください");
                }
            }
        }
        return null;
    }
}
