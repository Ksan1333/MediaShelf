using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaShelf.Creating;

/// <summary>やり取りの決まり。engine/src/pipe.rs の PROTOCOL・kiln-core の SCHEMA_VERSION と同じにする。</summary>
public static class EngineProtocol
{
    public const int Version = 1;
    /// <summary>この MediaShelf が読み書きできる kiln.db の形。</summary>
    public const int Schema = 15;

    /// <summary>やり取りの JSON（Rust 側に合わせて camelCase。列挙は snake_case の文字）。</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}

/// <summary>生成エンジンが返した失敗（そのまま画面に出せる文）。</summary>
public sealed class EngineException(string message) : Exception(message);

/// <summary>生成エンジンとのつながりが切れた。</summary>
public sealed class EngineGoneException() : IOException("生成エンジンとのつながりが切れました");

public sealed record EngineHello(int Protocol, string Version, int Schema, string[] Notices);

/// <summary>名前付きパイプ 1 本でのやり取り（長さ 4 バイト＋JSON）。</summary>
public sealed class EngineClient : IAsyncDisposable
{
    const int MaxFrame = 64 << 20;
    readonly Stream stream;
    readonly SemaphoreSlim writing = new(1, 1);
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> waiting = new();
    readonly CancellationTokenSource closing = new();
    long nextId;
    Task reader = Task.CompletedTask;

    EngineClient(Stream stream, EngineHello hello) { this.stream = stream; Hello = hello; }

    public EngineHello Hello { get; }

    /// <summary>知らせ（名前と中身）。パイプを読むスレッドで呼ぶので、長い処理はしない。</summary>
    public event Action<string, JsonElement>? Event;

    /// <summary>つながりが切れた（1 回だけ）。</summary>
    public event Action? Closed;

    public bool IsOpen => !reader.IsCompleted;

    public static async Task<EngineClient> ConnectAsync(string pipe, string token, TimeSpan timeout, CancellationToken ct = default)
    {
        var p = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await p.ConnectAsync(timeout, ct).ConfigureAwait(false);
            return await StartAsync(p, token, ct).ConfigureAwait(false);
        }
        catch { await p.DisposeAsync().ConfigureAwait(false); throw; }
    }

    internal static async Task<EngineClient> StartAsync(Stream stream, string token, CancellationToken ct = default)
    {
        await WriteAsync(stream, new JsonObject { ["token"] = token, ["protocol"] = EngineProtocol.Version }, ct).ConfigureAwait(false);
        var first = await ReadAsync(stream, ct).ConfigureAwait(false);
        var hello = first.GetProperty("hello").Deserialize<EngineHello>(EngineProtocol.Json) ?? throw new InvalidDataException();
        var c = new EngineClient(stream, hello);
        return c;
    }

    /// <summary>知らせと答えを読み始める（<see cref="Event"/> をつないでから呼ぶ）。</summary>
    public void Listen() => reader = Task.Run(ReadLoopAsync);

    public async Task<JsonElement> CallAsync(string cmd, object? args = null, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting[id] = tcs;
        try
        {
            var m = new JsonObject { ["id"] = id, ["cmd"] = cmd, ["args"] = args is null ? new JsonObject() : JsonSerializer.SerializeToNode(args, EngineProtocol.Json) };
            await writing.WaitAsync(ct).ConfigureAwait(false);
            try { await WriteAsync(stream, m, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new EngineGoneException(); }
            finally { writing.Release(); }
            if (reader.IsCompleted) throw new EngineGoneException();
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { waiting.TryRemove(id, out _); }
    }

    public async Task<T> CallAsync<T>(string cmd, object? args = null, CancellationToken ct = default)
    {
        var v = await CallAsync(cmd, args, ct).ConfigureAwait(false);
        return v.Deserialize<T>(EngineProtocol.Json)!;
    }

    async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var m = await ReadAsync(stream, closing.Token).ConfigureAwait(false);
                if (m.TryGetProperty("event", out var name))
                {
                    try { Event?.Invoke(name.GetString() ?? "", m.TryGetProperty("data", out var d) ? d : default); }
                    catch (Exception e) when (e is not OutOfMemoryException) { System.Diagnostics.Trace.WriteLine(e); }
                }
                else if (m.TryGetProperty("id", out var id) && waiting.TryRemove(id.GetInt64(), out var tcs))
                {
                    if (m.TryGetProperty("err", out var err)) tcs.TrySetException(new EngineException(err.GetString() ?? "失敗しました"));
                    else tcs.TrySetResult(m.GetProperty("ok"));
                }
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or JsonException or KeyNotFoundException or InvalidOperationException) { }
        finally
        {
            foreach (var id in waiting.Keys) if (waiting.TryRemove(id, out var t)) t.TrySetException(new EngineGoneException());
            _ = Task.Run(() => Closed?.Invoke());
        }
    }

    internal static async Task WriteAsync(Stream s, JsonNode message, CancellationToken ct)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        var frame = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await s.WriteAsync(frame, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<JsonElement> ReadAsync(Stream s, CancellationToken ct)
    {
        var head = new byte[4];
        await s.ReadExactlyAsync(head, ct).ConfigureAwait(false);
        var n = BinaryPrimitives.ReadInt32LittleEndian(head);
        if (n is < 0 or > MaxFrame) throw new IOException("電文の長さが正しくありません");
        var body = new byte[n];
        await s.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    public async ValueTask DisposeAsync()
    {
        await closing.CancelAsync().ConfigureAwait(false);
        await stream.DisposeAsync().ConfigureAwait(false);
        try { await reader.ConfigureAwait(false); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }
}
