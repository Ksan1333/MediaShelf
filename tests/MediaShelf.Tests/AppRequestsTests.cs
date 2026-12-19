using System.IO;
using System.Text.Json.Nodes;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.Creating;
using MediaShelf.Remote.Desk;
using Microsoft.Data.Sqlite;

namespace MediaShelf.Tests;

/// <summary>ほかのアプリ（Deneb など）からの生成の依頼（2026-12-19）。生成エンジンは起動しない。</summary>
[Collection(ViewCollection.Name)]
public sealed class AppRequestsTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private void Run(Func<AppRequests, CreateHub, Task> body, bool empty = false) => UiThread.Run(async () =>
    {
        var hub = DemoKiln.Create(_temp.Combine("ksan"), _temp.Combine("data"), empty);
        await body(new AppRequests(hub, new PhoneCreate(hub)), hub);
    });

    private static async Task<DeskReply> AskAsync(AppRequests apps, string op, JsonObject? args = null) => (await apps.AnswerAsync(new DeskRequest(op, args ?? [], false)))!;

    private static JsonObject Ask(Action<JsonObject>? change = null)
    {
        var args = new JsonObject { ["app"] = "Sample App", ["prompt"] = "a lighthouse at dusk, calm sea" };
        change?.Invoke(args);
        return args;
    }

    /// <summary>読めない依頼・あとから言葉が入る書き方・未成年を示す言葉は、予約に入れる前に断る。</summary>
    [Fact]
    public void BadRequests_AreRefused() => Run(async (apps, _) =>
    {
        async Task<int> StatusAsync(Action<JsonObject> change) => (await AskAsync(apps, "create-app-start", Ask(change))).Status;
        Assert.Equal(400, await StatusAsync(a => a.Remove("app")));
        Assert.Equal(400, await StatusAsync(a => a["app"] = @"..\outside"));
        Assert.Equal(400, await StatusAsync(a => a.Remove("prompt")));
        Assert.Equal(400, await StatusAsync(a => a["request"] = "夕暮れの灯台"));
        Assert.Equal(400, await StatusAsync(a => a["count"] = 5));
        Assert.Equal(400, await StatusAsync(a => a["count"] = "2"));
        Assert.Equal(400, await StatusAsync(a => a["seed"] = -1));
        Assert.Equal(400, await StatusAsync(a => a["prompt"] = "a lighthouse, __weather__"));
        Assert.Equal(400, await StatusAsync(a => a["prompt"] = "a lighthouse, {天気}"));
        Assert.Equal(422, await StatusAsync(a => a["prompt"] = "portrait of a woman, 17 years old"));
        Assert.Equal(422, await StatusAsync(a => a["loras"] = new JsonArray(new JsonObject { ["name"] = "loli.safetensors" })));
        Assert.False(apps.IsWorking);
        Assert.Equal(404, (await AskAsync(apps, "create-app-state", new JsonObject { ["id"] = "ない番号" })).Status);
        Assert.Null(await apps.AnswerAsync(new DeskRequest("create-app-delete", [], false)));
    });

    /// <summary>番号を先に返し、つまずいた理由は、聞きに来たときに返す。</summary>
    [Fact]
    public void AMissingLora_IsToldLater() => Run(async (apps, _) =>
    {
        var reply = await AskAsync(apps, "create-app-start", Ask(a => (a["model"], a["loras"]) = ("Illustrious/架空の絵柄モデル.safetensors", new JsonArray(new JsonObject { ["name"] = "ない架空のLoRA.safetensors" }))));
        Assert.Equal(200, reply.Status);
        JsonObject state;
        do
        {
            await Task.Delay(10);
            state = (await AskAsync(apps, "create-app-state", new JsonObject { ["id"] = reply.Json["id"]!.GetValue<string>() })).Json;
        }
        while (state["state"]!.GetValue<string>() == "preparing");
        Assert.Equal("failed", state["state"]!.GetValue<string>());
        Assert.Contains("ない架空のLoRA", state["message"]!.GetValue<string>());
        Assert.False(apps.IsWorking);
    });

    [Fact]
    public void WithoutTheEngine_ItIsRefused() => Run(async (apps, _) => Assert.Equal(409, (await AskAsync(apps, "create-app-start", Ask())).Status), empty: true);

    /// <summary>できた画像は、生成結果・傾向には出ず、頼んだアプリにだけ返る（品質の確かめで除いたものは返さない）。</summary>
    [Fact]
    public void Pictures_StayOutOfTheResults() => Run(async (apps, hub) =>
    {
        var before = hub.Store.Out(new OutFilter(OutTab.Adopted), 2000).Count;
        var (made, dropped) = (_temp.Combine("made.png"), _temp.Combine("dropped.png"));
        File.WriteAllBytes(made, [1]);
        File.WriteAllBytes(dropped, [1]);
        using (var c = new SqliteConnection($"Data Source={Path.Combine(CreateFolder.Current(_temp.Combine("ksan")), "kiln.db")}"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO runs (id, prompt, target, max_attempts, status, created_at) VALUES (9001, 'a lighthouse', 2, 10, 'done', 1);
                INSERT INTO app_jobs (job, app, queue_id, run_id, created_at) VALUES ('abc', 'Sample App', 9001, 9001, 1);
                INSERT INTO app_images (job, path, verdict, seed, width, height, created_at) VALUES ('abc', $made, 'fired', 7, 832, 1216, 1), ('abc', $dropped, 'cracked', 8, 832, 1216, 1);
                """;
            cmd.Parameters.AddWithValue("$made", made);
            cmd.Parameters.AddWithValue("$dropped", dropped);
            cmd.ExecuteNonQuery();
        }
        var state = (await AskAsync(apps, "create-app-state", new JsonObject { ["id"] = "abc" })).Json;
        Assert.Equal(("done", 1, 2), (state["state"]!.GetValue<string>(), state["done"]!.GetValue<int>(), state["target"]!.GetValue<int>()));
        Assert.Equal(made, Assert.Single((JsonArray)state["images"]!)!["path"]!.GetValue<string>());
        Assert.Equal(before, hub.Store.Out(new OutFilter(OutTab.Adopted), 2000).Count);
    });

    [Fact]
    public void States_FollowTheQueueAndTheRun()
    {
        var job = new KilnAppJob("Sample App", 1, null, null, 2, "pending", null, null, 3, []);
        var run = new RunProgress();
        Assert.Equal("queued", AppRequests.Judge(job, run, false).State);
        Assert.Contains("止めて", AppRequests.Judge(job, run, true).Message);
        Assert.Equal("cancelled", AppRequests.Judge(job with { QueueStatus = null }, run, false).State);
        Assert.Equal(("failed", "架空の理由"), AppRequests.Judge(job with { QueueStatus = "error", QueueMessage = "架空の理由" }, run, false));
        var running = job with { RunId = 5, QueueStatus = "running", RunStatus = "running" };
        Assert.Equal("running", AppRequests.Judge(running, run, false).State);
        (run.RunId, run.Message, run.Phase) = (5, "GPUのメモリが空くのを待っています", RunPhase.Cooling);
        Assert.Equal(("waiting", run.Message), AppRequests.Judge(running, run, false));
        Assert.Equal("failed", AppRequests.Judge(running with { QueueStatus = null }, new RunProgress(), false).State); // 途中で PC が落ちた
        Assert.Equal("failed", AppRequests.Judge(running with { QueueStatus = null, RunStatus = "gave_up" }, run, false).State);
        Assert.Equal("done", AppRequests.Judge(running with { QueueStatus = null, RunStatus = "gave_up", Images = [new("a.png", 1, 1, 1)] }, run, false).State);
    }

    /// <summary>Deneb の minor_hits と同じ見分け方（向こうのテストと同じ例を含む）。</summary>
    [Theory]
    [InlineData("女子高生が海辺に立つ", true)]
    [InlineData("a schoolgirl in a park", true)]
    [InlineData("two kids, beach", true)]
    [InlineData("１７歳の少し大人びた人", true)]
    [InlineData("十七歳", true)]
    [InlineData("16 year old", true)]
    [InlineData("a 15-year-old", true)]
    [InlineData("kidnap movie poster", false)]
    [InlineData("二十五歳の会社員", false)]
    [InlineData("17歳の頃から絵を描いている大人", false)]
    [InlineData("25 years old woman, office", false)]
    [InlineData("a lighthouse at dusk", false)]
    public void MinorTerms_AreFound(string text, bool found) => Assert.Equal(found, MinorTerms.Hits(text).Count > 0);
}
