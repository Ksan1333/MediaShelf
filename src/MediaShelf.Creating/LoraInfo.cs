using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace MediaShelf.Creating;

/// <summary>
/// LoRA のジャンルとトリガー語を、付随情報（.civitai.json）・名前・ファイルの見出しから決める。
/// 生成エンジンの genre.rs・lora_meta.rs を移したもの（エンジンが止まっていてもモデルの一覧を出すため）。
/// </summary>
public static class LoraInfo
{
    /// <summary>決まったジャンル（この順に並べる）。自分で作ったものは設定の loraGenres にだけある。</summary>
    public static readonly string[] Genres =
        ["絵柄", "キャラ", "服装", "ポーズ", "表情", "構図", "背景", "もの", "効果", "画質・調整", "シチュエーション", "その他"];

    const string Concept = "シチュエーション";

    // Civitai のタグ → ジャンル。上から見て、先に当たったもの
    static readonly (string[] Words, string Genre)[] TagRules =
    [
        (["character", "celebrity"], "キャラ"),
        (["style", "art style", "artist style", "artstyle"], "絵柄"),
        (["clothing", "outfit", "costume"], "服装"),
        (["poses", "pose", "action"], "ポーズ"),
        (["background", "buildings", "scenery", "landscape"], "背景"),
        (["objects", "vehicle", "animal", "assets"], "もの"),
        (["expression", "facial expression"], "表情"),
        (["composition", "camera angle", "perspective"], "構図"),
        (["lighting", "light", "effect", "effects"], "効果"),
        (["tool", "slider", "enhancer", "detail", "detailed", "details"], "画質・調整"),
        (["concept"], Concept),
    ];

    // 名前の語 → ジャンル。英語は語の切れ目で、日本語はそのまま探す。絵柄とキャラは先に別の手がかりも見る
    static readonly (string[] Words, string Genre)[] NameRules =
    [
        (["style", "styles", "artstyle", "art style", "画風", "絵柄"], "絵柄"),
        (["character", "characters", "キャラ"], "キャラ"),
        (["outfit", "outfits", "costume", "costumes", "clothes", "clothing", "uniform", "swimsuit", "衣装", "服装"], "服装"),
        (["pose", "poses", "posing", "ポーズ"], "ポーズ"),
        (["expression", "expressions", "表情"], "表情"),
        (["composition", "camera angle", "構図", "アングル"], "構図"),
        (["background", "backgrounds", "scenery", "landscape", "背景", "風景"], "背景"),
        (["lighting", "light", "glow", "effect", "effects", "エフェクト"], "効果"),
        (["detail", "details", "detailer", "tweaker", "slider", "enhancer", "画質"], "画質・調整"),
        (["concept", "situation", "シチュエーション"], Concept),
    ];

    /// <summary>ジャンルを自動で決める（分からなければ null）。</summary>
    public static string? Genre(string name, ModelSidecar? side)
    {
        var file = Path.GetFileNameWithoutExtension(name.Replace('\\', '/'));
        var byTag = TagRules.FirstOrDefault(r => side?.Tags?.Any(t => r.Words.Contains(t.Trim().ToLowerInvariant())) == true).Genre;
        // concept は広すぎるので、名前から分かるジャンルを先に使う
        if (byTag is not null && byTag != Concept) return byTag;
        return ByName(side is null ? file : $"{side.ModelName} {side.VersionName} {file}", side?.TrainedWords ?? []) ?? byTag;
    }

    static string? ByName(string text, string[] trained)
    {
        var words = WordsOf(text);
        var lower = text.ToLowerInvariant();
        bool Hit(string[] list) => list.Any(w => Ascii.IsValid(w) ? words.Contains($" {w} ", StringComparison.Ordinal) : lower.Contains(w, StringComparison.Ordinal));
        var tags = trained.SelectMany(w => w.Split(',', '|')).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).ToArray();
        // 絵師のタグ（@名前・artist:名前）がトリガー語なら絵柄。髪や目の色があれば、その人の見た目を覚えた LoRA
        if (Hit(NameRules[0].Words) || tags.Any(t => t.StartsWith('@') || t.StartsWith("artist:", StringComparison.Ordinal))) return NameRules[0].Genre;
        if (Hit(NameRules[1].Words) || tags.Any(Looks)) return NameRules[1].Genre;
        return NameRules.Skip(2).FirstOrDefault(r => Hit(r.Words)).Genre;
    }

    static bool Looks(string t) => t.EndsWith(" hair", StringComparison.Ordinal) || t.EndsWith(" eyes", StringComparison.Ordinal)
        || t is "twintails" or "ponytail" or "side ponytail" or "bangs" or "ahoge" or "braid";

    /// <summary>語を空白で区切った小文字にする（kanaStyleV2 → " kana style v 2 "）。</summary>
    internal static string WordsOf(string text)
    {
        var o = new StringBuilder(" ");
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!char.IsAsciiLetterOrDigit(c)) { if (o[^1] != ' ') o.Append(' '); continue; }
            if (i > 0 && text[i - 1] is var p && char.IsAsciiLetterOrDigit(p))
            {
                var nextLower = i + 1 < text.Length && char.IsAsciiLetterLower(text[i + 1]);
                if ((char.IsAsciiLetterUpper(c) && (!char.IsAsciiLetterUpper(p) || nextLower) || char.IsAsciiDigit(c) != char.IsAsciiDigit(p)) && o[^1] != ' ') o.Append(' ');
            }
            o.Append(char.ToLowerInvariant(c));
        }
        if (o[^1] != ' ') o.Append(' ');
        return o.ToString();
    }

    /// <summary>付随情報にトリガー語がない LoRA の、学習の記録から推定したトリガー語（多くて 2 つ）。</summary>
    public static string[] FileTriggers(string path)
    {
        try { return ReadMetadata(path) is { } m ? Triggers(m, Path.GetFileName(path)) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return []; }
    }

    static JsonElement? ReadMetadata(string path)
    {
        if (!path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) return null;
        using var f = File.OpenRead(path);
        Span<byte> len = stackalloc byte[8];
        f.ReadExactly(len);
        var n = BinaryPrimitives.ReadUInt64LittleEndian(len);
        if (n is < 2 or > 64 << 20) return null;
        var buf = new byte[n];
        f.ReadExactly(buf);
        using var doc = JsonDocument.Parse(buf);
        return doc.RootElement.TryGetProperty("__metadata__", out var m) && m.ValueKind == JsonValueKind.Object ? m.Clone() : null;
    }

    internal static string[] Triggers(JsonElement meta, string name)
    {
        string Str(string k) => meta.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
        if (Str("modelspec.trigger_phrase") is { Length: > 0 } phrase)
            return [.. phrase.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Take(2)];
        if (Str("ss_tag_frequency") is not { Length: > 0 } json || JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, double>>>(json) is not { } freq) return [];
        var count = freq.Values.SelectMany(t => t).Where(t => t.Key.Trim().Length > 0).GroupBy(t => t.Key.Trim()).ToDictionary(g => g.Key, g => g.Sum(t => t.Value));
        if (count.Count == 0) return [];
        double images = 0;
        if (Str("ss_dataset_dirs") is { Length: > 0 } dirs)
        {
            using var d = JsonDocument.Parse(dirs);
            images = d.RootElement.EnumerateObject().Sum(p => p.Value.TryGetProperty("img_count", out var c) && c.TryGetDouble(out var x) ? x : 0);
        }
        if (images <= 0) images = count.Values.Max();
        if (images <= 0) return [];
        // LoRA の名前・学習フォルダーの名前（「12_name」の数字は除く）と綴りが重なるタグだけ
        var tokens = freq.Keys.Select(k => k.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9', '_')).Prepend(name).SelectMany(NameTokens).ToHashSet();
        bool Named(string t)
        {
            var l = Letters(t);
            return l.Length >= 4 && tokens.Any(k => l.Contains(k, StringComparison.Ordinal) || l.Length >= 5 && k.Contains(l, StringComparison.Ordinal));
        }
        return [.. count.Where(t => t.Value / images >= 0.5 && (t.Key.StartsWith('@') || Named(t.Key)))
            .OrderByDescending(t => t.Value).ThenBy(t => t.Key, StringComparer.Ordinal).Take(2).Select(t => t.Key)];
    }

    static string Letters(string s) => string.Concat(s.Where(char.IsLetterOrDigit)).ToLower(CultureInfo.InvariantCulture);

    static IEnumerable<string> NameTokens(string s)
    {
        var start = 0;
        for (var i = 0; i <= s.Length; i++)
        {
            var end = i == s.Length || !char.IsLetter(s[i]);
            if (!end && !(char.IsUpper(s[i]) && i > 0 && char.IsLower(s[i - 1]))) continue;
            if (i - start >= 4) yield return s[start..i].ToLowerInvariant();
            start = end ? i + 1 : i;
        }
        var whole = Letters(s.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase) ? s[..^12] : s);
        if (whole.Length >= 4) yield return whole;
    }
}
