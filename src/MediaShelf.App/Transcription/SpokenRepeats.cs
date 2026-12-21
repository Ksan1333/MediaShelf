using System.Text.RegularExpressions;
using MediaShelf.Data;

namespace MediaShelf.App.Transcription;

/// <summary>
/// 同じ字・同じ言葉の長い繰り返しを縮める（2026-12-21: 叫び声や BGM で、Whisper が 30 秒の窓を「あああ…」600 字・「イエス、」50 回で埋めた）。
/// 5 回以上続く同じ言葉・同じ字（6 字まで）は 4 回と「…」に、それでも残る 7 字以上の同じ字は 6 字と「…」にする。すべての作品の起こした文に当てる。
/// </summary>
public static partial class SpokenRepeats
{
    public static IReadOnlyList<SpokenLine> Shorten(IReadOnlyList<SpokenLine> lines) => [.. lines.Select(l => l with { Text = Shorten(l.Text) })];

    internal static string Shorten(string text)
    {
        text = RepeatedWord().Replace(text, m =>
        {
            var unit = m.Groups["u"].Value;
            var word = m.Groups["w"].Value;
            var tail = m.Groups["tail"].Value;
            return unit + unit + unit + word + "…" + (word.StartsWith(tail, StringComparison.Ordinal) ? "" : tail); // 窓の終わりで切れた言葉（「イエ」）は捨てる
        });
        text = RepeatedChar().Replace(text, m => new string(m.Groups[1].Value[0], 6) + "…");
        return Dots().Replace(text, "…");
    }

    [GeneratedRegex(@"(?<u>(?<w>[^\s、,。.…]{1,6}?)[、,\s]?)\k<u>{4,}(?<tail>[^\s、,。.…]{0,5})")]
    private static partial Regex RepeatedWord();

    [GeneratedRegex(@"(.)\1{6,}")]
    private static partial Regex RepeatedChar();

    [GeneratedRegex(@"…{2,}")]
    private static partial Regex Dots();
}
