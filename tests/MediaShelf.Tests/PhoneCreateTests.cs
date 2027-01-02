using System.Text.Json.Nodes;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
using MediaShelf.Creating;
using MediaShelf.Remote.Desk;

namespace MediaShelf.Tests;

/// <summary>スマホ（MediaShelf Go）からの「作る」と、ゲームを遊ぶためのソフトの用意（2026-12-17）。生成エンジンは起動しない。</summary>
[Collection(ViewCollection.Name)]
public sealed class PhoneCreateTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private void Run(Func<PhoneCreate, CreateHub, Task> body, bool empty = false) => UiThread.Run(async () =>
    {
        var hub = DemoKiln.Create(_temp.Combine("ksan"), _temp.Combine("data"), empty);
        await body(new PhoneCreate(hub), hub);
    });

    private static async Task<DeskReply> AskAsync(PhoneCreate create, string op, JsonObject? args = null, bool hideR18 = false) =>
        (await create.AnswerAsync(new DeskRequest(op, args ?? [], hideR18)))!;

    /// <summary>できた絵は新しい順に、実際の場所（サーバーが番号に替える）つきで返す。時刻・ID でも絞れる。除外した絵は出さない。</summary>
    [Fact]
    public void Results_AreTheAdoptedPictures() => Run(async (create, hub) =>
    {
        var all = (await AskAsync(create, "create-results")).Json;
        var items = ((JsonArray)all["items"]!).Cast<JsonObject>().ToList();
        Assert.NotEmpty(items);
        var times = items.Select(i => i["at"]!.GetValue<long>()).ToList();
        Assert.Equal(times.OrderDescending(), times);
        Assert.All(items, i => Assert.StartsWith("gen:", i["id"]!.GetValue<string>()));
        Assert.All(items, i => Assert.True(hub.Store.Image(long.Parse(i["id"]!.GetValue<string>()[4..]))!.Adopted));

        var first = items[0]["id"]!.GetValue<string>();
        var one = (JsonArray)(await AskAsync(create, "create-results", new JsonObject { ["ids"] = new JsonArray(first, "gen:999999", "架空") })).Json["items"]!;
        Assert.Equal(first, Assert.Single(one)!["id"]!.GetValue<string>());
        var late = (await AskAsync(create, "create-results", new JsonObject { ["since"] = times[0] + 1 })).Json;
        Assert.Equal(0, late["total"]!.GetValue<int>());
    });

    /// <summary>仕分け（2027-01-02）: まだ★のない絵だけを出し、付けた段は PC の★と除外になる。戻すと、また出る。</summary>
    [Fact]
    public void Judging_SetsTheStars_AndCanBeUndone() => Run(async (create, hub) =>
    {
        async Task<List<string>> Waiting() => [.. ((JsonArray)(await AskAsync(create, "create-results", new JsonObject { ["unrated"] = true })).Json["items"]!).Select(i => i!["id"]!.GetValue<string>())];
        Task<DeskReply> Judge(string id, string level, bool hideR18 = false) => AskAsync(create, "create-judge", new JsonObject { ["id"] = id, ["level"] = level }, hideR18);
        KilnImage Made(string id) => hub.Store.Image(long.Parse(id[4..]))!;

        var waiting = await Waiting();
        Assert.True(waiting.Count >= 4);
        Assert.All(waiting, id => Assert.Equal((true, 0), (Made(id).Adopted, Made(id).Rating)));
        Assert.Equal(waiting.Count, (await AskAsync(create, "create-results")).Json["unrated"]!.GetValue<int>());

        foreach (var (id, level) in waiting.Zip(["out", "soso", "good", "great"]))
            Assert.Equal(200, (await Judge(id, level)).Status);
        Assert.Equal([(false, 0), (true, 2), (true, 4), (true, 5)], waiting.Take(4).Select(id => (Made(id).Adopted, Made(id).Rating)));
        Assert.Equal(waiting.Skip(4), await Waiting());

        Assert.Equal(200, (await Judge(waiting[0], "undo")).Status);
        Assert.Equal(200, (await Judge(waiting[3], "undo")).Status);
        Assert.Equal([waiting[0], waiting[3], .. waiting.Skip(4)], await Waiting());

        Assert.Equal(409, (await Judge(waiting[1], "架空")).Status);
        Assert.Equal(409, (await Judge("gen:999999", "good")).Status);
        Assert.Equal(409, (await Judge("clip:1", "good")).Status);
        Assert.Equal(409, (await Judge(waiting[0], "good", hideR18: true)).Status);
        Assert.NotEmpty(create.Thumbnail(waiting[0], hideR18: false, large: true)!);

        // ライブラリに入れたものは、もう選んだものなので出さない
        var kept = new PhoneCreate(hub) { IsInLibrary = path => path == Made(waiting[0]).Path };
        Assert.DoesNotContain(waiting[0], ((JsonArray)(await AskAsync(kept, "create-results", new JsonObject { ["unrated"] = true })).Json["items"]!).Select(i => i!["id"]!.GetValue<string>()));
    });

    /// <summary>生成した絵には年齢区分がないので、「R18 の作品を出さない」の間は、一覧にも小さな絵にも出さない。</summary>
    [Fact]
    public void NothingIsShown_WhileR18IsHidden() => Run(async (create, _) =>
    {
        var id = ((JsonArray)(await AskAsync(create, "create-results")).Json["items"]!)[0]!["id"]!.GetValue<string>();
        var hidden = (await AskAsync(create, "create-results", new JsonObject { ["ids"] = new JsonArray(id) }, hideR18: true)).Json;
        Assert.Empty((JsonArray)hidden["items"]!);
        Assert.True(hidden["hidden"]!.GetValue<bool>());
        Assert.Null(create.Thumbnail(id, hideR18: true));
    });

    /// <summary>欄には PC のモデルと前回の値が入る。空の文・進行中でないのに止めるのは断る。</summary>
    [Fact]
    public void Form_IsFilledFromThePc_AndEmptyTextIsRefused() => Run(async (create, _) =>
    {
        var status = (await AskAsync(create, "create", new JsonObject { ["form"] = true })).Json;
        Assert.NotEmpty((JsonArray)status["models"]!);
        Assert.Contains(status["form"]!["checkpoint"]!.GetValue<string>(), ((JsonArray)status["models"]!).Select(m => m!["name"]!.GetValue<string>()));
        Assert.False(status["run"]!["active"]!.GetValue<bool>());
        Assert.Null((await AskAsync(create, "create")).Json["form"]);

        Assert.Equal(409, (await AskAsync(create, "create-start", new JsonObject { ["text"] = " ", ["tags"] = true })).Status);
        Assert.Equal(409, (await AskAsync(create, "create-stop")).Status);
        Assert.False(create.IsWorking);
        Assert.Null(await create.AnswerAsync(new DeskRequest("create-delete", [], false)));
    });

    /// <summary>作るの準備ができていない PC では、理由を返し、頼んでも始めない。</summary>
    [Fact]
    public void WithoutTheEngine_ItTellsWhy() => Run(async (create, _) =>
    {
        Assert.Contains("はじめの準備", (await AskAsync(create, "create")).Json["why"]!.GetValue<string>());
        Assert.Equal(409, (await AskAsync(create, "create-start", new JsonObject { ["text"] = "lighthouse", ["tags"] = true })).Status);
        Assert.False(create.IsWorking);
    }, empty: true);

    /// <summary>「仕上げ」のタブの初めの値は PC の前回の設定。前の絵のもの（必ず写っていてほしいもの・動き）は入れない。説明の文も届く。</summary>
    [Fact]
    public void TheForm_CarriesTheFinishingValues_AndTheirMeaning() => Run(async (create, hub) =>
    {
        hub.SaveUi("generate", new GenerateState { Steps = 33, Cfg = 4.5, Sampler = "er_sde", KeyTags = "umbrella", ClipMotion = "pan", Hires = new HiresSpec(2, 0, 0.3, null, "lanczos") });
        var status = (await AskAsync(create, "create", new JsonObject { ["form"] = true })).Json;
        var set = status["form"]!["set"]!;
        Assert.Equal((33, 4.5, "er_sde", true, 2d), (set["steps"]!.GetValue<int>(), set["cfg"]!.GetValue<double>(), set["sampler"]!.GetValue<string>(), set["hires"]!.GetValue<bool>(), set["hiresScale"]!.GetValue<double>()));
        Assert.Equal(("", ""), (set["keyTags"]!.GetValue<string>(), set["motion"]!.GetValue<string>()));
        Assert.Equal(CreateHelp.Of("cfg"), status["choices"]!["help"]!["cfg"]!.GetValue<string>());
        Assert.Contains("er_sde", ((JsonArray)status["choices"]!["samplers"]!).Select(s => s!["v"]!.GetValue<string>()));
    });

    /// <summary>届いた値は、範囲に収めて使う。知らないものは使える値に直し、PC のプロンプト・LoRA は変えない。</summary>
    [Fact]
    public void TheFinishingValues_AreKeptInRange() => Run((create, _) =>
    {
        var sent = new JsonObject
        {
            ["for"] = "a.safetensors", ["base"] = "ない系統", ["steps"] = 9999, ["cfg"] = 0.1, ["sampler"] = "er_sde; rm", ["scheduler"] = "karras", ["seed"] = "18446744073709551615", ["width"] = 1001, ["height"] = 700,
            ["hires"] = true, ["hiresScale"] = 9, ["hiresDenoise"] = 0.35, ["presets"] = new JsonArray("ない組", 3), ["clip"] = true, ["negative"] = " blurry ",
        };
        var set = create.ReadSet((JsonObject)JsonNode.Parse(sent.ToJsonString())!); // 端末からは文字の JSON で届く
        Assert.Equal(("illustrious", 150, 1d, "euler", "karras", ulong.MaxValue), (set.BaseModel, set.Steps, set.Cfg, set.Sampler, set.Scheduler, set.Seed!.Value));
        Assert.Equal([1000, 704], set.Size!);
        Assert.Equal(new HiresSpec(4, 0, 0.35, null, "lanczos"), set.Hires);
        Assert.Empty(set.NegativePresets);

        var pc = new GenerateState { Body = "PC の文", Loras = [new LoraSpec("架空.safetensors", 0.8)] };
        PhoneCreate.Take(pc, set);
        Assert.Equal(("PC の文", 1, "a.safetensors", 150, true, "blurry"), (pc.Body, pc.Loras.Count, pc.Checkpoint, pc.Steps, pc.ThenClip, pc.ExtraNegative));
        return Task.CompletedTask;
    });

    /// <summary>プロンプトは、書いているものも、できた絵のものも、名前を付けて PC に残せる。「R18 を出さない」の間は一覧に出さない。</summary>
    [Fact]
    public void Prompts_AreKeptAndListed() => Run(async (create, hub) =>
    {
        Assert.Equal(409, (await AskAsync(create, "create-keep", new JsonObject { ["name"] = " ", ["text"] = "lighthouse" })).Status);
        Assert.Equal(409, (await AskAsync(create, "create-keep", new JsonObject { ["name"] = "空", ["text"] = " " })).Status);
        Assert.Equal(200, (await AskAsync(create, "create-keep", new JsonObject { ["name"] = "灯台", ["text"] = " lighthouse, night ", ["base"] = "z_image" })).Status);
        var made = ((JsonArray)(await AskAsync(create, "create-results")).Json["items"]!)[0]!;
        Assert.Equal(200, (await AskAsync(create, "create-keep", new JsonObject { ["name"] = "できた絵", ["id"] = made["id"]!.GetValue<string>() })).Status);
        Assert.Equal(409, (await AskAsync(create, "create-keep", new JsonObject { ["name"] = "隠れた絵", ["id"] = made["id"]!.GetValue<string>() }, hideR18: true)).Status);

        var kept = hub.Store.Recipes();
        Assert.Equal(("lighthouse, night", "z_image"), kept.Where(r => r.Name == "灯台").Select(r => (r.Body, r.BaseModel)).Single());
        Assert.Equal(made["prompt"]!.GetValue<string>().Trim(), kept.Single(r => r.Name == "できた絵").Body);
        var listed = (JsonArray)(await AskAsync(create, "create-recipes")).Json["items"]!;
        Assert.Contains("灯台", listed.Select(r => r!["name"]!.GetValue<string>()));
        Assert.Empty((JsonArray)(await AskAsync(create, "create-recipes", hideR18: true)).Json["items"]!);
        await AskAsync(create, "create-recipes", new JsonObject { ["use"] = kept.Single(r => r.Name == "灯台").Id });
        Assert.Equal(1, hub.Store.Recipes().Single(r => r.Name == "灯台").Uses);
    });

    /// <summary>準備（プロンプトを考えるなど）の途中でも止められる。止めたあとは、失敗とは出さず、すぐ次を頼める。</summary>
    [Fact]
    public void ThePreparation_CanBeStopped() => Run(async (create, hub) =>
    {
        var asked = new TaskCompletionSource();
        hub.FakeEngine = async (cmd, _, cancel) =>
        {
            if (cmd == "llm_draft")
            {
                asked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancel);
            }
            return null;
        };
        var model = (await create.ModelsAsync()).First(m => m is { Kind: "Checkpoint", Archived: false });
        hub.SaveUi("generate", new GenerateState { Checkpoint = model.Name });
        var form = new JsonObject { ["text"] = "夜の灯台", ["tags"] = false, ["checkpoint"] = model.Name, ["count"] = 1L };
        Assert.Equal(200, (await AskAsync(create, "create-start", form)).Status);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(create.IsWorking);
        var stopped = await AskAsync(create, "create-stop");
        Assert.Equal((200, "生成の準備をやめました"), (stopped.Status, stopped.Json["message"]!.GetValue<string>()));
        for (var i = 0; i < 200 && create.IsWorking; i++)
            await Task.Delay(10);
        var status = (await AskAsync(create, "create")).Json;
        Assert.Equal((false, ""), (status["run"]!["active"]!.GetValue<bool>(), status["problem"]!.GetValue<string>()));
        Assert.Equal(409, (await AskAsync(create, "create-stop")).Status);
    });

    /// <summary>前の失敗の知らせは、次の生成が始まったら消える（それまでは、PC で生成し直してうまくいっても「できませんでした」のまま）。</summary>
    [Fact]
    public void AnOldFailure_IsForgotten_WhenTheNextRunStarts() => Run(async (create, hub) =>
    {
        hub.FakeEngine = (_, _, _) => throw new MediaShelf.Creating.EngineException("架空の理由");
        var form = new JsonObject { ["text"] = "lighthouse", ["tags"] = true, ["checkpoint"] = "ない架空のモデル.safetensors", ["count"] = 1L };
        await AskAsync(create, "create-start", form);
        for (var i = 0; i < 200 && create.IsWorking; i++)
            await Task.Delay(10);
        Assert.Contains("見つかりません", (await AskAsync(create, "create")).Json["problem"]!.GetValue<string>());
        hub.Run.Reset(1, 5, clip: false, explore: false);
        Assert.Equal("", (await AskAsync(create, "create")).Json["problem"]!.GetValue<string>());
        hub.Run.Phase = RunPhase.Done;
        Assert.Equal("", (await AskAsync(create, "create")).Json["problem"]!.GetValue<string>());
    });

    /// <summary>頼む内容は、PC の前回の設定にスマホで決めたものを重ねたもの。モデルが PC になければ始めない。</summary>
    [Fact]
    public void AnUnknownModel_IsRefused() => Run(async (create, _) =>
        await Assert.ThrowsAsync<MediaShelf.Creating.EngineException>(() => create.RequestAsync(new PhoneForm { Text = "lighthouse", Tags = true, Checkpoint = "ない架空のモデル.safetensors", Count = 1 })));
}
