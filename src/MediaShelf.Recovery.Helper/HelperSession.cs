using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaShelf.Core.Platform;
using MediaShelf.Platform;

namespace MediaShelf.Recovery.Helper;

/// <summary>本体とのつながり 1 本を、切れるまで受け持つ。頼みは並んで進む（形は <see cref="HelperProtocol"/>）。</summary>
internal sealed class HelperSession(Stream stream)
{
    private readonly SemaphoreSlim writing = new(1, 1);
    private readonly ConcurrentDictionary<long, CancellationTokenSource> running = new();
    private readonly ConcurrentDictionary<int, OpenSource> sources = new();
    private int nextSource;

    public async Task RunAsync()
    {
        using (var hello = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
            await PipeFrames.ReadAsync(stream, hello.Token).ConfigureAwait(false);
        // 版が違うときは、本体がここで切る
        await SendAsync(new JsonObject { ["hello"] = Json(new HelperHello(HelperProtocol.Version, typeof(HelperSession).Assembly.GetName().Version?.ToString(3) ?? "")) }).ConfigureAwait(false);

        var tasks = new ConcurrentDictionary<long, Task>();
        try
        {
            while (true)
            {
                var m = await PipeFrames.ReadAsync(stream, CancellationToken.None).ConfigureAwait(false);
                var id = m.GetProperty("id").GetInt64();
                var command = m.GetProperty("cmd").GetString() ?? "";
                var args = m.GetProperty("args");
                // 中止が頼みを追い越さないように、番号は読む順に覚える
                var cancel = new CancellationTokenSource();
                running[id] = cancel;
                tasks[id] = Task.Run(async () =>
                {
                    try
                    {
                        await AnswerAsync(id, command, args, cancel.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        running.TryRemove(id, out _);
                        tasks.TryRemove(id, out _);
                    }
                });
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 本体が切った（終わった）
        }
        finally
        {
            foreach (var cancel in running.Values)
                await cancel.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(tasks.Values).ConfigureAwait(false);
            foreach (var source in sources.Values)
                source.Dispose();
        }
    }

    private async Task AnswerAsync(long id, string command, JsonElement args, CancellationToken ct)
    {
        JsonObject answer;
        try
        {
            answer = new JsonObject { ["id"] = id, ["ok"] = Run(id, command, args, ct) };
        }
        catch (OperationCanceledException)
        {
            answer = new JsonObject { ["id"] = id, ["err"] = "中止しました" };
        }
        catch (Exception ex) when (ex is DiskFormatException or IOException or UnauthorizedAccessException)
        {
            answer = new JsonObject { ["id"] = id, ["err"] = ex.Message };
        }
        catch (Exception ex) // 1 つの頼みの失敗で、ほかの作業まで止めない
        {
            answer = new JsonObject { ["id"] = id, ["err"] = $"データの救出の中で失敗しました: {ex.Message}" };
        }
        try
        {
            await SendAsync(answer).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 本体がもういない
        }
    }

    private JsonNode? Run(long id, string command, JsonElement args, CancellationToken ct)
    {
        switch (command)
        {
            case "disks":
                return Json(PhysicalDisks.List());
            case "open":
                var opened = new OpenSource(Args<OpenArgs>(args).Source);
                var number = Interlocked.Increment(ref nextSource);
                sources[number] = opened;
                return Json(new OpenedSource(number, opened.Length, opened.Table, opened.Partitions, opened.SectorSize));
            case "close":
                if (sources.TryRemove((int)Args<IdArgs>(args).Id, out var closed))
                    closed.Dispose();
                return null;
            case "list":
                var folder = Args<PathArgs>(args);
                return Json(Source(folder.Id).List(folder.Partition, folder.Path, folder.Reference));
            case "read":
                return Json(Source(Args<ReadArgs>(args).Id).Read(Args<ReadArgs>(args), ct));
            case "read-raw":
                return Json(Source(Args<RawArgs>(args).Id).ReadRaw(Args<RawArgs>(args)));
            case "scan-mft":
                var scan = Args<ScanArgs>(args);
                return Json(Source(scan.Id).Volume(scan.Partition).ScanMft(scan.From, ct));
            case "carve":
                var carve = Args<CarveArgs>(args);
                return Json(Source(carve.Id).Carve(carve.Partition, carve.All, carve.From, ct));
            case "hash":
                var file = Args<PathArgs>(args);
                return Json(Source(file.Id).Hash(file.Partition, file.Path,
                    (done, total) => SendAsync(new JsonObject { ["event"] = "progress", ["data"] = new JsonObject { ["id"] = id, ["done"] = done, ["total"] = total } }).GetAwaiter().GetResult(), ct));
            case "check-destination":
                var destination = Args<DestinationArgs>(args);
                return Json(new DestinationResult(SourceSpec.RefuseDestination(destination.Source, destination.Folder)));
            case "cancel":
                if (running.TryGetValue(Args<IdArgs>(args).Id, out var target))
                    target.Cancel();
                return null;
            default:
                throw new IOException($"知らない頼みです: {command}");
        }
    }

    private OpenSource Source(int id) => sources.TryGetValue(id, out var source) ? source : throw new IOException("ディスクを開いていません");

    private static T Args<T>(JsonElement args) => args.Deserialize<T>(HelperProtocol.Json) ?? throw new IOException("頼みの形が正しくありません");

    private static JsonNode? Json<T>(T value) => JsonSerializer.SerializeToNode(value, HelperProtocol.Json);

    private async Task SendAsync(JsonObject message)
    {
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            await PipeFrames.WriteAsync(stream, message, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            writing.Release();
        }
    }
}
