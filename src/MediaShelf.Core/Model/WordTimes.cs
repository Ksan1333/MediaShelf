using System.Globalization;
using System.Text;

namespace MediaShelf.Core.Model;

/// <summary>
/// 聞き取った 1 行の中の、言葉ごとの時刻（2026-12-24 ユーザー報告「字幕と実際の時間がずれてることがある」。Whisper の行の始まりは前の行の終わりなので、
/// 間があると声より何秒も早い）。「字数|字の場所:ミリ秒 字の場所:ミリ秒 …」の形で残す。字の場所は、文字と数字だけにそろえた文（<see cref="ScriptAlign.Letters"/>）の中、
/// ミリ秒は行の始まりから。
/// </summary>
public static class WordTimes
{
    /// <summary>最後の言葉のあと、1 字を話すのにかかるとみなす長さ（ミリ秒）。</summary>
    private const int PerLetter = 150;

    public static string? Write(int letters, IReadOnlyList<(int Letter, int Ms)> words)
    {
        if (letters <= 0 || words.Count == 0)
            return null;
        var text = new StringBuilder().Append(CultureInfo.InvariantCulture, $"{letters}|");
        for (var i = 0; i < words.Count; i++)
            text.Append(CultureInfo.InvariantCulture, $"{(i > 0 ? " " : "")}{words[i].Letter}:{words[i].Ms}");
        return text.ToString();
    }

    /// <summary>
    /// 行の中の字の場所の時刻（行の始まりからのミリ秒）。言葉の時刻がなければ null。
    /// 書き方を直して字数が変わった行は、割合で合わせる。
    /// </summary>
    public static int? At(string? words, int letter, int letters)
    {
        if (words is null || words.IndexOf('|') is not (> 0 and var bar) || !int.TryParse(words.AsSpan(0, bar), CultureInfo.InvariantCulture, out var total) || letters <= 0)
            return null;
        var place = (double)letter * total / letters;
        (double Letter, int Ms)? before = null;
        foreach (var part in words[(bar + 1)..].Split(' '))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0 || !int.TryParse(part.AsSpan(0, colon), CultureInfo.InvariantCulture, out var at) || !int.TryParse(part.AsSpan(colon + 1), CultureInfo.InvariantCulture, out var ms))
                return null;
            if (at >= place)
                return before is not { } b || at <= b.Letter ? ms : b.Ms + (int)((ms - b.Ms) * (place - b.Letter) / (at - b.Letter));
            before = (at, ms);
        }
        return before is { } last ? last.Ms + (int)((place - last.Letter) * PerLetter) : null;
    }
}
