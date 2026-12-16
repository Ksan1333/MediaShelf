using MediaShelf.Creating;

namespace MediaShelf.App.Create;

/// <summary>生成した画像・参考画像から、生成の画面に入れる内容を作る。</summary>
public static class Presets
{
    public static GeneratePreset Of(KilnImage image, ImageSummary? embedded)
    {
        // 高解像度化した画像は、埋め込まれた設定の大きさ（拡大する前）を使う
        var size = embedded is { Width: > 0 and { } w, Height: > 0 and { } h } ? (w, h) : (image.Width, image.Height);
        return new GeneratePreset
        {
            Label = "生成結果の設定", Mode = image.InitImage is null ? "txt2img" : "img2img", Body = embedded?.Positive ?? image.Positive,
            Checkpoint = embedded?.Checkpoint ?? image.Checkpoint, Seed = embedded?.Seed ?? image.Seed, Size = size,
            Steps = embedded?.Steps ?? image.Steps, Cfg = embedded?.Cfg ?? image.Cfg, Sampler = embedded?.Sampler ?? image.Sampler, Scheduler = image.Scheduler,
            Loras = embedded?.Loras ?? [.. image.Loras.Select(l => new LoraSpec(l, 1))], InitImage = image.InitImage, InitDenoise = image.InitDenoise,
        };
    }

    /// <summary>参考画像から。使われたモデルと LoRA は、手持ちのもの（版の番号・ハッシュ・名前が同じもの）だけを当てはめる。</summary>
    public static GeneratePreset Of(KilnRef reference, IReadOnlyList<LocalModel> mine)
    {
        var gen = reference.Gen;
        var resources = gen?.Resources ?? [];
        LocalModel? Find(KilnResource r, string kind) => mine.FirstOrDefault(m => !m.Archived && m.Kind == kind
            && (r.VersionId is { } v && m.Sidecar?.VersionId == v
                || r.Hash is { Length: >= 8 } hash && m.Sidecar?.Sha256.StartsWith(hash, StringComparison.OrdinalIgnoreCase) == true
                || KilnStore.UsageKey(m.Name) == KilnStore.UsageKey(r.Name)));
        var checkpoint = resources.Select(r => Find(r, "Checkpoint")).FirstOrDefault(m => m is not null);
        var loras = resources.Select(r => (Resource: r, Model: Find(r, "LORA"))).Where(x => x.Model is not null).Select(x => new LoraSpec(x.Model!.Name, x.Resource.Weight == 0 ? 1 : x.Resource.Weight)).ToList();
        int w = gen?.GenWidth is > 0 ? gen.GenWidth : reference.Width, h = gen?.GenHeight is > 0 ? gen.GenHeight : reference.Height;
        return new GeneratePreset
        {
            Label = "参考画像の設定", Mode = "txt2img", Body = reference.Prompt, Negative = reference.Negative, BaseModel = CreatePages.GuessBase(reference.BaseModel),
            Checkpoint = checkpoint?.Name, Seed = gen?.Seed, Size = w > 0 && h > 0 ? (w, h) : null, Steps = gen?.Steps, Cfg = gen?.Cfg,
            Sampler = gen?.Sampler, Scheduler = gen?.Scheduler, Loras = loras,
        };
    }
}
