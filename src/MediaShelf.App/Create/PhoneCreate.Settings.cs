using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MediaShelf.App.Remote;
using MediaShelf.Creating;
using MediaShelf.Remote.Desk;

namespace MediaShelf.App.Create;

// スマホの「仕上げ」のタブ（PC の「2 仕上げ」と同じもの）と、プロンプトの保存・呼び出し
internal sealed partial class PhoneCreate
{
    /// <summary>PC の前回の設定から始める値。必ず写っていてほしいもの・動きは、前の絵のものなので入れない。</summary>
    private static GenerateState FromPc(GenerateState pc)
    {
        var state = ImageForm.Copy(pc);
        (state.KeyTags, state.ClipMotion) = ("", "");
        return state;
    }

    /// <summary>「仕上げ」のタブの値だけを写す（プロンプト・LoRA・ワークフローは PC のまま）。</summary>
    internal static void Take(GenerateState to, GenerateState from)
    {
        (to.Checkpoint, to.BaseModel, to.Steps, to.Cfg, to.Sampler, to.Scheduler, to.ClipSkip) = (from.Checkpoint, from.BaseModel, from.Steps, from.Cfg, from.Sampler, from.Scheduler, from.ClipSkip);
        (to.Hires, to.Upscale, to.ThenClip, to.ClipMotion) = (from.Hires, from.Upscale, from.ThenClip, from.ClipMotion);
        (to.KeyTags, to.NegativePresets, to.ExtraNegative, to.OwnNegative) = (from.KeyTags, from.NegativePresets, from.ExtraNegative, from.OwnNegative);
    }

    private static JsonObject SetJson(GenerateState s, IEnumerable<LocalModel> checkpoints) => new()
    {
        ["for"] = checkpoints.FirstOrDefault(m => FormParts.SameName(m.Name, s.Checkpoint))?.Name ?? s.Checkpoint, ["base"] = s.BaseModel, ["steps"] = s.Steps, ["cfg"] = s.Cfg,
        ["sampler"] = s.Sampler, ["scheduler"] = s.Scheduler, ["clipSkip"] = s.ClipSkip, ["seed"] = "", ["width"] = s.Size is [var w, _] ? w : 0, ["height"] = s.Size is [_, var h] ? h : 0,
        ["hires"] = s.Hires is not null, ["hiresScale"] = s.Hires?.Scale ?? 1.5, ["hiresDenoise"] = s.Hires?.Denoise ?? 0.4, ["hiresSteps"] = s.Hires?.Steps ?? 0, ["upscaler"] = s.Hires?.Upscaler ?? "",
        ["upscale"] = s.Upscale, ["clip"] = s.ThenClip, ["motion"] = s.ClipMotion, ["keyTags"] = s.KeyTags,
        ["presets"] = new JsonArray([.. s.NegativePresets.Select(p => (JsonNode)p)]), ["negative"] = s.ExtraNegative, ["ownNegative"] = s.OwnNegative,
    };

    /// <summary>選べるものと、欄の下に出す説明（PC の画面と同じ文）。</summary>
    private JsonObject ChoicesJson(IReadOnlyList<LocalModel> models)
    {
        static JsonArray Of(IEnumerable<(string Value, string Label)> list) => new([.. list.Select(o => (JsonNode)new JsonObject { ["v"] = o.Value, ["t"] = o.Label })]);
        return new JsonObject
        {
            ["bases"] = Of(CreatePages.BaseModels), ["samplers"] = Of(CreateHelp.Samplers), ["schedulers"] = Of(CreateHelp.Schedulers), ["upscalers"] = Of(ImageForm.UpscalersOf(models)),
            ["presets"] = new JsonArray([.. ImageForm.NegativePresetsOf(hub).Select(p => (JsonNode)p.Name)]), ["upscaleFactor"] = hub.Setting("upscale_factor", 2.0),
            ["help"] = new JsonObject([.. CreateHelp.Texts.Select(t => new KeyValuePair<string, JsonNode?>(t.Key, t.Value))]),
        };
    }

    private static string BaseOr(string id) => CreatePages.BaseModels.Any(b => b.Id == id) ? id : "illustrious";

    [GeneratedRegex("^[a-z0-9_]{1,40}$")]
    private static partial Regex Word { get; }

    private static double Real(JsonObject args, string key, double min, double max, double fallback) =>
        args[key] is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? Math.Clamp(n, min, max) : fallback;

    /// <summary>スマホから届いた値。範囲の外・知らないものは、使える値に直す。</summary>
    internal GenerateState ReadSet(JsonObject j)
    {
        static string Cut(string s) => s.Trim() is { Length: > 2000 } l ? l[..2000] : s.Trim();
        string Named(string key, string fallback) => Text(j, key) is var s && Word.IsMatch(s) ? s : fallback;
        var known = ImageForm.NegativePresetsOf(hub).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var (width, height) = ((int)Real(j, "width", 0, 4096, 0), (int)Real(j, "height", 0, 4096, 0));
        return new GenerateState
        {
            Checkpoint = Text(j, "for"), BaseModel = BaseOr(Text(j, "base")),
            Steps = (int)Real(j, "steps", 1, 150, 28), Cfg = Real(j, "cfg", 1, 30, 5.5), ClipSkip = (int)Real(j, "clipSkip", 1, 12, 1), Sampler = Named("sampler", "euler"), Scheduler = Named("scheduler", "normal"),
            Seed = ulong.TryParse(Text(j, "seed").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seed) ? seed : null,
            Size = width >= 64 && height >= 64 ? [ImageForm.Round8(width), ImageForm.Round8(height)] : null,
            Hires = Flag(j, "hires") == true ? new HiresSpec(Real(j, "hiresScale", 1, 4, 1.5), (int)Real(j, "hiresSteps", 0, 150, 0), Real(j, "hiresDenoise", 0, 1, 0.4), null, Text(j, "upscaler") is { Length: > 0 and < 300 } u ? u : "lanczos") : null,
            Upscale = Flag(j, "upscale") == true, ThenClip = Flag(j, "clip") == true, ClipMotion = Cut(Text(j, "motion")), KeyTags = Cut(Text(j, "keyTags")),
            NegativePresets = j["presets"] is JsonArray list ? [.. list.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : "").Where(known.Contains).Distinct()] : [],
            ExtraNegative = Cut(Text(j, "negative")), OwnNegative = Cut(Text(j, "ownNegative")),
        };
    }

    /// <summary>モデルに合うおすすめの値（PC でモデルを選んだとき・「おすすめの設定にする」と同じ）。</summary>
    private async Task<DeskReply> FitAsync(JsonObject args)
    {
        if (NotReady is { Length: > 0 } why)
            return DeskChannel.Refuse(why);
        if ((await ModelsAsync()).FirstOrDefault(m => m is { Kind: "Checkpoint", Archived: false } && FormParts.SameName(m.Name, Text(args, "checkpoint"))) is not { } model)
            return DeskChannel.Refuse("選んだモデルが PC に見つかりません。モデルを選び直してください");
        var state = new GenerateState { BaseModel = BaseOr(Text(args, "base")) };
        try
        {
            var r = await ImageForm.RecommendAsync(hub, state, model.Name, model);
            return Answer(new JsonObject { ["for"] = model.Name, ["base"] = r.BaseModel, ["steps"] = r.Steps, ["cfg"] = r.Cfg, ["sampler"] = r.Sampler, ["scheduler"] = r.Scheduler });
        }
        catch (EngineException e) { return DeskChannel.Refuse("おすすめの値を調べられませんでした: " + e.Message); }
    }

    // ---- 保存したプロンプト ----

    /// <summary>保存したプロンプト（使った・直した順）。年齢区分がないので、「R18 を出さない」の間は出さない。use があれば、使った回数に数える。</summary>
    private DeskReply Recipes(JsonObject args, bool hideR18)
    {
        if (hideR18 || !hub.IsReady)
            return Answer(new JsonObject { ["hidden"] = hideR18, ["items"] = new JsonArray() });
        if (Number(args, "use") is > 0 and var used)
        {
            hub.Store.UseRecipe(used);
            return Answer([]);
        }
        return Answer(new JsonObject
        {
            ["hidden"] = false,
            ["items"] = new JsonArray([.. hub.Store.Recipes().Take(200).Select(r => (JsonNode)new JsonObject { ["id"] = r.Id, ["name"] = r.Name, ["body"] = r.Body, ["base"] = r.BaseModel })]),
        });
    }

    /// <summary>書いているプロンプト（text）か、できた絵（id）のプロンプトに名前を付けて残す。</summary>
    private async Task<DeskReply> KeepAsync(JsonObject args, bool hideR18)
    {
        if (!hub.IsReady)
            return DeskChannel.Refuse(NotReady);
        var name = Text(args, "name").Trim();
        if (name.Length is 0 or > 100)
            return DeskChannel.Refuse("名前を 100 文字までで入れてください");
        KilnRecipe recipe;
        if (Text(args, "id") is { Length: > 0 } id)
        {
            if (hideR18 || !id.StartsWith(ImagePrefix, StringComparison.Ordinal) || !long.TryParse(id[ImagePrefix.Length..], out var number) || hub.Store.Image(number) is not { Adopted: true } image)
                return DeskChannel.Refuse("絵が見つかりません");
            var model = (await ModelsAsync()).FirstOrDefault(m => m.Kind == "Checkpoint" && image.Checkpoint is { } used && FormParts.SameName(m.Name, used));
            recipe = PromptSaving.Of(new ResultItem(image), CreatePages.BaseFor(model, (hub.Ui<GenerateState>("generate") ?? new GenerateState()).BaseModel));
        }
        else
            recipe = new KilnRecipe(0, "", Text(args, "text"), BaseOr(Text(args, "base")), [], "", 0, 0, 0);
        if (recipe.Body.Trim().Length == 0)
            return DeskChannel.Refuse("プロンプトを書いてから保存してください");
        hub.Store.SaveRecipe(recipe with { Name = name, Body = recipe.Body.Trim() });
        return Answer(new JsonObject { ["message"] = $"「{name}」を PC に保存しました" });
    }
}
