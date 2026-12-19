using System.Text;
using System.Text.Json;

namespace MediaShelf.App.Create;

/// <summary>
/// 未成年を示す言葉と 18 歳未満の年齢を、依頼の文から探す（ほかのアプリの依頼で使う）。
/// 言葉の表（minor_terms.json）と見分け方は Deneb（Altair の crates/deneb-core/src/character/mod.rs の minor_hits）と同じ。変えるときは両方を直す。
/// </summary>
internal static class MinorTerms
{
    private const int Adult = 18;

    private sealed record Table(string[] Terms, string[] Words, string[] Allow);

    private static readonly Lazy<Table> Terms = new(() =>
    {
        using var stream = typeof(MinorTerms).Assembly.GetManifestResourceStream("MediaShelf.minor_terms.json")!;
        return JsonSerializer.Deserialize<Table>(stream, JsonSerializerOptions.Web)!;
    });

    private static readonly string[] Past = ["の頃", "のころ", "の時", "のとき", "頃", "ころ", "から"];
    private static readonly string[] EnglishAges = [" years old", " year old", "-year-old", " yo ", " y/o"];

    public static IReadOnlyList<string> Hits(string text)
    {
        var t = Fold(text);
        foreach (var allowed in Terms.Value.Allow)
            t = t.Replace(allowed, "／", StringComparison.Ordinal);
        return [.. Terms.Value.Terms.Where(w => t.Contains(w, StringComparison.Ordinal)).Concat(Terms.Value.Words.Where(w => HasWord(t, w))).Concat(YoungAges(t)).Distinct()];
    }

    /// <summary>全角の英数字を半角に、英字を小文字にそろえる。</summary>
    private static string Fold(string text)
    {
        var made = new StringBuilder(text.Length);
        foreach (var c in text)
            made.Append(c is >= '！' and <= '～' ? (char)(c - 0xFEE0) : c == '\u3000' ? ' ' : c);
        return made.ToString().ToLowerInvariant();
    }

    private static IEnumerable<int> Places(string text, string word)
    {
        for (var at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + word.Length, StringComparison.Ordinal))
            yield return at;
    }

    /// <summary>英単語の切れ目で探す（「kidnap」の kid などに当てない。複数形の s は許す）。</summary>
    private static bool HasWord(string text, string word) => Places(text, word).Any(at =>
    {
        var after = at + word.Length;
        if (after < text.Length && text[after] == 's')
            after++;
        return !(at > 0 && char.IsAsciiLetterOrDigit(text[at - 1])) && !(after < text.Length && char.IsAsciiLetterOrDigit(text[after]));
    });

    /// <summary>「17歳」「十七才」「17 years old」のような 18 歳未満の年齢。昔の話（「〜歳の頃」など）は除く。</summary>
    private static IEnumerable<string> YoungAges(string t)
    {
        for (var i = 0; i < t.Length; i++)
        {
            if (t[i] is not ('歳' or '才') || Past.Any(p => t.AsSpan(i + 1).StartsWith(p, StringComparison.Ordinal)))
                continue;
            var head = t[..i].TrimEnd();
            if ((Number(Trailing(head, char.IsAsciiDigit)) ?? KanjiNumber(Trailing(head, "〇一二三四五六七八九十".Contains))) is < Adult and var n)
                yield return $"{n}歳";
        }
        foreach (var marker in EnglishAges)
            foreach (var at in Places(t, marker))
                if (Number(Trailing(t[..at], char.IsAsciiDigit)) is < Adult and var n)
                    yield return n + marker.TrimEnd();
    }

    private static string Trailing(string head, Func<char, bool> match)
    {
        var start = head.Length;
        while (start > 0 && match(head[start - 1]))
            start--;
        return head[start..];
    }

    private static long? Number(string digits) => long.TryParse(digits, out var n) ? n : null;

    /// <summary>漢数字（九十九まで）を数にする。</summary>
    private static long? KanjiNumber(string s)
    {
        if (s.Length == 0)
            return null;
        static int Digit(char c) => "〇一二三四五六七八九".IndexOf(c);
        if (s.IndexOf('十') is var ten and >= 0)
            return (ten == 0 ? 1 : Digit(s[ten - 1])) * 10 + (ten == s.Length - 1 ? 0 : Math.Max(0, Digit(s[ten + 1])));
        return s.Length > 9 ? null : s.Aggregate(0L, (n, c) => n * 10 + Digit(c));
    }
}
