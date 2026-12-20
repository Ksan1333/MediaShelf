using System.Text;

namespace MediaShelf.Core.Catalog;

/// <summary>中身の文字で探すときの、文字のそろえ方と、合った所の抜き出し（docs/design/features/search.md の A）。</summary>
public static class ContentSearch
{
    /// <summary>
    /// 索引に入れる形。全角・半角をそろえ、空白を 1 つにする。日本語の字の間の空白と改行は除く（PDF や画像の文字は行の途中で切れるので）。
    /// </summary>
    public static string Clean(string text)
    {
        var source = Repair(text).Normalize(NormalizationForm.FormKC);
        var clean = new StringBuilder(source.Length);
        var gap = false;
        foreach (var c in source)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c) || c is '\u200B' or '\u00AD' or '\uFEFF' or '\uFFFE')
            {
                gap = true;
                continue;
            }
            if (gap && clean.Length > 0 && !(IsJapanese(clean[^1]) && IsJapanese(c)))
                clean.Append(' ');
            gap = false;
            clean.Append(c);
        }
        return clean.ToString();
    }

    /// <summary>空白で分けた言葉。1 文字だけの検索は多く合いすぎるので、空にする。</summary>
    public static IReadOnlyList<string> Terms(string query)
    {
        // 日本語の間の空白は言葉の区切りなので、分けてからそろえる
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Clean).Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return terms.Sum(t => t.Length) < 2 ? [] : terms;
    }

    /// <summary>合った所の前後の文。Marks は印を付ける場所（始まりと長さ）。</summary>
    public static (string Text, IReadOnlyList<(int Start, int Length)> Marks) Excerpt(string text, IReadOnlyList<string> terms, int around = 20)
    {
        var first = terms.Select(t => (At: text.IndexOf(t, StringComparison.OrdinalIgnoreCase), t.Length)).Where(m => m.At >= 0).DefaultIfEmpty((0, 0)).Min();
        var start = Math.Max(0, first.Item1 - around);
        var end = Math.Min(text.Length, first.Item1 + first.Item2 + around);
        // 絵文字などの 2 つ組を切らない
        if (start > 0 && char.IsLowSurrogate(text[start]))
            start--;
        if (end < text.Length && char.IsLowSurrogate(text[end]))
            end++;
        var head = start > 0 ? "…" : "";
        var cut = head + text[start..end] + (end < text.Length ? "…" : "");
        var marks = new List<(int Start, int Length)>();
        foreach (var term in terms)
            for (var at = cut.IndexOf(term, StringComparison.OrdinalIgnoreCase); at >= 0; at = cut.IndexOf(term, at + term.Length, StringComparison.OrdinalIgnoreCase))
                if (!marks.Any(m => at < m.Start + m.Length && m.Start < at + term.Length))
                    marks.Add((at, term.Length));
        marks.Sort();
        return (cut, marks);
    }

    private static bool IsJapanese(char c) => c is >= '\u3000' and <= '\u30FF' or >= '\u3400' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFFEF';

    /// <summary>片方だけの 2 つ組（壊れた PDF にある）は、そろえる前に置き換える（そのままだと Normalize が失敗する）。</summary>
    private static string Repair(string text)
    {
        for (var i = 0; i < text.Length; i++)
            if (char.IsSurrogate(text[i]) && !(char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[++i])))
                return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
        return text;
    }
}
