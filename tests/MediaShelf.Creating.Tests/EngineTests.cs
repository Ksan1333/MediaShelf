using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MediaShelf.Creating.Tests;

/// <summary>本物の kiln-engine.exe を使うテスト。engine/ をビルドしてあるときだけ動く（なければ飛ばす）。</summary>
public sealed class RealEngineFactAttribute : FactAttribute
{
    public static string? Exe { get; } = Find();

    public RealEngineFactAttribute() { if (Exe is null) Skip = "engine/ をビルドすると動く（環境変数 MEDIASHELF_ENGINE_EXE でも指せる）"; }

    static string? Find()
    {
        if (Environment.GetEnvironmentVariable("MEDIASHELF_ENGINE_EXE") is { Length: > 0 } e && File.Exists(e)) return e;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            foreach (var k in new[] { "release", "debug" })
                if (Path.Combine(d.FullName, "engine", "target", k, "kiln-engine.exe") is var p && File.Exists(p)) return p;
        return null;
    }
}

public class EngineTests
{
    static async Task<(EngineClient Client, NamedPipeServerStream Server)> FakeAsync(int protocol = EngineProtocol.Version)
    {
        var name = "mediashelf-creating-test-" + Guid.NewGuid().ToString("N");
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        var connecting = EngineClient.ConnectAsync(name, "t", TimeSpan.FromSeconds(5));
        await server.WaitForConnectionAsync();
        Assert.Equal("t", (await EngineClient.ReadAsync(server, default)).GetProperty("token").GetString());
        await EngineClient.WriteAsync(server, JsonNode.Parse($$$"""{"hello":{"protocol":{{{protocol}}},"version":"x","schema":15,"notices":[]}}""")!, default);
        return (await connecting, server);
    }

    /// <summary>答えの順番が入れ替わっても、頼んだものに届く。途中の知らせは別に届く。</summary>
    [Fact]
    public async Task Answers_ArriveOutOfOrder()
    {
        var (c, server) = await FakeAsync();
        await using var _ = c;
        var events = new List<string>();
        c.Event += (n, d) => { lock (events) events.Add(n + d.GetProperty("n").GetInt32()); };
        c.Listen();
        var a = c.CallAsync<int>("a", new { someValue = 1 });
        var first = await EngineClient.ReadAsync(server, default);
        Assert.Equal(1, first.GetProperty("args").GetProperty("someValue").GetInt32());
        var b = c.CallAsync<int>("b");
        var second = await EngineClient.ReadAsync(server, default);
        async Task Send(string json) => await EngineClient.WriteAsync(server, JsonNode.Parse(json)!, default);
        await Send($$"""{"id":{{second.GetProperty("id")}},"ok":2}""");
        await Send("""{"event":"e","data":{"n":7}}""");
        await Send($$"""{"id":{{first.GetProperty("id")}},"err":"できません"}""");
        Assert.Equal(2, await b);
        Assert.Equal("できません", (await Assert.ThrowsAsync<EngineException>(() => a)).Message);
        lock (events) Assert.Equal(["e7"], events);
    }

    /// <summary>切れたら、待っているものは全部失敗にする（待ち続けない）。</summary>
    [Fact]
    public async Task Disconnect_FailsWaitingCalls()
    {
        var (c, server) = await FakeAsync();
        await using var _ = c;
        var closed = new TaskCompletionSource();
        c.Closed += () => closed.TrySetResult();
        c.Listen();
        var a = c.CallAsync("a");
        await EngineClient.ReadAsync(server, default);
        await server.DisposeAsync();
        await Assert.ThrowsAsync<EngineGoneException>(() => a);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<EngineGoneException>(() => c.CallAsync("b"));
    }

    [Fact]
    public async Task MissingEngine_SaysSo()
    {
        await using var h = new EngineHost(Path.Combine(Path.GetTempPath(), "ない", "kiln-engine.exe"), Path.GetTempPath(), TimeSpan.Zero);
        Assert.Equal(EngineState.Missing, h.State);
        Assert.Null(await h.VersionAsync());
        await Assert.ThrowsAsync<EngineException>(() => h.EnsureAsync());
    }

    /// <summary>本物のエンジンを起動し、頼んで、止める。止めたあとも、もう一度起動できる。</summary>
    [RealEngineFact]
    public async Task RealEngine_StartsAnswersAndStops()
    {
        var home = Directory.CreateTempSubdirectory("mediashelf-engine-").FullName;
        try
        {
            await using var h = new EngineHost(RealEngineFactAttribute.Exe!, home, TimeSpan.Zero);
            var v = await h.VersionAsync();
            Assert.Equal((EngineProtocol.Version, EngineProtocol.Schema), (v!.Protocol, v.Schema));
            await h.MigrateAsync();
            Assert.True(File.Exists(Path.Combine(home, "Kiln", "kiln.db")));
            var size = await h.CallAsync<int[]>("recommended_size", new { baseModel = "sdxl", orientation = "square" });
            Assert.Equal([1024, 1024], size);
            Assert.Equal(EngineState.Running, h.State);
            var same = await Task.WhenAll(h.EnsureAsync(), h.EnsureAsync());
            Assert.Same(same[0], same[1]);
            var sw = Stopwatch.StartNew();
            await h.StopAsync(TimeSpan.FromSeconds(10));
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), "頼んで終わる（時間切れで終わらせていない）");
            Assert.Equal(EngineState.Stopped, h.State);
            Assert.Equal("request", h.LastStop);
            Assert.False((await h.CallAsync<JsonElement>("engine_status")).GetProperty("busy").GetBoolean());
        }
        finally { try { Directory.Delete(home, true); } catch (IOException) { } }
    }
}
