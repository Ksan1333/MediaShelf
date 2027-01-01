using System.Globalization;
using System.Text.RegularExpressions;

namespace MediaShelf.Core.Model;

/// <summary>時刻の付いた 1 文。</summary>
/// <param name="Words">言葉ごとの時刻（<see cref="WordTimes"/>。聞き取った文だけ。時刻を出せなかった行は空、残すようになる前に聞き取った行は null）。</param>
public sealed record TimedLine(int StartMs, int? EndMs, string Text, string? Words = null);

/// <summary>字幕・歌詞のファイル（.lrc・.srt・.vtt・.ass・.ssa）を、時刻の付いた文にする。</summary>
public static partial class TimedText
{
    private static readonly string[] Extensions = [".lrc", ".srt", ".vtt", ".ass", ".ssa"];

    public static bool IsTimedText(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>始まりの早い順に返す。読めない行は飛ばす。</summary>
    public static IReadOnlyList<TimedLine> Parse(string text, string path)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        var found = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".lrc" => Lyrics(lines),
            ".ass" or ".ssa" => Dialogue(lines),
            ".vtt" => [.. Cues(lines).Select(l => l with { Text = System.Net.WebUtility.HtmlDecode(l.Text).Replace('\u00a0', ' ') })], // 「&amp;」「&nbsp;」などの書き方を戻す
            _ => Cues(lines),
        };
        return [.. found.OrderBy(l => l.StartMs)];
    }

    /// <summary>
    /// 曲の字幕か（「01 はじまり.mp3」と「01 はじまり.lrc」「01 はじまり.ja.srt」「01 はじまり.mp3.vtt」。フォルダーは見ない）。
    /// </summary>
    public static bool BelongsTo(string subtitle, string track)
    {
        var (name, file) = (Path.GetFileNameWithoutExtension(subtitle), Path.GetFileName(track));
        var bare = Path.GetFileNameWithoutExtension(file);
        return Same(name, bare) || Same(name, file) || Language().Replace(name, "") is var plain && (Same(plain, bare) || Same(plain, file));

        static bool Same(string a, string b) => a.Length > 0 && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 中国語か韓国語の字幕か（字のほとんどが漢字かハングルで、かながほぼない）。日本語の作品に、訳した字幕だけが付いていることがある。
    /// 短くて分からないもの・日本語と並べて書いたものは false。
    /// </summary>
    public static bool IsTranslated(IEnumerable<TimedLine> lines)
    {
        var (kana, other) = (0, 0);
        foreach (var c in lines.SelectMany(l => l.Text))
        {
            if (c is >= 'ぁ' and <= 'ん' or >= 'ァ' and <= 'ヶ') kana++;
            else if (c is >= '一' and <= '鿿' or >= '가' and <= '힣') other++;
        }
        return other >= 20 && kana * 20 < other;
    }

    private static List<TimedLine> Lyrics(string[] lines)
    {
        var offset = 0;
        var marks = new List<(int At, string Text)>();
        foreach (var line in lines)
        {
            if (Offset().Match(line) is { Success: true } shift && int.TryParse(shift.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ms))
                offset = ms;
            var times = LyricTime().Matches(line);
            if (times.Count == 0)
                continue;
            var words = WordTime().Replace(LyricTime().Replace(line, ""), "").Trim();
            foreach (Match time in times)
            {
                if (Clock("0", time.Groups[1].Value, time.Groups[2].Value, time.Groups[3].Value) is { } at)
                    marks.Add((Math.Max(0, at - offset), words));
            }
        }
        marks = [.. marks.OrderBy(m => m.At)];
        var made = new List<TimedLine>();
        for (var i = 0; i < marks.Count; i++)
        {
            if (marks[i].Text.Length > 0) // 空の行は、前の文の終わり
                made.Add(new(marks[i].At, i + 1 < marks.Count ? marks[i + 1].At : null, marks[i].Text));
        }
        return made;
    }

    private static List<TimedLine> Cues(string[] lines)
    {
        var made = new List<TimedLine>();
        for (var i = 0; i < lines.Length; i++)
        {
            if (CueTime().Match(lines[i]) is not { Success: true } time
                || Clock(time.Groups[1].Value, time.Groups[2].Value, time.Groups[3].Value, time.Groups[4].Value) is not { } start
                || Clock(time.Groups[5].Value, time.Groups[6].Value, time.Groups[7].Value, time.Groups[8].Value) is not { } end)
                continue;
            var words = new List<string>();
            while (i + 1 < lines.Length && lines[i + 1].Trim() is { Length: > 0 } next && !CueTime().IsMatch(next))
            {
                words.Add(Tags().Replace(next, "").Trim());
                i++;
            }
            // 行と行の間に空の行がない .srt: 次の行の番号まで読んでいるので外す
            if (words.Count > 0 && i + 1 < lines.Length && CueTime().IsMatch(lines[i + 1]) && words[^1].All(char.IsAsciiDigit))
                words.RemoveAt(words.Count - 1);
            if (string.Join(' ', words.Where(w => w.Length > 0)) is { Length: > 0 } said)
                made.Add(new(start, end, said));
        }
        return made;
    }

    private static List<TimedLine> Dialogue(string[] lines)
    {
        string[] columns = ["layer", "start", "end", "style", "name", "marginl", "marginr", "marginv", "effect", "text"];
        var inEvents = false;
        var made = new List<TimedLine>();
        foreach (var line in lines)
        {
            if (line.StartsWith('['))
                inEvents = line.StartsWith("[Events]", StringComparison.OrdinalIgnoreCase);
            else if (inEvents && line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                columns = [.. line[7..].Split(',').Select(c => c.Trim().ToLowerInvariant())];
            else if (line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                var cells = line[9..].Split(',', columns.Length); // 文の中の「,」は分けない
                if (cells.Length < columns.Length || Cell("start") is not { } from || Cell("end") is not { } to || Cell("text") is not { } raw)
                    continue;
                var words = Tags().Replace(raw.Replace("\\N", " ", StringComparison.OrdinalIgnoreCase).Replace("\\h", " ", StringComparison.Ordinal), "").Trim();
                if (words.Length > 0 && Time(from) is { } start && Time(to) is { } end)
                    made.Add(new(start, end, words));

                string? Cell(string name) => Array.IndexOf(columns, name) is >= 0 and var at ? cells[at].Trim() : null;
            }
        }
        return made;

        static int? Time(string value) => value.Split(':', '.') is [var h, var m, var s, var part] ? Clock(h, m, s, part) : null;
    }

    private static int? Clock(string hours, string minutes, string seconds, string part)
    {
        if (!int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var m) || !int.TryParse(seconds, NumberStyles.None, CultureInfo.InvariantCulture, out var s))
            return null;
        _ = int.TryParse(hours, NumberStyles.None, CultureInfo.InvariantCulture, out var h);
        _ = int.TryParse(part.PadRight(3, '0')[..3], NumberStyles.None, CultureInfo.InvariantCulture, out var ms);
        var total = (((h * 60L) + m) * 60 + s) * 1000 + ms;
        return total <= int.MaxValue ? (int)total : null;
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex LyricTime();

    [GeneratedRegex(@"<\d{1,3}:\d{1,2}(?:[.:]\d{1,3})?>")]
    private static partial Regex WordTime();

    [GeneratedRegex(@"^\s*\[offset:\s*([+-]?\d{1,7})\s*\]", RegexOptions.IgnoreCase)]
    private static partial Regex Offset();

    [GeneratedRegex(@"(?:(\d{1,3}):)?(\d{1,2}):(\d{1,2})[.,](\d{1,3})\s*-->\s*(?:(\d{1,3}):)?(\d{1,2}):(\d{1,2})[.,](\d{1,3})")]
    private static partial Regex CueTime();

    [GeneratedRegex(@"<[^>]{0,200}>|\{[^}]{0,400}\}")]
    private static partial Regex Tags();

    [GeneratedRegex(@"[._-](?:ja|jp|jpn|en|eng|zh|chs|cht|ko)(?:-[a-z]{2,4})?$", RegexOptions.IgnoreCase)]
    private static partial Regex Language();
}
