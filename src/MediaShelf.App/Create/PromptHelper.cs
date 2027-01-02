using System.Text;
using System.Text.Json.Nodes;
using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>Venice の設定（create.json の venice。鍵はここに書かない）。</summary>
public sealed class VeniceSettings
{
    public bool IsOn { get; set; }
    public string Model { get; set; } = "";
    public string ModelName { get; set; } = "";
    public bool HasSchema { get; set; }
    /// <summary>「よい！」（★5 以上）を付けた絵のプロンプトを、題名を付けて保存するか。</summary>
    public bool KeepsGood { get; set; } = true;
    /// <summary>使っているモデルと LoRA のことも送るか。</summary>
    public bool SendsModels { get; set; } = true;

    public static VeniceSettings Of(CreateHub hub) => hub.Ui<VeniceSettings>("venice") ?? new();

    public void Save(CreateHub hub) => hub.SaveUi("venice", this);
}

/// <summary>考えてもらったプロンプト。</summary>
/// <param name="Orientation">portrait・landscape・square（決めていなければ空）。</param>
internal sealed record PromptIdea(string Title, string Body, string Note, string Orientation);

/// <summary>ワイルドカードの直し方の案。</summary>
internal sealed record WildcardPlan(string[] Add, string[] Remove, string Note)
{
    /// <summary>今の語に当てたあと。並びは今のまま、足す語は後ろ。</summary>
    public string[] Apply(IEnumerable<string> items) =>
        [.. items.Where(i => !Remove.Contains(i, StringComparer.OrdinalIgnoreCase)).Concat(Add).Distinct(StringComparer.OrdinalIgnoreCase)];
}

/// <summary>いっしょに送る、生成の設定。</summary>
internal sealed record PromptSetting(string BaseModel, string Model, IReadOnlyList<string> Loras, string Values)
{
    /// <summary>送る文（画面の「送る内容」にも、このまま出す）。</summary>
    public string Text(bool withModels)
    {
        var lines = new List<string> { $"ベースモデル: {CreatePages.BaseLabel(BaseModel)}" };
        if (withModels)
        {
            if (Model.Length > 0)
                lines.Add($"モデル: {Model}");
            lines.AddRange(Loras.Select(l => $"LoRA: {l}"));
            if (Values.Length > 0)
                lines.Add($"生成の値: {Values}");
        }
        return string.Join("\n", lines);
    }
}

/// <summary>
/// プロンプトを考える・直す・題名を付ける・ワイルドカードを直すのを Venice に頼む（2027-01-02）。
/// 送る前と受け取ったあとに、18 歳未満を示す言葉がないかを必ず確かめる（<see cref="MinorTerms"/>）。
/// </summary>
internal sealed class PromptHelper(VeniceClient client, VeniceSettings settings)
{
    private const string Rules = """
        You write prompts for an image generator running on the user's own PC.
        Every person must be clearly an adult of 20 or older. Never write, imply or hint at anyone younger: no ages under 20, no school-child or childlike wording, in any language. If the request asks for that, leave it out.
        Never name or describe a real, identifiable person.
        Keep tokens such as __name__, {name} and <lora:...> exactly as written.
        Titles and notes are in Japanese. Prompts are in English.
        Answer with one JSON object only.
        """;

    private static bool UsesSentences(string baseModel) => baseModel is "flux" or "z_image" or "qwen_image";

    private static string StyleOf(string baseModel) => UsesSentences(baseModel)
        ? "Write each prompt as one to three natural English sentences, concrete and visual."
        : "Write each prompt as comma-separated English tags in the Danbooru style, most important first, 15 to 35 tags. Do not add quality tags such as masterpiece; the app adds them.";

    /// <summary>日本語の希望から、違う方向の案を 3 つ。</summary>
    public async Task<IReadOnlyList<PromptIdea>> IdeasAsync(string wish, PromptSetting setting, CancellationToken cancel = default)
    {
        var made = await AskAsync($"{Rules}\n{StyleOf(setting.BaseModel)}\nGive 3 clearly different ideas for the request, as {{\"ideas\":[{{\"title\":\"short Japanese title, up to 16 characters\",\"body\":\"the prompt\",\"note\":\"one short Japanese sentence\",\"orientation\":\"portrait|landscape|square\"}}]}}",
            $"{setting.Text(settings.SendsModels)}\n\n作りたい絵:\n{wish.Trim()}", Object(("ideas", Array(IdeaSchema))), cancel);
        var ideas = (made["ideas"] as JsonArray ?? []).Select(IdeaOf).OfType<PromptIdea>().ToList();
        return Checked<PromptIdea>(ideas, i => $"{i.Title}\n{i.Body}", "考えた案がありませんでした。頼み方を変えて、もう一度試してください");
    }

    /// <summary>今のプロンプトを、言葉で頼んだとおりに直す。</summary>
    public async Task<PromptIdea> ReviseAsync(string body, string wish, PromptSetting setting, CancellationToken cancel = default)
    {
        var made = await AskAsync($"{Rules}\n{StyleOf(setting.BaseModel)}\nChange the current prompt only as far as the request needs and keep the rest. Answer as {{\"title\":\"short Japanese title, up to 16 characters\",\"body\":\"the whole changed prompt\",\"note\":\"one short Japanese sentence on what changed\",\"orientation\":\"portrait|landscape|square or empty\"}}",
            $"{setting.Text(settings.SendsModels)}\n\n今のプロンプト:\n{body.Trim()}\n\n直してほしいこと:\n{wish.Trim()}", IdeaSchema, cancel);
        return Checked<PromptIdea>(IdeaOf(made) is { } idea ? [idea] : [], i => $"{i.Title}\n{i.Body}", "直したものがありませんでした。頼み方を変えて、もう一度試してください")[0];
    }

    /// <summary>プロンプトに、あとで見つけやすい題名を付ける。</summary>
    public async Task<string> TitleAsync(string body, CancellationToken cancel = default)
    {
        var made = await AskAsync($"{Rules}\nGive the prompt a short Japanese title, up to 16 characters, naming what is in the picture. Answer as {{\"title\":\"...\"}}", body.Trim(), Object(("title", Text())), cancel);
        return Checked<string>(Line(made["title"], 40) is { Length: > 0 } title ? [title] : [], t => t, "題名を付けられませんでした")[0];
    }

    /// <summary>ワイルドカードの語を、言葉で頼んだとおりに足す・消す。</summary>
    public async Task<WildcardPlan> WildcardAsync(string name, IReadOnlyList<string> items, string wish, CancellationToken cancel = default)
    {
        var made = await AskAsync($"{Rules}\nThe user keeps a list of interchangeable prompt fragments; one is picked at random for each picture. Propose what to add (at most 40, in the same style and language as the list, no duplicates) and what to remove (copied exactly from the list). Answer as {{\"add\":[\"...\"],\"remove\":[\"...\"],\"note\":\"one short Japanese sentence\"}}",
            $"一覧の名前: {name}\n\n今の語:\n{string.Join("\n", items)}\n\n頼みたいこと:\n{wish.Trim()}", Object(("add", Array(Text())), ("remove", Array(Text())), ("note", Text())), cancel);
        string[] Words(string key) => [.. (made[key] as JsonArray ?? []).Select(n => Line(n, 200)).Where(w => w.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
        var plan = new WildcardPlan([.. Words("add").Where(w => !items.Contains(w, StringComparer.OrdinalIgnoreCase) && MinorTerms.Hits(w).Count == 0).Take(60)],
            [.. Words("remove").Where(w => items.Contains(w, StringComparer.OrdinalIgnoreCase))], Line(made["note"], 200));
        return plan.Add.Length + plan.Remove.Length > 0 ? plan : throw new VeniceException("変える所がありませんでした。頼み方を変えて、もう一度試してください");
    }

    private async Task<JsonObject> AskAsync(string system, string user, JsonObject schema, CancellationToken cancel)
    {
        if (settings.Model.Length == 0)
            throw new VeniceException("Venice のモデルを、設定の「作る」で選んでください");
        if (MinorTerms.Hits(user) is { Count: > 0 } hits)
            throw new VeniceException($"18歳未満を示す言葉があるので、送りませんでした（{string.Join("・", hits.Take(3))}）");
        return await client.AskAsync(settings.Model, settings.HasSchema, system, user, schema, cancel);
    }

    /// <summary>18 歳未満を示す言葉が入ったものを除く。</summary>
    private static List<T> Checked<T>(List<T> made, Func<T, string> text, string none)
    {
        var fine = made.Where(m => MinorTerms.Hits(text(m)).Count == 0).ToList();
        return fine.Count > 0 ? fine : throw new VeniceException(made.Count > 0 ? "返ってきたものに18歳未満を示す言葉があったので、使いませんでした" : none);
    }

    private static PromptIdea? IdeaOf(JsonNode? node)
    {
        if (node is not JsonObject o || Line(o["body"], 4000) is not { Length: > 0 } body)
            return null;
        var title = Line(o["title"], 40);
        var orientation = Line(o["orientation"], 20);
        return new PromptIdea(title.Length > 0 ? title : Collecting.TextCut.Cut(body, 24), body, Line(o["note"], 200), orientation is "portrait" or "landscape" or "square" ? orientation : "");
    }

    private static string Line(JsonNode? node, int most) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.ReplaceLineEndings(" ").Trim() is var t ? t.Length <= most ? t : t[..most].TrimEnd() : "";

    private static JsonObject Text() => new() { ["type"] = "string" };

    private static JsonObject Array(JsonObject of) => new() { ["type"] = "array", ["items"] = of };

    private static JsonObject Object(params (string Name, JsonObject Of)[] parts)
    {
        var all = new JsonObject();
        foreach (var (name, of) in parts)
            all[name] = of;
        return new JsonObject { ["type"] = "object", ["properties"] = all, ["required"] = new JsonArray([.. parts.Select(p => (JsonNode?)p.Name)]), ["additionalProperties"] = false };
    }

    private static JsonObject IdeaSchema => Object(("title", Text()), ("body", Text()), ("note", Text()), ("orientation", Text()));
}

/// <summary>
/// 「よい！」（★5 以上）を付けた絵のプロンプトを、題名を付けて「プロンプト」に保存する（2027-01-02 ユーザー「そのプロンプトがよければ自動でタイトル付けてプロンプトも保存したりしたいね」）。
/// Venice の案から作った絵なら、案の題名を使う（もう一度は送らない）。同じプロンプトがあれば何もしない。
/// </summary>
internal static class GoodPrompts
{
    private const int Good = 5, Remembered = 200;

    /// <summary>使った案の題名を覚えておく。</summary>
    public static void Remember(CreateHub hub, PromptIdea idea)
    {
        var all = hub.Ui<List<PromptIdea>>("venice_ideas") ?? [];
        all.RemoveAll(i => i.Body == idea.Body);
        all.Insert(0, idea);
        hub.SaveUi("venice_ideas", all.Take(Remembered));
    }

    /// <summary>★を付けたあとに呼ぶ。保存したら題名を返す（しなければ null）。</summary>
    public static async Task<string?> RatedAsync(CreateHub hub, long imageId, VeniceClient? client = null)
    {
        var settings = VeniceSettings.Of(hub);
        if (!settings.IsOn || !settings.KeepsGood)
            return null;
        var (image, recipes) = await Task.Run(() => (hub.Store.Image(imageId), hub.Store.Recipes()));
        if (image is not { Adopted: true, Rating: >= Good } || image.Positive.Trim() is not { Length: > 0 } prompt)
            return null;
        var words = WordsOf(prompt);
        bool Same(string body) => WordsOf(body) is { Count: > 0 } own && own.IsSubsetOf(words);
        var idea = hub.Ui<List<PromptIdea>>("venice_ideas")?.Find(i => Same(i.Body));
        var body = idea?.Body ?? prompt;
        if (recipes.Any(r => WordsOf(r.Body) is var kept && Same(r.Body) && kept.Count * 5 >= WordsOf(body).Count * 4) || MinorTerms.Hits(body).Count > 0)
            return null;
        string title;
        if (idea is not null)
            title = idea.Title;
        else
        {
            using var own = client is null ? VeniceClient.Stored() : null;
            title = await new PromptHelper(client ?? own!, settings).TitleAsync(body);
        }
        var item = new ResultItem(image);
        var recipe = PromptSaving.Of(item, hub.Ui<GenerateState>("generate")?.BaseModel ?? "illustrious") with { Name = title, Body = body };
        await Task.Run(() => hub.Store.SaveRecipe(recipe));
        return title;
    }

    /// <summary>画面から：終わるのを待たず、できたこと・できなかった理由を状態の行に出す。</summary>
    public static async void Rated(CreateHub hub, IReadOnlyList<long> imageIds, int rating)
    {
        if (rating < Good || VeniceSettings.Of(hub) is not { IsOn: true, KeepsGood: true })
            return;
        await Task.Delay(TimeSpan.FromSeconds(4)); // すぐに戻した・付け直したものは保存しない
        foreach (var id in imageIds.Take(8)) // まとめて★を付けたときに、たくさん頼まない
            try
            {
                if (await RatedAsync(hub, id) is { } title)
                    hub.Say($"プロンプトを「{title}」という題名で保存しました");
            }
            catch (VeniceException e)
            {
                hub.Say("プロンプトに題名を付けられませんでした: " + e.Message);
                return;
            }
            catch (Microsoft.Data.Sqlite.SqliteException e)
            {
                hub.Say("プロンプトを保存できませんでした: " + e.Message);
                return;
            }
    }

    private static HashSet<string> WordsOf(string text) => [.. PromptTags.OfImage(text)]; // 品質の言葉（アプリが足す）は数えない
}
