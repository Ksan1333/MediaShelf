using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using MediaShelf.App.Remote;
using MediaShelf.Collecting;
using MediaShelf.Creating;
using MediaShelf.Remote.Desk;
using Microsoft.Data.Sqlite;

namespace MediaShelf.App.Create;

/// <summary>スマホの「作る」の欄の前回の値（create.json の phone。PC の生成の画面の欄には触れない）。</summary>
internal sealed class PhoneForm
{
    public string Text { get; set; } = "";
    /// <summary>文ではなく、英語のタグ（プロンプト）をそのまま書いた。</summary>
    public bool Tags { get; set; }
    public string Checkpoint { get; set; } = "";
    public string Orientation { get; set; } = "portrait";
    public int Count { get; set; }
    public string Gate { get; set; } = "standard";
    /// <summary>PC の生成の画面で選んでいる LoRA も使う。</summary>
    public bool Loras { get; set; } = true;
    /// <summary>生成の点で決めたもの（null なら PC の生成の画面の前回の設定。Checkpoint は、ステップ数などの値がどのモデルのものか）。</summary>
    public GenerateState? Set { get; set; }
}

/// <summary>
/// スマホ（MediaShelf Go）からの「作る」（2026-12-17 ユーザー希望「集めるや作るは PC の中で実行する形式で、その結果をスマホに送る」）。
/// スマホで決めるのは、作りたい絵・モデル・向き・枚数・品質と、生成の点の値（2026-12-22 ユーザー「GOからも同じ操作ができるようにしてほしい」）。
/// 値の初めは PC の生成の画面の前回の設定で、PC の欄は変えない。PC に確認の窓は出さない。
/// 準備（プロンプトを考える・ComfyUI の起動）は長いので、返事は先に返し、進み具合はスマホが聞きに来る。画面のスレッドで使う。
/// </summary>
internal sealed partial class PhoneCreate(CreateHub hub)
{
    internal const string ImagePrefix = "gen:", ClipPrefix = "clip:";
    private const int PageSize = 60;

    private string _step = "", _problem = "";
    /// <summary><see cref="_problem"/> を知らせたときの、始めた生成の数。そのあとに次の生成が始まれば、前の失敗は出さない。</summary>
    private int _problemAt;
    private CancellationTokenSource? _making;

    /// <summary>頼まれた生成の準備をしている。</summary>
    public bool IsWorking => _step.Length > 0;

    /// <summary>「生成作品」としてライブラリに入れたファイルか（仕分けに出さない）。</summary>
    public Func<string, bool> IsInLibrary { get; init; } = _ => false;

    public static bool IsMade(string id) => id.StartsWith(ImagePrefix, StringComparison.Ordinal) || id.StartsWith(ClipPrefix, StringComparison.Ordinal);

    public async Task<DeskReply?> AnswerAsync(DeskRequest request) => request.Op switch
    {
        "create" => Answer(await StatusAsync(Flag(request.Args, "form") == true, request.HideR18)),
        "create-start" => Start(request.Args),
        "create-stop" => await StopAsync(),
        "create-results" => Answer(await ResultsAsync(request.Args, request.HideR18)),
        "create-judge" => await JudgeAsync(request.Args, request.HideR18),
        "create-fit" => await FitAsync(request.Args),
        "create-recipes" => Recipes(request.Args, request.HideR18),
        "create-keep" => await KeepAsync(request.Args, request.HideR18),
        _ => null,
    };

    private static DeskReply Answer(JsonObject json) => new(200, json);

    private static string Text(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool? Flag(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<bool>(out var on) ? on : null;

    private static long Number(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;

    /// <summary>生成できない理由（PC の「作る」で準備が要る）。できるなら空。</summary>
    internal string NotReady => SetupPanel.IsNeeded(hub) ? "PC の MediaShelf の「作る › 生成」で、はじめの準備をすると使えます" : "";

    // ---- 様子 ----

    private async Task<JsonObject> StatusAsync(bool withForm, bool hideR18)
    {
        var run = hub.Run;
        if (run.Starts != _problemAt)
            _problem = "";
        var json = new JsonObject
        {
            ["why"] = NotReady, ["llm"] = hub.HasLlm, ["hidden"] = hideR18, ["problem"] = _problem.Length == 0 && run.Phase == RunPhase.Failed ? run.Message : _problem, ["queue"] = hub.QueueCount,
            ["run"] = new JsonObject
            {
                ["active"] = IsWorking || run.IsActive, ["title"] = IsWorking ? "生成の準備をしています" : run.Title, ["step"] = IsWorking ? _step : run.StepText,
                ["message"] = run.Message, ["fraction"] = IsWorking ? 0 : Math.Round(run.Fraction, 1), ["adopted"] = run.Adopted, ["target"] = run.Target, ["clip"] = run.IsClip,
                ["shown"] = IsWorking || run.IsShown,
            },
        };
        if (!withForm)
            return json;
        var form = FormOf();
        var pc = hub.Ui<GenerateState>("generate") ?? new GenerateState();
        var models = await ModelsAsync();
        var checkpoints = models.Where(m => m is { Kind: "Checkpoint", Archived: false }).ToList();
        var now = checkpoints.FirstOrDefault(m => FormParts.SameName(m.Name, form.Checkpoint)) ?? checkpoints.FirstOrDefault(m => FormParts.SameName(m.Name, pc.Checkpoint)) ?? checkpoints.FirstOrDefault();
        json["models"] = new JsonArray([.. checkpoints.Select(m => (JsonNode)new JsonObject { ["name"] = m.Name, ["title"] = m.Title })]);
        json["form"] = new JsonObject
        {
            ["text"] = form.Text, ["tags"] = form.Tags || !hub.HasLlm, ["checkpoint"] = now?.Name ?? "", ["orientation"] = form.Orientation,
            ["count"] = form.Count > 0 ? form.Count : hub.Setting("default_target", 4), ["gate"] = form.Gate, ["useLoras"] = form.Loras,
            ["loras"] = new JsonArray([.. pc.Loras.Select(l => (JsonNode)CreatePages.Short(l.Name))]),
            ["set"] = SetJson(form.Set ?? FromPc(pc), checkpoints), ["pcSet"] = SetJson(FromPc(pc), checkpoints),
        };
        json["choices"] = ChoicesJson(models);
        return json;
    }

    private PhoneForm FormOf() => hub.Ui<PhoneForm>("phone") ?? new PhoneForm { Gate = hub.Ui<string>("gate") ?? "standard", Count = hub.Ui<int?>("count") ?? 0 };

    internal async Task<List<LocalModel>> ModelsAsync() => await Task.Run(() =>
    {
        try { return hub.IsReady ? hub.Models.List() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException or KilnSettingsBrokenException) { return []; }
    });

    // ---- 始める・止める ----

    private DeskReply Start(JsonObject args)
    {
        if (NotReady is { Length: > 0 } why)
            return DeskChannel.Refuse(why);
        if (IsWorking)
            return DeskChannel.Refuse("前に頼んだ生成の準備をしています。少し待ってから、もう一度押してください");
        var form = new PhoneForm
        {
            Text = Text(args, "text").Trim(), Tags = Flag(args, "tags") == true, Checkpoint = Text(args, "checkpoint"),
            Orientation = Text(args, "orientation") is "landscape" or "square" ? Text(args, "orientation") : "portrait",
            Count = (int)Math.Clamp(Number(args, "count"), 1, 50), Gate = Text(args, "gate") is "strict" or "lenient" ? Text(args, "gate") : "standard",
            Loras = Flag(args, "useLoras") != false, Set = args["set"] is JsonObject set ? ReadSet(set) : null,
        };
        if (form.Text.Length == 0)
            return DeskChannel.Refuse("作りたい絵を書いてください");
        if (!form.Tags && !hub.HasLlm)
            return DeskChannel.Refuse("文からプロンプトを考えるには、PC にローカルLLMが必要です。「タグで書く」にすると、なくても生成できます");
        hub.SaveUi("phone", form);
        var queued = hub.Run.IsActive;
        (_problem, _step) = ("", "PC で準備をしています");
        _ = MakeAsync(form);
        return Answer(new JsonObject
        {
            // 端末は、この時刻（PC の時計）よりあとにできた絵を、自分の頼んだものとして受け取る
            ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["message"] = queued ? "PC の予約に入れます。今の生成が終わると始まります" : "PC で生成を始めます",
        });
    }

    private async Task MakeAsync(PhoneForm form)
    {
        using var making = _making = new CancellationTokenSource();
        try
        {
            var (request, checkpoint) = await RequestAsync(form, cancel: making.Token);
            making.Token.ThrowIfCancellationRequested();
            Task<RunRequest> Fill(RunRequest r, CancellationToken cancel) => ImageForm.FillPartsAsync(hub, r, checkpoint, null, cancel);
            if (hub.Run.IsActive)
            {
                _step = "予約に入れています";
                if (await hub.EnqueueAsync(await Fill(request, making.Token), form.Text.Length > 40 ? form.Text.Cut(40) + "…" : form.Text, null) is { } refused)
                    (_problem, _problemAt) = (refused, hub.Run.Starts);
                return;
            }
            var starting = hub.StartRunAsync(request, Fill);
            _step = ""; // ここからの様子は hub.Run にある
            await starting; // 始められなければ、理由は hub.Run に残る
        }
        catch (OperationCanceledException) when (making.IsCancellationRequested) { } // 端末から「止める」を押した
        catch (Exception e) // どんな理由でも、端末に知らせる
        {
            (_problem, _problemAt) = (e.Message, hub.Run.Starts);
        }
        finally
        {
            (_step, _making) = ("", null);
        }
    }

    /// <summary>
    /// PC の前回の設定に、スマホ（ask があれば、ほかのアプリ）で決めたものを重ねて、頼む内容を作る。ほかのアプリの依頼では、
    /// モデルを書かなければ PC で選んでいるモデルを使い、LoRA は書かれたものだけを使う。
    /// </summary>
    internal async Task<(RunRequest Request, string Checkpoint)> RequestAsync(PhoneForm form, Action<string>? step = null, AppAsk? ask = null, CancellationToken cancel = default)
    {
        step ??= s => _step = s;
        var models = await ModelsAsync();
        LocalModel? Find(string kind, string name) => models.FirstOrDefault(m => m.Kind == kind && !m.Archived && FormParts.SameName(m.Name, name));
        var state = ImageForm.Copy(hub.Ui<GenerateState>("generate") ?? new GenerateState());
        var model = Find("Checkpoint", ask is not null && form.Checkpoint.Length == 0 ? state.Checkpoint : form.Checkpoint) ?? throw new EngineException("選んだモデルが PC に見つかりません。モデルを選び直してください");
        if (ask?.Loras.FirstOrDefault(l => Find("LORA", l.Name) is null) is { } missing)
            throw new EngineException($"LoRA「{missing.Name}」が PC に見つかりません");
        if (form.Set is { } picked)
            Take(state, picked);
        (state.Orientation, state.Size, state.Seed) = (form.Orientation, form.Set?.Size, form.Set?.Seed);
        if (!FormParts.SameName(state.Checkpoint, model.Name))
        {
            step("モデルに合う設定を調べています");
            state.Checkpoint = model.Name;
            var r = await ImageForm.RecommendAsync(hub, state, model.Name, model);
            (state.BaseModel, state.Steps, state.Cfg, state.Sampler, state.Scheduler, state.Size) = (r.BaseModel, r.Steps, r.Cfg, r.Sampler, r.Scheduler, null);
        }
        // モデルに合わない・PC にない LoRA は使わない
        var loras = ask is not null ? [.. ask.Loras.Select(l => l with { Name = Find("LORA", l.Name)!.Name })] : form.Loras ? state.Loras.Where(l => Find("LORA", l.Name) is { } found && ModelFamilies.Fits(model.Family, found.Family)).ToList() : [];
        var body = form.Text;
        if (!form.Tags)
        {
            step("プロンプトを考えています（ローカルLLM）");
            body = (await hub.CallAsync<Draft>("llm_draft", new { request = form.Text, baseModel = state.BaseModel }, cancel)).Body;
        }
        foreach (var l in loras)
            body = PromptText.Add(body, ImageForm.HeadsOf(hub, Find("LORA", l.Name), l.Name));
        step("生成の準備をしています");
        var composed = await hub.CallAsync<Composed>("compose_prompt", new { body, baseModel = state.BaseModel, extraNegative = ImageForm.ExtraNegativeOf(hub, state) }, cancel);
        var (width, height) = state.SizeFor(img2img: false);
        return (new RunRequest
        {
            Params = new GenParams
            {
                Positive = composed.Positive, Negative = state.OwnNegative.Trim() is { Length: > 0 } own ? own : composed.Negative, Steps = state.Steps, Cfg = state.Cfg,
                SamplerName = state.Sampler, Scheduler = state.Scheduler, Width = width, Height = height, Checkpoint = ImageForm.ComfyName(model.Name),
                Loras = [.. loras.Select(l => l with { Name = ImageForm.ComfyName(l.Name) })], ClipSkip = state.ClipSkip > 1 ? state.ClipSkip : null, Hires = state.Hires,
            },
            Target = form.Count, MaxAttempts = form.Count * Math.Max(1, hub.Setting("attempts_factor", 5)), Gate = form.Gate,
            Variables = PromptTags.Variables(body).ToDictionary(v => v, v => state.Variables.GetValueOrDefault(v, "")), WorkflowId = state.WorkflowId, Upscale = ask is null && state.Upscale, FixedSeed = ask?.Seed ?? state.Seed,
            // 必ず写っていてほしいもの・動画は、絵ごとに決めるもの。スマホで決めたときだけ使う（PC の前回の絵のものは使わない）
            KeyTags = form.Set is null ? [] : PromptText.Tags(state.KeyTags), Rokuro = form.Set is not null && state.ThenClip ? new AfterFire(state.ClipTier, 1, state.ClipMotion.Trim(), false) : null,
        }, model.Name);
    }

    private async Task<DeskReply> StopAsync()
    {
        if (IsWorking && _making is { } making)
        {
            // プロンプトを考える・モデルを調べる途中でもやめられる（ローカル LLM の読み込みは何分もかかることがある）
            await making.CancelAsync();
            return Answer(new JsonObject { ["message"] = "生成の準備をやめました" });
        }
        if (!hub.Run.IsActive)
            return DeskChannel.Refuse("今は生成していません");
        await hub.CancelRunAsync();
        return Answer(new JsonObject { ["message"] = "PC の生成を止めました" });
    }

    // ---- できたもの ----

    /// <summary>採用された絵と動画（新しい順）。since なら、その時刻（Unix 秒）からあとのものだけ。ids なら、そのものだけ。</summary>
    private async Task<JsonObject> ResultsAsync(JsonObject args, bool hideR18)
    {
        // 生成したものには年齢区分がないので、「R18 を出さない」の間は 1 つも出さない
        if (hideR18 || !hub.IsReady)
            return new JsonObject { ["total"] = 0, ["offset"] = 0, ["items"] = new JsonArray(), ["hidden"] = hideR18 };
        var (since, offset, clips) = (Number(args, "since"), (int)Math.Max(0, Number(args, "offset")), Text(args, "kind") == "clip");
        var ids = args["ids"] is JsonArray list ? list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(IsMade).Take(200).ToList() : [];
        return await Task.Run(() =>
        {
            List<Func<JsonObject?>> found = []; // ファイルを調べるのは、返す分だけ
            if (ids.Count > 0)
                found.AddRange(ids.Select<string, Func<JsonObject?>>(id => () => Find(id)));
            else if (Flag(args, "unrated") == true)
                found.AddRange(ResultJudge.Waiting(hub.Store, IsInLibrary).Select<KilnImage, Func<JsonObject?>>(i => () => Item(i)));
            else
            {
                if (!clips)
                    found.AddRange(hub.Store.Out(new OutFilter(OutTab.Adopted), 2000).Select(o => o.Image).OfType<KilnImage>().Where(i => i.CreatedAt >= since).Select<KilnImage, Func<JsonObject?>>(i => () => Item(i)));
                if (clips || since > 0)
                    found.AddRange(hub.Store.Clips().Where(c => c.CreatedAt >= since).Select<KilnClip, Func<JsonObject?>>(c => () => Item(c)));
            }
            List<JsonObject> page = [.. found.Skip(offset).Take(ids.Count > 0 ? 200 : PageSize).Select(make => make()).OfType<JsonObject>()];
            var json = new JsonObject { ["total"] = ids.Count > 0 ? page.Count : found.Count, ["offset"] = offset, ["items"] = new JsonArray([.. page]) };
            if (ids.Count == 0 && !clips && since == 0)
                json["unrated"] = ResultJudge.Waiting(hub.Store, IsInLibrary).Count; // 一覧の上の「仕分ける」に出す
            return json;
        });
    }

    /// <summary>1 枚に評価を付ける（仕分け。level は <see cref="ResultJudge.Levels"/> の Id か undo）。</summary>
    private async Task<DeskReply> JudgeAsync(JsonObject args, bool hideR18)
    {
        var id = Text(args, "id");
        if (hideR18 || !hub.IsReady || !id.StartsWith(ImagePrefix, StringComparison.Ordinal) || !long.TryParse(id[ImagePrefix.Length..], out var number))
            return DeskChannel.Refuse("この絵には付けられません");
        var level = Text(args, "level");
        if (!await Task.Run(() => hub.Store.Image(number) is not null && ResultJudge.Apply(hub.Store, number, level)))
            return DeskChannel.Refuse("この絵の記録が見つかりません");
        hub.RaiseResults();
        GoodPrompts.Rated(hub, [number], ResultJudge.RatingOf(level));
        return Answer([]);
    }

    private JsonObject? Find(string id) =>
        !long.TryParse(id[(id.IndexOf(':') + 1)..], out var number) ? null
        : id.StartsWith(ImagePrefix, StringComparison.Ordinal) ? hub.Store.Image(number) is { Adopted: true } image ? Item(image) : null
        : hub.Store.Clips().FirstOrDefault(c => c.Id == number) is { } clip ? Item(clip) : null;

    private static JsonObject Item(KilnImage i) => Item(ImagePrefix + i.Id, "image", i.Path, i.CreatedAt, CreatePages.Short(i.Checkpoint), i.Positive);

    private static JsonObject Item(KilnClip c) => Item(ClipPrefix + c.Id, "video", c.Path, c.CreatedAt, CreatePages.Short(c.Model), c.Motion);

    private static JsonObject Item(string id, string kind, string path, long at, string model, string prompt) => new()
    {
        ["id"] = id, ["kind"] = kind, ["single"] = true, ["place"] = File.Exists(path) ? path : null, // 実際の場所は、サーバーが番号に替える
        ["title"] = DateTimeOffset.FromUnixTimeSeconds(at).ToLocalTime().ToString("M月d日 H:mm", System.Globalization.CultureInfo.InvariantCulture), ["author"] = model,
        ["name"] = Path.GetFileNameWithoutExtension(path), ["ext"] = Path.GetExtension(path).TrimStart('.').ToLowerInvariant(),
        ["size"] = new FileInfo(path) is { Exists: true } file ? file.Length : 0, ["added"] = DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime.ToString("O"), ["at"] = at,
        ["prompt"] = prompt, ["v"] = at.ToString("x"),
    };

    /// <summary>できたものの小さな絵（裏で呼ぶ。large なら、仕分けで画面いっぱいに出す大きさ）。なければ null。</summary>
    public byte[]? Thumbnail(string id, bool hideR18, bool large = false)
    {
        if (hideR18 || !hub.IsReady || !long.TryParse(id[(id.IndexOf(':') + 1)..], out var number))
            return null;
        try
        {
            var path = id.StartsWith(ImagePrefix, StringComparison.Ordinal) ? hub.Store.Image(number) is { Adopted: true } image ? image.Path : null
                : hub.Store.Clips().FirstOrDefault(c => c.Id == number)?.Thumb;
            if (path is null || !File.Exists(path))
                return null;
            var picture = new BitmapImage();
            picture.BeginInit();
            (picture.UriSource, picture.DecodePixelWidth, picture.CacheOption) = (new Uri(path), large ? 1080 : 400, BitmapCacheOption.OnLoad);
            picture.EndInit();
            var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
            encoder.Frames.Add(BitmapFrame.Create(picture));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }
        catch (Exception e) when (e is IOException or NotSupportedException or InvalidOperationException or ArgumentException or UnauthorizedAccessException
            or SqliteException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }
}
