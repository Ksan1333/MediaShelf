using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaShelf.App.Remote;
using MediaShelf.Creating;
using MediaShelf.Remote.Desk;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>ほかのアプリが頼んだ中身のうち、PC の前回の設定に重ねないもの。</summary>
internal sealed record AppAsk(ulong? Seed, IReadOnlyList<LoraSpec> Loras);

/// <summary>
/// ほかのアプリ（Deneb など）からの生成の依頼（2026-12-19。受け口は MediaShelf.Remote の AppDoor）。
/// 生成の予約に入れ、受け付けの番号を先に返す。進み具合と画像の場所は、頼んだアプリが聞きに来る。
/// できた画像は生成結果に入れず、アプリごとに分けて置き、7 日で消す。画面のスレッドで使う。
/// </summary>
internal sealed partial class AppRequests(CreateHub hub, PhoneCreate create)
{
    internal const int MaxCount = 4, MaxPreparing = 8;

    /// <summary>予約に入れるまでの様子（予約に入れたあとは、生成の記録にある）。</summary>
    private sealed class Preparing
    {
        public string Step { get; set; } = "準備をしています";
        public string Problem { get; set; } = "";
        public bool Cancelled { get; set; }
        public bool Finished => Cancelled || Problem.Length > 0;
    }

    private readonly Dictionary<string, Preparing> _preparing = [];
    private Task _line = Task.CompletedTask;

    public bool IsWorking => _preparing.Values.Any(p => !p.Finished);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9 _-]{0,39}$")]
    private static partial Regex AppName();

    [GeneratedRegex(@"__[^\s_][^_]*__")]
    private static partial Regex Wildcard();

    public async Task<DeskReply?> AnswerAsync(DeskRequest request) => request.Op switch
    {
        "create-app-start" => Start(request.Args),
        "create-app-state" => await StateAsync(Text(request.Args, "id")),
        "create-app-cancel" => await CancelAsync(Text(request.Args, "id")),
        "create-app-models" => await ModelsAsync(),
        _ => null,
    };

    private static string Text(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";

    /// <summary>数。書いていなければ fallback、数でなければ NaN。</summary>
    private static double Number(JsonObject args, string key, double fallback) =>
        args[key] is not { } v ? fallback : v.GetValueKind() == JsonValueKind.Number && double.TryParse(v.ToJsonString(), CultureInfo.InvariantCulture, out var n) ? n : double.NaN;

    // ---- 受け付ける ----

    private DeskReply Start(JsonObject args)
    {
        if (create.NotReady is { Length: > 0 } why)
            return DeskChannel.Refuse(why);
        var (app, prompt, words) = (Text(args, "app"), Text(args, "prompt"), Text(args, "request"));
        if (!AppName().IsMatch(app))
            return DeskChannel.Refuse("app（頼むアプリの名前）を、英数字で付けてください", 400);
        if (prompt.Length == 0 == (words.Length == 0))
            return DeskChannel.Refuse("prompt（英語のプロンプト）か request（作りたい絵の説明）の、どちらか 1 つを付けてください", 400);
        if (prompt.Length == 0 && !hub.HasLlm)
            return DeskChannel.Refuse("説明からプロンプトを考えるには、PC の設定の「作る」でローカルLLMを選んでください。prompt なら、なくても頼めます");
        if (Number(args, "count", 1) is not (>= 1 and <= MaxCount and var count) || count != Math.Floor(count))
            return DeskChannel.Refuse($"count（枚数）は 1〜{MaxCount} にしてください", 400);
        ulong? seed = null;
        if (args["seed"] is JsonValue given)
        {
            if (!ulong.TryParse(given.ToJsonString(), CultureInfo.InvariantCulture, out var s))
                return DeskChannel.Refuse("seed は 0 以上の整数にしてください", 400);
            seed = s;
        }
        List<LoraSpec> loras = [];
        foreach (var item in args["loras"] as JsonArray ?? [])
        {
            if (item is not JsonObject lora || Text(lora, "name") is not { Length: > 0 } name || Number(lora, "strength", 1) is not (>= -2 and <= 2 and var strength))
                return DeskChannel.Refuse("loras は { name, strength（-2〜2） } の並びにしてください", 400);
            loras.Add(new LoraSpec(name, strength));
        }
        var text = prompt.Length > 0 ? prompt : words;
        if (Wildcard().IsMatch(text) || PromptTags.Variables(text).Any())
            return DeskChannel.Refuse("ワイルドカード（__名前__）と変数（{名前}）は使えません", 400); // あとから入る言葉を確かめられない
        if (Minor(string.Join('\n', loras.Select(l => l.Name).Append(text))) is { } refused)
            return DeskChannel.Refuse(refused, 422);
        if (_preparing.Values.Count(p => !p.Finished) >= MaxPreparing)
            return DeskChannel.Refuse("前の依頼の準備が続いています。少し待ってから頼んでください", 429);

        var form = new PhoneForm
        {
            Text = text, Tags = prompt.Length > 0, Checkpoint = Text(args, "model"), Count = (int)count,
            Orientation = Text(args, "orientation") is "landscape" or "square" ? Text(args, "orientation") : "portrait",
            Gate = Text(args, "quality") is "strict" or "lenient" ? Text(args, "quality") : "standard",
        };
        var id = Guid.NewGuid().ToString("N");
        var preparing = _preparing[id] = new Preparing();
        _line = MakeAsync(_line, id, app, form, new AppAsk(seed, loras), preparing);
        return new DeskReply(200, new JsonObject { ["id"] = id });
    }

    private static string? Minor(string text) =>
        MinorTerms.Hits(text) is { Count: > 0 } hits ? $"未成年を示す言葉があるので受けられません（{string.Join("・", hits.Select(h => $"「{h}」"))}）" : null;

    private async Task MakeAsync(Task before, string id, string app, PhoneForm form, AppAsk ask, Preparing preparing)
    {
        await before; // 1 つずつ準備する（ローカル LLM と ComfyUI の起動が重ならないように）。前のつまずきは、その中で受け止めてある
        try
        {
            if (preparing.Cancelled)
                return;
            var (request, checkpoint) = await create.RequestAsync(form, step => preparing.Step = step, ask);
            if (Minor(string.Join('\n', request.Variables.Values.Append(request.Params.Positive))) is { } refused) // LLM が考えた文・LoRA のトリガー語も確かめる
                throw new EngineException(refused);
            preparing.Step = "ComfyUI を起動しています";
            await hub.EnsureComfyAsync();
            request = await ImageForm.FillPartsAsync(hub, request, checkpoint, null, CancellationToken.None);
            if (preparing.Cancelled)
                return;
            preparing.Step = "予約に入れています";
            if (await hub.EnqueueAsync(request with { App = new AppJob(app, id) }, $"{app}：{(form.Text.Length > 40 ? form.Text[..40] + "…" : form.Text)}", null) is { } error)
                throw new EngineException(error);
            if (preparing.Cancelled)
                await CancelQueuedAsync(id);
            _preparing.Remove(id);
        }
        catch (Exception e) when (e is EngineException or IOException or SqliteException or KilnSettingsBrokenException)
        {
            preparing.Problem = e.Message;
        }
    }

    // ---- 様子 ----

    private static DeskReply Unknown => DeskChannel.Refuse("その依頼はありません（7 日たつと消えます）", 404);

    private async Task<KilnAppJob?> JobAsync(string id) => hub.IsReady ? await Task.Run(() =>
    {
        try { return hub.Store.AppJob(id); }
        catch (SqliteException) { return null; }
    }) : null;

    private async Task<DeskReply> StateAsync(string id)
    {
        if (_preparing.TryGetValue(id, out var preparing))
            return State(preparing.Cancelled ? "cancelled" : preparing.Problem.Length > 0 ? "failed" : "preparing", preparing.Finished ? preparing.Problem : preparing.Step, null);
        if (await JobAsync(id) is not { } job)
            return Unknown;
        var (state, message) = Judge(job, hub.Run, hub.Store.QueuePaused);
        return State(state, message, job);
    }

    /// <summary>予約・生成の記録から、頼んだアプリに返す様子を決める。</summary>
    internal static (string State, string Message) Judge(KilnAppJob job, RunProgress run, bool queuePaused) => job switch
    {
        { QueueStatus: "pending" } => ("queued", queuePaused ? "PC で生成の予約を止めています" : $"順番を待っています（前に {job.Ahead} 件）"),
        { RunId: null, QueueStatus: null } => ("cancelled", ""),
        { RunId: null } or { QueueStatus: "interrupted" } => ("failed", job.Message ?? job.QueueMessage ?? "途中で止まりました"),
        { RunStatus: "running", QueueStatus: "running" } when run.RunId == job.RunId && run.Phase == RunPhase.Cooling => ("waiting", run.Message), // GPU の空き待ち・冷めるのを待っている
        { RunStatus: "running", QueueStatus: "running" } => ("running", run.RunId == job.RunId ? run.StepText : ""),
        { RunStatus: "cancelled" } => ("cancelled", ""),
        { RunStatus: "done" } or { RunStatus: "gave_up", Images.Count: > 0 } => ("done", ""),
        { RunStatus: "gave_up" } => ("failed", "品質の確かめを通る絵ができませんでした"),
        _ => ("failed", job.Message ?? "生成が途中で止まりました"),
    };

    private static DeskReply State(string state, string message, KilnAppJob? job) => new(200, new JsonObject
    {
        ["state"] = state, ["message"] = message, ["done"] = job?.Images.Count ?? 0, ["target"] = job?.Target ?? 0,
        ["images"] = new JsonArray([.. (job?.Images ?? []).Where(i => File.Exists(i.Path)).Select(i => (JsonNode)new JsonObject
        {
            ["path"] = i.Path, ["width"] = i.Width, ["height"] = i.Height, ["seed"] = i.Seed,
        })]),
    });

    // ---- やめる・選べるもの ----

    private async Task<DeskReply> CancelAsync(string id)
    {
        if (_preparing.TryGetValue(id, out var preparing))
            preparing.Cancelled |= !preparing.Finished;
        else if (await JobAsync(id) is not { } job)
            return Unknown;
        else if (job.QueueStatus == "pending")
            await CancelQueuedAsync(id);
        else if (job.RunStatus == "running" && hub.Run.RunId == job.RunId)
            await hub.CancelRunAsync();
        return await StateAsync(id);
    }

    private async Task CancelQueuedAsync(string id)
    {
        if (await JobAsync(id) is { QueueStatus: "pending" } job)
            await hub.TryAsync(() => hub.CallAsync("cancel_queued", new { id = job.QueueId }));
        hub.RefreshQueue();
    }

    private async Task<DeskReply> ModelsAsync()
    {
        var models = await create.ModelsAsync();
        JsonArray List(string kind) => new([.. models.Where(m => m.Kind == kind && !m.Archived).Select(m => (JsonNode)new JsonObject { ["name"] = m.Name, ["title"] = m.Title, ["base"] = m.BaseModel })]);
        return new DeskReply(200, new JsonObject { ["why"] = create.NotReady, ["llm"] = hub.HasLlm, ["models"] = List("Checkpoint"), ["loras"] = List("LORA") });
    }
}
