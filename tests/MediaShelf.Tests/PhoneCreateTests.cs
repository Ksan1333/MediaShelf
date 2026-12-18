using System.Text.Json.Nodes;
using MediaShelf.App.Create;
using MediaShelf.App.Diagnostics;
using MediaShelf.App.Remote;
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

    /// <summary>頼む内容は、PC の前回の設定にスマホで決めたものを重ねたもの。モデルが PC になければ始めない。</summary>
    [Fact]
    public void AnUnknownModel_IsRefused() => Run(async (create, _) =>
        await Assert.ThrowsAsync<MediaShelf.Creating.EngineException>(() => create.RequestAsync(new PhoneForm { Text = "lighthouse", Tags = true, Checkpoint = "ない架空のモデル.safetensors", Count = 1 })));

    /// <summary>Sunshine は頼まれたときだけ入れ、入れている間に重ねて頼んでも 1 回しか動かさない。できなければ理由を返す。</summary>
    [Fact]
    public async Task Sunshine_IsInstalledOnce_AndTheReasonIsTold()
    {
        var (find, run) = (GameStream.Find, GameStream.Run);
        try
        {
            var (installed, calls, done) = (false, 0, new TaskCompletionSource<int?>());
            GameStream.Find = () => installed;
            GameStream.Run = () => { calls++; return done.Task; };
            Assert.False(GameStream.Answer("game-ready").Json["installing"]!.GetValue<bool>());
            Assert.Equal(0, calls);

            Assert.True(GameStream.Answer("game-install").Json["installing"]!.GetValue<bool>());
            GameStream.Answer("game-install");
            Assert.Equal(1, calls);
            var waiting = GameStream.InstallAsync();
            done.SetResult(1);
            Assert.Contains("Windows の許可", await waiting);
            Assert.Contains("Windows の許可", GameStream.Answer("game-ready").Json["problem"]!.GetValue<string>());

            GameStream.Run = () => { installed = true; return Task.FromResult<int?>(0); };
            Assert.Null(await GameStream.InstallAsync());
            var ready = GameStream.Answer("game-ready").Json;
            Assert.Equal((true, false, ""), (ready["sunshine"]!.GetValue<bool>(), ready["installing"]!.GetValue<bool>(), ready["problem"]!.GetValue<string>()));
        }
        finally
        {
            (GameStream.Find, GameStream.Run) = (find, run);
        }
    }

    /// <summary>ゲームパッドの部品（ViGEmBus）も、頼まれたときだけ 1 回入れる。Sunshine とは別に数える。</summary>
    [Fact]
    public async Task GamepadDriver_IsInstalledOnlyWhenAsked()
    {
        var (find, run, findPad, runPad) = (GameStream.Find, GameStream.Run, GameStream.FindPad, GameStream.RunPad);
        try
        {
            var (pad, calls, sunshineCalls) = (false, 0, 0);
            GameStream.Find = () => true;
            GameStream.Run = () => { sunshineCalls++; return Task.FromResult<int?>(0); };
            GameStream.FindPad = () => pad;
            GameStream.RunPad = () => { calls++; pad = true; return Task.FromResult<int?>(0); };
            Assert.False(GameStream.Answer("game-ready").Json["pad"]!.GetValue<bool>());
            Assert.Equal(0, calls);
            GameStream.Answer("game-pad-install");
            Assert.Null(await GameStream.InstallPadAsync());
            Assert.Equal((1, 0), (calls, sunshineCalls));
            var ready = GameStream.Answer("game-ready").Json;
            Assert.Equal((true, false, ""), (ready["pad"]!.GetValue<bool>(), ready["padInstalling"]!.GetValue<bool>(), ready["padProblem"]!.GetValue<string>()));
        }
        finally
        {
            (GameStream.Find, GameStream.Run, GameStream.FindPad, GameStream.RunPad) = (find, run, findPad, runPad);
        }
    }
}
