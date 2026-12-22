using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Creating;

/// <summary>
/// プロンプトの文字列をタグに分ける（一覧の絞り込み用）。
/// 決まりは生成エンジンの kiln-core（prompt.rs の split_tags・normalize_tag、store.rs の image_tag_set、template.rs）と同じにする。
/// </summary>
public static partial class PromptTags
{
    // llm.rs の is_quality_tag と同じ（score_9 などは「score 」で始まるかで見る）
    static readonly HashSet<string> Quality =
        ["masterpiece", "best quality", "very aesthetic", "high quality", "highres", "absurdres", "8k", "4k", "ultra detailed"];

    public static string Normalize(string raw)
    {
        var t = raw.Trim().TrimStart('(', '[').TrimEnd(')', ']');
        var i = t.LastIndexOf(':');
        if (i >= 0 && float.TryParse(t.AsSpan(i + 1).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out _)) t = t[..i];
        return t.Trim().ToLowerInvariant().Replace('_', ' ');
    }

    public static IEnumerable<string> Split(string prompt) => prompt.Split(',', '\n')
        .Select(t => t.Trim())
        .Where(t => t.Length > 0 && !t.StartsWith("<lora:", StringComparison.Ordinal) && !t.StartsWith('{') && !t.StartsWith("__", StringComparison.Ordinal))
        .Select(Normalize)
        .Where(t => t.Length > 0);

    /// <summary>画像のタグ（プロンプトとタガーのタグ。品質タグと BREAK は除く。重なりなし）。</summary>
    public static List<string> OfImage(string positive, IEnumerable<string>? tagger = null)
    {
        var seen = new HashSet<string>();
        var list = new List<string>();
        foreach (var t in Split(BreakWord().Replace(positive, ",")).Concat((tagger ?? []).Select(Normalize)))
            if (t.Length > 0 && t != "break" && !Quality.Contains(t) && !t.StartsWith("score ", StringComparison.Ordinal) && seen.Add(t)) list.Add(t);
        return list;
    }

    /// <summary>本文の中の {変数}（出てきた順）。</summary>
    public static List<string> Variables(string text) => [.. Braces().Matches(text).Select(m => m.Groups[1].Value.Trim()).Where(n => n.Length is > 0 and <= 32).Distinct()];

    /// <summary>英語にする日本語があるか（訳さない __名前__・{名前}・&lt;lora:名前:0.8&gt; の中は見ない。llm.rs の protect と同じ）。</summary>
    public static bool HasJapanese(string text) => Angles().Replace(Braces().Replace(Underscores().Replace(text, " "), " "), " ")
        .Any(c => c is >= '\u3041' and <= '\u30ff' or >= '\u3400' and <= '\u9fff' or >= '\uff66' and <= '\uff9d');

    [GeneratedRegex("<[A-Za-z]+:[^<>]*>")]
    private static partial Regex Angles();

    /// <summary>本文の中の __ワイルドカード__（出てきた順）。</summary>
    public static List<string> Wildcards(string text) => [.. Underscores().Matches(text).Select(m => m.Groups[1].Value).Distinct()];

    [GeneratedRegex(@"(?<=^|[ \t\r\n,])BREAK(?=$|[ \t\r\n,])")] private static partial Regex BreakWord();
    [GeneratedRegex(@"\{([^,{}\n:]*)\}")] private static partial Regex Braces();
    [GeneratedRegex(@"__([^ ,\n]+?)__")] private static partial Regex Underscores();
}
