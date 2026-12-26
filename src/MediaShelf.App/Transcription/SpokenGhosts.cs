using System.Text.RegularExpressions;
using MediaShelf.Core.Model;
using MediaShelf.Data;

namespace MediaShelf.App.Transcription;

/// <summary>
/// 誰も言っていないのに Whisper が作り出した文を外す（2026-12-26 ユーザー指摘「字幕が変」）。声の判定なしで聞き直した動画では、息や物音だけの所が
/// 「おやすみなさい」（30 秒出たまま）や、同じ文の 10 回の繰り返しで埋まっていた。記録は変えず、読むときに外す。
/// 本当に言ったかもしれないもの（短い挨拶・ファイルに 1 回だけの挨拶）と、声や喘ぎの行は残す。
/// </summary>
public static partial class SpokenGhosts
{
    /// <summary>挨拶を言うのにかかるはずのない長さ（ミリ秒。全作品の記録では、本当の挨拶は 4 秒未満、作り出したものは 8 秒以上に分かれた）。</summary>
    private const int TooLong = 8000;

    /// <summary>1 つの挨拶の中で、言葉の時刻がこれより散らばっていたら、言っていない（ミリ秒）。</summary>
    private const int TooScattered = 3000;

    /// <summary>1 回だけの長い挨拶は、消さずにこの長さだけ出す（ミリ秒）。</summary>
    private const int GreetingShown = 4000;

    /// <summary>同じ文がこれだけ続いたら、作り出した文。</summary>
    private const int Run = 4;

    /// <summary>作り出した文の並びから、これより近い行は、似た文も外す（ミリ秒）。</summary>
    private const int Near = 3000;

    public static IReadOnlyList<SpokenLine> Remove(IReadOnlyList<SpokenLine> lines)
    {
        var letters = lines.Select(l => ScriptAlign.Letters(l.Text)).ToArray();
        var gone = new bool[lines.Count];
        for (var i = 0; i < lines.Count; i++)
            gone[i] = Silence().IsMatch(lines[i].Text) || Credit().IsMatch(lines[i].Text);

        for (var from = 0; from < lines.Count;)
        {
            var to = from + 1;
            while (to < lines.Count && letters[to] == letters[from])
                to++;
            if (to - from >= Run && IsSentence(lines[from].Text, letters[from]))
            {
                for (var i = from; i < to; i++)
                    gone[i] = true;
                for (var i = from - 1; i >= 0 && lines[i + 1].StartMs - lines[i].EndMs <= Near && IsLike(i, from); i--)
                    gone[i] = true;
                for (var i = to; i < lines.Count && lines[i].StartMs - lines[i - 1].EndMs <= Near && IsLike(i, from); i++)
                    gone[i] = true;
            }
            from = to;
        }

        var greetings = Enumerable.Range(0, lines.Count).Where(i => Greeting().IsMatch(letters[i])
            && (lines[i].EndMs - lines[i].StartMs >= TooLong || Scattered(lines[i]))).ToLookup(i => letters[i], StringComparer.Ordinal);
        var shortened = new HashSet<int>();
        foreach (var same in greetings)
            foreach (var i in same)
                if (same.Skip(1).Any() || Scattered(lines[i]))
                    gone[i] = true;
                else
                    shortened.Add(i);

        if (shortened.Count == 0 && !gone.Contains(true))
            return lines;
        return [.. lines.Select((l, i) => shortened.Contains(i) ? l with { EndMs = l.StartMs + GreetingShown } : l).Where((_, i) => !gone[i])];

        bool IsLike(int i, int ghost) => Greeting().IsMatch(letters[i]) || CommonEnd(letters[i], letters[ghost]) * 10 >= letters[ghost].Length * 6;
    }

    /// <summary>続けて何度も言うはずのない長さの文か。♡ や濁点の付いた声と、同じ字の並び（「ああああ」）は違う。</summary>
    private static bool IsSentence(string text, string letters) =>
        letters.Length >= (letters.All(char.IsAscii) ? 20 : 10) && !text.Contains('♡') && !text.Contains('゛') && letters.Distinct().Count() > 4;

    private static bool Scattered(SpokenLine line)
    {
        if (line.Words is not { Length: > 0 } words)
            return false;
        var times = words[(words.IndexOf('|') + 1)..].Split(' ').Select(w => int.TryParse(w.AsSpan(w.IndexOf(':') + 1), System.Globalization.CultureInfo.InvariantCulture, out var ms) ? ms : 0).ToList();
        return times.Max() - times.Min() >= TooScattered;
    }

    private static int CommonEnd(string a, string b)
    {
        var n = 0;
        while (n < a.Length && n < b.Length && a[^(n + 1)] == b[^(n + 1)])
            n++;
        return n;
    }

    [GeneratedRegex(@"^[\s…。、．.,・?？!！]*$")]
    private static partial Regex Silence();

    /// <summary>字幕を作った人の名前など。学習に使われた動画の字幕にあったもので、動画の中では言わない。</summary>
    [GeneratedRegex(@"この動画は字幕作成者|Amara\.org|^\s*(Subtitles|Subtitled|Captions) by |^\s*Teksting av ", RegexOptions.IgnoreCase)]
    private static partial Regex Credit();

    /// <summary>動画の終わりの挨拶（<see cref="ScriptAlign.Letters"/> で字だけにした形）。</summary>
    [GeneratedRegex(@"^(おやすみなさい|(最後まで)?ご[視清]聴(いただき)?ありがとうございま(した|す)|お疲れ様でした|(また)?次の動画でお会いしましょう|チャンネル登録を?(よろしく)?お願い(いた)?します)$")]
    private static partial Regex Greeting();
}
