using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>Hugging Face から入れられるもの（engine の PartFile）。</summary>
public sealed record PartFile(string Repo, string Path, string File, string Kind, long? Size, string? Sha256, string? License);

/// <summary>モデルと別に読み込むもの（テキストエンコーダー・VAE）の調べ（engine の model_parts）。</summary>
public sealed record PartsInfo(bool Inspected, bool NeedsTextEncoder, bool NeedsVae, string? Family, string ClipType, string[] TextEncoders, string[] Vaes, string? SuggestTextEncoder, string? SuggestVae, PartFile[] Downloads,
    string? BaseModel = null, string? NeedsComfy = null, string? ComfyVersion = null, string? ComfyFix = null);

// 生成エンジンに渡す形を作る・プロンプトを考える・確かめる
internal sealed partial class ImageForm
{
    private Composed? _composed;

    private string[] ExtraNegative => ExtraNegativeOf(_hub, State);

    internal static string[] ExtraNegativeOf(CreateHub hub, GenerateState state) => [.. NegativePresetsOf(hub).Where(p => state.NegativePresets.Contains(p.Name)).Select(p => p.Tags), .. state.ExtraNegative.Trim() is { Length: > 0 } own ? (string[])[own] : []];

    /// <summary>「作りたい絵」から、ローカル LLM にプロンプトを考えてもらう。失敗したら false（理由は画面に出す）。</summary>
    public async Task<bool> DraftAsync()
    {
        var request = State.Request.Trim();
        if (request.Length == 0 || Busy.Length > 0)
            return false;
        SetBusy("プロンプトを考えています（ローカルLLM）", rewrites: true);
        try
        {
            var d = await _hub.CallAsync<Draft>("llm_draft", new { request, baseModel = State.BaseModel });
            (State.Body, State.DraftedFrom, State.DraftedBody) = (d.Body, request, d.Body);
            _draftNote.Text = d.Note ?? "";
            if (d.Orientation is { Length: > 0 } orientation && orientation != State.Orientation && !State.OrientationPicked && State.Size is null && !IsImg2Img)
            {
                State.Orientation = orientation;
                _draftNote.Text += $"（構図は{orientation switch { "portrait" => "縦長", "landscape" => "横長", _ => "正方形" }}にしました）";
            }
            foreach (var l in ActiveLoras)
                State.Body = PromptText.Add(State.Body, HeadsOf(l.Name));
            State.DraftedBody = State.Body;
            return true;
        }
        catch (EngineException e)
        {
            _draftNote.Text = "プロンプトを考えられませんでした: " + e.Message;
            return false;
        }
        finally
        {
            SetBusy("");
            OnChanged();
        }
    }

    /// <summary>言葉で直す：LLM にプロンプトを直してもらう（直近で除外した理由も渡す）。</summary>
    public async Task<string?> FixAsync(string instruction)
    {
        if (Busy.Length > 0)
            return Busy + "。終わってから、もう一度押してください";
        SetBusy("言葉に合わせて、プロンプトを直しています", rewrites: true);
        try
        {
            var found = await _hub.CallAsync<Draft[]>("llm_revise", new { req = new { mode = "improve", body = State.Body, instruction, issues = _hub.Run.Issues, count = 1 }, baseModel = State.BaseModel });
            if (found is not [var next, ..])
                return "直した案が返ってきませんでした。言い方を変えて試してください";
            var (before, after) = (PromptText.Tags(State.Body), PromptText.Tags(next.Body));
            State.Body = State.DraftedBody = next.Body;
            string Join(IEnumerable<string> tags) => string.Join(", ", tags);
            string[] added = [.. after.Except(before, StringComparer.OrdinalIgnoreCase)], removed = [.. before.Except(after, StringComparer.OrdinalIgnoreCase)];
            _draftNote.Text = $"「{instruction}」に合わせて直しました。" + (added.Length > 0 ? $"足した語：{Join(added)}。" : "") + (removed.Length > 0 ? $"消した語：{Join(removed)}。" : "");
            return null;
        }
        catch (EngineException e) { return "直せませんでした: " + e.Message; }
        finally
        {
            SetBusy("");
            OnChanged();
        }
    }

    /// <summary>頼む内容を作る。やめた・作れなかったら null（理由は error に入れる。自分でやめたときは空）。</summary>
    public async Task<(RunRequest? Request, string Error)> MakeRequestAsync(int target, int maxAttempts, string gate)
    {
        if (State.NeedsDraft && _hub.HasLlm && !await DraftAsync())
            return (null, _draftNote.Text);
        SetBusy("生成の準備をしています");
        try
        {
            var explore = IsExplore ? Explore.State.ToRequest(l => string.Join(", ", HeadsOf(l)), Fits, DateTimeOffset.Now) : null;
            if (!await AskCompatAsync(explore))
                return (null, "");
            var composed = await ComposeAsync();
            var positive = composed.Positive;
            var loras = ActiveLoras.ToList();
            // モデルに合わないので使わない LoRA の言葉は、プロンプトからも外す（使うほうの LoRA と同じ言葉は残す）
            var used = loras.SelectMany(l => HeadsOf(l.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            positive = PromptText.Remove(positive, [.. State.Loras.Where(l => !Fits(l.Name)).SelectMany(l => HeadsOf(l.Name)).Where(t => !used.Contains(t))]);
            if (explore is not null)
            {
                // 候補の LoRA は 1 枚ごとに足すので、いつも使うほうからは外す
                var candidates = explore.LoraGroups.SelectMany(g => g.Loras).ToList();
                loras.RemoveAll(l => candidates.Any(c => FormParts.SameName(c.Name, l.Name)));
                positive = PromptText.Remove(positive, PromptText.Tags(string.Join(",", candidates.Select(c => c.Trigger))));
            }
            var (width, height) = State.SizeFor(IsImg2Img);
            return (new RunRequest
            {
                Params = new GenParams
                {
                    Positive = positive, Negative = State.OwnNegative.Trim() is { Length: > 0 } own ? own : composed.Negative, Steps = State.Steps, Cfg = State.Cfg, SamplerName = State.Sampler, Scheduler = State.Scheduler,
                    Width = width, Height = height, Checkpoint = ComfyName(State.Checkpoint), Loras = [.. loras.Select(l => l with { Name = ComfyName(l.Name) })],
                    ClipSkip = State.ClipSkip > 1 ? State.ClipSkip : null, Hires = State.Hires, InitImage = IsImg2Img ? new InitImageSpec(State.InitImage, State.InitDenoise) : null,
                },
                Target = explore?.Cap ?? target, MaxAttempts = explore?.Cap ?? maxAttempts, Gate = gate, KeyTags = PromptText.Tags(State.KeyTags),
                Variables = PromptTags.Variables(State.Body).ToDictionary(v => v, v => State.Variables.GetValueOrDefault(v, "")),
                FixedSeed = State.Seed, WorkflowId = State.WorkflowId, Upscale = State.Upscale,
                Rokuro = State.ThenClip ? new AfterFire(State.ClipTier, 1, State.ClipMotion.Trim(), false) : null,
                Explore = explore is null ? null : explore with { LoraGroups = [.. explore.LoraGroups.Select(g => g with { Loras = [.. g.Loras.Select(l => l with { Name = ComfyName(l.Name) })] })] },
            }, "");
        }
        catch (Exception e) when (e is EngineException or System.IO.IOException or Microsoft.Data.Sqlite.SqliteException or KilnSettingsBrokenException) { return (null, e.Message); }
        finally { SetBusy(""); }
    }

    /// <summary>ComfyUI の一覧の書き方（Windows では \ 区切り）。</summary>
    internal static string ComfyName(string name) => name.Replace('/', '\\');

    private async Task<Composed> ComposeAsync() =>
        _composed = await _hub.CallAsync<Composed>("compose_prompt", new { body = State.Body, baseModel = State.BaseModel, extraNegative = ExtraNegative });

    private async Task ShowComposedAsync()
    {
        _negative.Text = "生成エンジンに頼んでいます…";
        try
        {
            var c = await ComposeAsync();
            _negative.Text = $"プロンプト：{c.Positive}\n\nネガティブ：{(State.OwnNegative.Trim() is { Length: > 0 } own ? own : c.Negative)}";
        }
        catch (EngineException e) { _negative.Text = e.Message; }
    }

    /// <summary>これまでの結果から、除外されやすい LoRA・相性の悪い組み合わせがあれば、生成する前に確かめる。</summary>
    private async Task<bool> AskCompatAsync(ExploreRequest? explore)
    {
        string[] loras = [.. ActiveLoras.Select(l => ComfyName(l.Name))], candidates = [.. explore?.LoraGroups.SelectMany(g => g.Loras).Select(l => ComfyName(l.Name)) ?? []];
        if (loras.Length + candidates.Length == 0)
            return true;
        var found = await _hub.CallAsync<CheckWarning[]>("lora_compat", new { checkpoint = ComfyName(State.Checkpoint), loras, candidates });
        return found.Length == 0 || _shell.ConfirmCreate("相性の悪いLoRAが入っています。このまま生成しますか？", "これまでに生成した画像では、次の組み合わせが除外されやすくなっていました。", [.. found.Select(w => w.Message)], "このまま生成");
    }

    /// <summary>設定の食い違いを確かめて、プロンプトの下に出す（生成エンジンが動いているときだけ。確かめるためには起動しない）。</summary>
    private async Task CheckAsync()
    {
        if (_hub.Engine.Running is null || State.Body.Trim().Length == 0)
            return;
        var (width, height) = State.SizeFor(IsImg2Img);
        var loras = ActiveLoras.Select(l => (l.Name, Model: Find("LORA", l.Name)))
            .Select(l => new { name = l.Name, baseModel = l.Model?.BaseModel is { Length: > 0 } b ? b : null, triggerWords = PromptText.Heads(l.Model?.Sidecar?.TrainedWords ?? [], "") });
        try
        {
            var found = await _hub.CallAsync<CheckWarning[]>("preflight", new
            {
                input = new
                {
                    baseModel = State.BaseModel, checkpointBase = Find("Checkpoint", State.Checkpoint)?.BaseModel is { Length: > 0 } known ? known : null,
                    positive = State.Body, width, height, steps = State.Steps, cfg = State.Cfg, loras,
                },
            });
            _warnings.Text = string.Join("\n", found.Select(w => w.Message));
        }
        catch (EngineException) { _warnings.Text = ""; } // 確かめられなくても生成はできる
    }

    // ---- 別に読み込むもの（拡散モデルだけのモデル） ----

    private sealed record PartsPick(string Te, string Type, string Vae);

    private static Dictionary<string, PartsPick> PicksOf(CreateHub hub) => hub.Ui<Dictionary<string, PartsPick>>("parts") ?? [];

    /// <summary>ComfyUI につながってから、モデルに要るテキストエンコーダー・VAE を当てはめる。足りなければ、入れ方を画面に出して止める。</summary>
    public Task<RunRequest> FillPartsAsync(RunRequest request, CancellationToken cancel) => FillPartsAsync(_hub, request, State.Checkpoint, ShowParts, cancel);

    internal static async Task<RunRequest> FillPartsAsync(CreateHub hub, RunRequest request, string checkpoint, Action<PartsInfo>? show, CancellationToken cancel)
    {
        var info = await hub.CallAsync<PartsInfo>("model_parts", new { baseUrl = hub.ComfyUrl, checkpoint = request.Params.Checkpoint }, cancel);
        if (info.NeedsComfy is not null)
        {
            show?.Invoke(info);
            throw new EngineException(ComfyUpdate.Note(info) + (info.ComfyFix == "update" ? "PC の「モデル」の下の「ComfyUI を更新する」を押してください" : ""));
        }
        if (!info.Inspected || !info.NeedsTextEncoder && !info.NeedsVae)
            return request;
        show?.Invoke(info);
        var pick = PickOf(hub, checkpoint, info);
        if (info.NeedsTextEncoder && pick.Te.Length == 0 || info.NeedsVae && pick.Vae.Length == 0)
            throw new EngineException("このモデルには、別に読み込むもの（テキストエンコーダー・VAE）が必要です。「モデル」の下の欄で入れるか選んでください");
        return request with { Params = request.Params with { Parts = new ModelParts(info.NeedsTextEncoder ? pick.Te : null, pick.Type, info.NeedsVae ? pick.Vae : null) } };
    }

    private PartsPick PickOf(PartsInfo info) => PickOf(_hub, State.Checkpoint, info);

    private static PartsPick PickOf(CreateHub hub, string checkpoint, PartsInfo info)
    {
        var saved = PicksOf(hub).GetValueOrDefault(CreateHub.LoraKey(checkpoint));
        static string Keep(string[] list, string? value, string? suggested) => value is { Length: > 0 } && list.Contains(value) ? value : suggested ?? "";
        return new PartsPick(Keep(info.TextEncoders, saved?.Te, info.SuggestTextEncoder), info.ClipType, Keep(info.Vaes, saved?.Vae, info.SuggestVae));
    }

    private void ShowParts(PartsInfo? info)
    {
        _partsPanel.Children.Clear();
        if (info is null)
            return;
        if (info.NeedsComfy is not null)
        {
            _parts.Text(_partsPanel, "Warn", ComfyUpdate.Note(info), 12);
            if (info.ComfyFix == "update")
            {
                var update = _parts.Button("ComfyUI を更新する", async () =>
                {
                    if (await ComfyUpdate.UpdateAsync(_shell, _hub))
                        ShowParts(null);
                });
                (update.HorizontalAlignment, update.Margin) = (HorizontalAlignment.Left, new Thickness(0, 8, 0, 0));
                _partsPanel.Children.Add(update);
            }
            return;
        }
        var pick = PickOf(info);
        void Save(PartsPick next)
        {
            var all = PicksOf(_hub);
            all[CreateHub.LoraKey(State.Checkpoint)] = pick = next;
            _hub.SaveUi("parts", all);
        }
        var parts = new FormParts(_owner, () => { });
        parts.Text(_partsPanel, "Sub", "このモデルには、別に読み込むものが必要です。", 12);
        if (info.NeedsTextEncoder)
        {
            parts.Label(_partsPanel, "テキストエンコーダー", 8);
            parts.Pick(_partsPanel, "テキストエンコーダー", () => [.. info.TextEncoders.Select(t => (t, CreatePages.Short(t)))], () => pick.Te, v => Save(pick with { Te = v }), "まだありません");
        }
        if (info.NeedsVae)
        {
            parts.Label(_partsPanel, "VAE", 8);
            parts.Pick(_partsPanel, "VAE", () => [.. info.Vaes.Select(t => (t, CreatePages.Short(t)))], () => pick.Vae, v => Save(pick with { Vae = v }), "まだありません");
        }
        if (info.Downloads.Length == 0)
            return;
        var get = parts.Button($"Hugging Face から入れる（{string.Join("・", info.Downloads.Select(d => d.File))}）", () => _ = DownloadPartsAsync(info.Downloads));
        (get.HorizontalAlignment, get.Margin) = (HorizontalAlignment.Left, new Thickness(0, 8, 0, 0));
        _partsPanel.Children.Add(get);
        if (info.Downloads.Select(d => d.License).FirstOrDefault(l => l?.Contains("非商用") == true) is { } license)
            parts.Text(_partsPanel, "Sub", $"ライセンス：{license}。仕事や販売するものには使えません", 6);
    }

    private async Task DownloadPartsAsync(PartFile[] files)
    {
        foreach (var f in files)
            if (await _hub.TryAsync(() => _hub.CallAsync("hf_download", new { req = new { repo = f.Repo, path = f.Path, kind = f.Kind, baseModel = "", sha256 = f.Sha256, license = f.License } })) is { } error)
            {
                _shell.StatusText = $"{f.File} を入れられませんでした: {error}";
                return;
            }
        _shell.StatusText = "ダウンロードを始めました。終わったら、もう一度「生成する」を押してください";
    }
}
