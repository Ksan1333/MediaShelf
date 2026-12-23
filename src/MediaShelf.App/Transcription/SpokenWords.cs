using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediaShelf.Core.Model;
using MediaShelf.Data;

namespace MediaShelf.App.Transcription;

/// <summary>声の判定が残した 1 区間（秒）: 元の音の中の始まり・終わりと、声だけをつないだ音の中の始まり・終わり。</summary>
internal sealed partial record SpokenPiece(double From, double To, double JoinedFrom, double JoinedTo)
{
    /// <summary>whisper-cli の「vad_segment_info: orig_start: 14.74, orig_end: 109.58, vad_start: 0.00, vad_end: 94.84」の行。ほかの行は null。</summary>
    public static SpokenPiece? Parse(string line) => Pattern().Match(line) is { Success: true } m ? new(Number(m, 1), Number(m, 2), Number(m, 3), Number(m, 4)) : null;

    private static double Number(Match match, int group) => double.Parse(match.Groups[group].Value, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"vad_segment_info: orig_start: ([\d.]+), orig_end: ([\d.]+), vad_start: ([\d.]+), vad_end: ([\d.]+)")]
    private static partial Regex Pattern();
}

/// <summary>
/// whisper-cli の言葉ごとの時刻（t_dtw。10 ミリ秒の単位）を、行の始まり・終わりと、行の中の言葉の時刻にする。
/// t_dtw は声だけをつないだ音の中の時刻なので、声の区間の表で元の音の時刻に直す（行の時刻は whisper-cli が直して出す）。
/// </summary>
internal static class SpokenWords
{
    /// <summary>言葉の時刻は声の出始めより少し遅いので、これだけ早く出す（ミリ秒）。</summary>
    private const int Early = 200;

    /// <summary>行の時刻からこれより外れた言葉の時刻は使わない（ミリ秒）。</summary>
    private const int TooFar = 2000;

    /// <summary>話し終わったあと、行の終わりとみなすまで（最後の言葉を話す長さと、次の行まで出しておく長さ。ミリ秒）。</summary>
    private const int LastWord = 500, Lingers = 2500;

    public static SpokenLine Place(SpokenLine line, JsonElement part, IReadOnlyList<SpokenPiece> voices)
    {
        if (!part.TryGetProperty("tokens", out var tokens) || tokens.ValueKind != JsonValueKind.Array)
            return line;
        var words = new List<(int Letter, int Ms)>();
        var at = 0;
        foreach (var token in tokens.EnumerateArray())
        {
            var word = token.GetProperty("text").GetString()!.Trim();
            // 文字の途中で切れた言葉（1 字が 2 つに分かれたもの）と、印（[_BEG_] など）は飛ばす
            if (word.Length == 0 || word.StartsWith("[_", StringComparison.Ordinal) || word.Contains('\uFFFD', StringComparison.Ordinal)
                || !token.TryGetProperty("t_dtw", out var time) || time.GetInt32() is not (>= 0 and var ticks))
                continue;
            var found = line.Text.IndexOf(word, at, Math.Min(line.Text.Length - at, word.Length + 12), StringComparison.Ordinal);
            if (found < 0)
                continue;
            at = found + word.Length;
            var ms = Original(ticks * 10, voices);
            if (ScriptAlign.Letters(word).Length > 0 && (words.Count == 0 || ms >= words[^1].Ms))
                words.Add((ScriptAlign.Letters(line.Text[..found]).Length, ms));
        }
        if (words.Count == 0 || words[0].Ms < line.StartMs - TooFar || words[^1].Ms > line.EndMs + TooFar)
            return line;
        var start = Math.Max(0, words[0].Ms - Early);
        var end = Math.Clamp(line.EndMs, words[^1].Ms + LastWord, words[^1].Ms + Lingers);
        return new(start, end, line.Text, WordTimes.Write(ScriptAlign.Letters(line.Text).Length, [.. words.Select(w => (w.Letter, Math.Max(0, w.Ms - Early - start)))]));
    }

    /// <summary>始まりが前の行より早くならないようにし、終わりは次の行の始まりまでにする。</summary>
    public static IReadOnlyList<SpokenLine> Tidy(IReadOnlyList<SpokenLine> lines)
    {
        if (lines.All(l => l.Words is null))
            return lines;
        var tidy = lines.ToArray();
        for (var i = 1; i < tidy.Length; i++)
            if (tidy[i].StartMs < tidy[i - 1].StartMs)
                tidy[i] = tidy[i] with { StartMs = tidy[i - 1].StartMs };
        for (var i = 0; i < tidy.Length; i++)
            tidy[i] = tidy[i] with { EndMs = Math.Max(tidy[i].StartMs, i + 1 < tidy.Length ? Math.Min(tidy[i].EndMs, tidy[i + 1].StartMs) : tidy[i].EndMs) };
        return tidy;
    }

    private static int Original(int ms, IReadOnlyList<SpokenPiece> voices)
    {
        if (voices.Count == 0)
            return ms;
        var second = ms / 1000.0;
        var piece = voices.FirstOrDefault(v => second <= v.JoinedTo + 0.1) ?? voices[^1]; // 区間の間には 0.2 秒の無音が入っている
        return (int)((piece.From + Math.Clamp(second - piece.JoinedFrom, 0, piece.To - piece.From)) * 1000);
    }
}
