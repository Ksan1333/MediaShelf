using System.Buffers.Binary;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MediaShelf.Creating;

/// <summary>モデルの系統（中の作り）。LoRA は、同じ系統のモデルでしか効かない。</summary>
public enum ModelFamily { Sd15, Sdxl, Flux, Anima, ZImage, QwenImage21 }

/// <summary>
/// モデル・LoRA の系統を見分ける（2026-12-17 ユーザー「組みの中にAnimaとそうでないものが混ざってることがある。自動ではじいてほしい」）。
/// 付随情報のベースモデル → 置き場所のフォルダーの名前 → ファイルの見出しの順に見る（書いてあるものが先）。言葉の見分け方は生成エンジンの check.rs と同じ。
/// 分からないものは null で、はじかない。
/// </summary>
public static partial class ModelFamilies
{
    public static string Label(ModelFamily family) => family switch { ModelFamily.Anima => "Anima", ModelFamily.Flux => "Flux", ModelFamily.Sd15 => "SD 1.5", ModelFamily.ZImage => "Z-Image", ModelFamily.QwenImage21 => "Qwen-Image-2.1", _ => "SDXL 系" };

    /// <summary>一緒に使えるか。どちらかの系統が分からなければ、使えるとみなす。</summary>
    public static bool Fits(ModelFamily? model, ModelFamily? lora) => model is null || lora is null || model == lora;

    /// <summary>その系統に要る ComfyUI の版（生成エンジンの parts.rs の min_comfy と同じ）。決まりがなければ null。</summary>
    public static string? MinComfy(ModelFamily family) => family is ModelFamily.QwenImage21 ? "0.37.0" : null;

    /// <summary>手持ちのモデルのうち、今の ComfyUI では古くて使えない系統。版が分からなければ null。</summary>
    public static (ModelFamily Family, string Have, string Need)? NeedsNewer(IReadOnlyCollection<ModelFamily?> families, string? have)
    {
        if (!Version.TryParse(have, out var now)) return null;
        foreach (var f in families.OfType<ModelFamily>().Distinct())
            if (MinComfy(f) is { } need && now < Version.Parse(need)) return (f, have!, need);
        return null;
    }

    public static ModelFamily? Of(string kind, string name, string path, ModelSidecar? side)
    {
        if (kind is not ("Checkpoint" or "LORA")) return null;
        if (side is { BaseModel.Length: > 0 }) return OfName(side.BaseModel); // 書いてあるのに知らない系統（動画の Wan など）は、推測しない
        return name.Replace('\\', '/').Split('/').SkipLast(1).Select(OfName).FirstOrDefault(f => f is not null) ?? OfFile(path);
    }

    /// <summary>サイトに書かれたベースモデルの名前・フォルダーの名前から。「Animagine」は SDXL 系なので、Anima は 1 語で見る。</summary>
    public static ModelFamily? OfName(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var n = text.ToLowerInvariant().Replace('_', ' ');
        var plain = string.Concat(n.Where(char.IsAsciiLetterOrDigit));
        return AnimaWord().IsMatch(n) ? ModelFamily.Anima
            : plain.StartsWith("zimage", StringComparison.Ordinal) ? ModelFamily.ZImage
            : plain.Contains("qwenimage21") || plain.Contains("qwen21") ? ModelFamily.QwenImage21 // 前の Qwen-Image・2509・2511 は別のモデル
            : n.Contains("illustrious") || n.Contains("noob") || n.Contains("pony") || n.Contains("sdxl") ? ModelFamily.Sdxl
            : n.Contains("flux") ? ModelFamily.Flux
            : n.Contains("sd 1.5") || n.Contains("sd1.5") || n.Contains("sd15") ? ModelFamily.Sd15 : null;
    }

    /// <summary>safetensors の見出し（中身の名前の一覧）から。読めない・分からなければ null。</summary>
    static ModelFamily? OfFile(string path)
    {
        if (!path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> len = stackalloc byte[8];
            f.ReadExactly(len);
            var n = BinaryPrimitives.ReadUInt64LittleEndian(len);
            if (n is < 2 or > 64 << 20) return null;
            var buf = new byte[n];
            f.ReadExactly(buf);
            using var doc = JsonDocument.Parse(buf);
            return OfKeys(doc.RootElement.EnumerateObject().Select(p => p.Name).Where(k => k != "__metadata__"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>中身の名前から。はっきり分かるものだけ（SD 1.5 と SDXL の LoRA は名前が似ているので、SDXL にだけあるもので見る）。</summary>
    internal static ModelFamily? OfKeys(IEnumerable<string> keys)
    {
        foreach (var k in keys)
        {
            if (k.Contains("llm_adapter") || AnimaBlock().IsMatch(k)) return ModelFamily.Anima;
            if (k.Contains("cap_pad_token")) return ModelFamily.ZImage;
            if (k.Contains("img_mlp.gate_up")) return ModelFamily.QwenImage21;
            if (k.Contains("double_blocks") || k.Contains("single_blocks") || k.Contains("single_transformer_blocks")) return ModelFamily.Flux;
            if (k.StartsWith("conditioner.embedders.1", StringComparison.Ordinal) || k.Contains("lora_te2_")) return ModelFamily.Sdxl;
            if (k.StartsWith("cond_stage_model.", StringComparison.Ordinal)) return ModelFamily.Sd15;
        }
        return null;
    }

    [GeneratedRegex(@"(?<![a-z0-9])anima(?![a-z0-9])")]
    private static partial Regex AnimaWord();

    /// <summary>Anima の層（blocks.0.self_attn.q_proj など。SDXL の input_blocks・down_blocks とは頭が、Wan（self_attn.q）とは終わりが違う）。</summary>
    [GeneratedRegex(@"(?:^|net[._]|unet[._]|model[._])blocks[._]\d+[._](?:adaln_modulation|(?:self|cross)_attn[._](?:q|k|v|output)_proj)")]
    private static partial Regex AnimaBlock();
}
