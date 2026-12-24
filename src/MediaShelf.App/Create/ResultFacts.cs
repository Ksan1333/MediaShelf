using System.Data.Common;
using System.Globalization;
using System.IO;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Create;

/// <summary>生成したもの・参考画像の、生成の設定の行（生成結果の右の欄と、ビューア・動画の「情報」の欄で同じものを出す）。</summary>
internal static class ResultFacts
{
    /// <summary>モデル・LoRA・シードなど（値のないものは出さない）。</summary>
    public static List<InfoRow> Settings(ResultItem item)
    {
        var rows = new List<InfoRow>();
        void Row(string label, string? value, bool copy = false)
        {
            if (!string.IsNullOrWhiteSpace(value))
                rows.Add(new InfoRow(label, value, copy));
        }
        static string? Number(double? n) => n?.ToString("0.##", CultureInfo.InvariantCulture);
        if (item.Image is { } i)
        {
            Row("モデル", CreatePages.Short(i.Checkpoint));
            Row("LoRA", string.Join("\n", i.Loras.Select(CreatePages.Short)));
            Row("シード", i.Seed?.ToString(CultureInfo.InvariantCulture), copy: true);
            Row("ステップ", i.Steps?.ToString(CultureInfo.InvariantCulture));
            Row("CFG", Number(i.Cfg));
            Row("サンプラー", i.Sampler is null ? null : $"{i.Sampler} / {i.Scheduler}");
            Row("img2img", i.InitImage is null ? null : $"{Path.GetFileName(i.InitImage)}（強さ {Number(i.InitDenoise)}）");
        }
        else if (item.Ref is { } r)
        {
            Row("投稿者", r.Author);
            Row("モデル", string.Join("\n", (r.Gen?.Resources ?? []).Where(x => x.Kind is "Checkpoint" or "checkpoint" or "model").Select(x => x.Name)) is { Length: > 0 } m ? m : r.BaseModel);
            Row("LoRA", string.Join("\n", (r.Gen?.Resources ?? []).Where(x => x.Kind.Equals("lora", StringComparison.OrdinalIgnoreCase)).Select(x => $"{x.Name}（{Number(x.Weight)}）")));
            Row("シード", r.Gen?.Seed?.ToString(CultureInfo.InvariantCulture), copy: true);
            Row("ステップ", r.Gen?.Steps?.ToString(CultureInfo.InvariantCulture));
            Row("CFG", Number(r.Gen?.Cfg));
            Row("サンプラー", r.Gen?.SamplerRaw ?? r.Gen?.Sampler);
        }
        else if (item.Clip is { } c)
        {
            Row("モデル", CreatePages.Short(c.Model));
            Row("長さ", $"{c.Frames} コマ・{c.Fps} fps");
            Row("シード", c.Seed?.ToString(CultureInfo.InvariantCulture), copy: true);
            Row("かかった時間", c.ElapsedMs is { } ms ? TookText(TimeSpan.FromMilliseconds(ms)) : null);
        }
        return rows;
    }

    internal static string TookText(TimeSpan took) => $"{(int)took.TotalMinutes}分{took.Seconds}秒";

    public static string PromptLabel(ResultItem item) => item.Clip is null ? "プロンプト" : "動き";

    public static string Negative(ResultItem item) => item.Image?.Negative ?? item.Ref?.Negative ?? "";

    /// <summary>「情報」の欄に出す行（プロンプトを先頭に、設定、ネガティブの順）。</summary>
    public static List<InfoRow> All(ResultItem item)
    {
        var rows = Settings(item);
        if (item.Prompt.Trim().Length > 0)
            rows.Insert(0, new InfoRow(PromptLabel(item), item.Prompt, true));
        if (Negative(item).Trim().Length > 0)
            rows.Add(new InfoRow("ネガティブプロンプト", Negative(item), true));
        return rows;
    }

    /// <summary>ファイルの生成の記録の行（記録がない・読めないなら空）。DB を読むので、裏で呼ぶ。</summary>
    public static List<InfoRow> Of(CreateHub? hub, string? path)
    {
        if (hub is not { IsReady: true } || path is null)
            return [];
        try
        {
            return hub.Store.Find(path) switch
            {
                ({ } image, _, _) => All(new ResultItem(image)),
                (_, { } reference, _) => All(new ResultItem(reference)),
                (_, _, { } clip) => All(new ResultItem(clip)),
                _ => [],
            };
        }
        catch (Exception e) when (e is DbException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
