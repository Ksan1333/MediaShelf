using System.Text.RegularExpressions;

namespace MediaShelf.Core.Model;

/// <summary>
/// 時刻のない台本を、再生に合わせて出す字幕にする（2026-12-23 ユーザー希望「台本があるんですが、こういうのを字幕に対応させることは可能か」）。
/// 文は台本のもの（漢字が正しい）、時刻は文字起こしのもの。台本にない所は、聞き取った文をそのまま出す。
/// </summary>
public static partial class ScriptCaptions
{
    /// <summary>1 つの字幕に入れる、おおよその字数。</summary>
    private const int Short = 14, Long = 56;

    /// <summary>話す速さの上限（1 秒の字数）。合った行の間に、これより多く残っていれば、読んでいない所とみなす。</summary>
    private const double Fastest = 12;

    private const int TooShort = 700;

    /// <summary>言葉の時刻が分かっている文を、話し終わってから消すまでの長さと、いちばん短く出しておく長さ（ミリ秒）。</summary>
    private const int Lingers = 1200, Shortest = 1500;

    /// <summary>いちばんよく合う台本で作った字幕。どの台本も合わなければ null。</summary>
    public static IReadOnlyList<TimedLine>? Best(IEnumerable<string> scripts, IReadOnlyList<TimedLine> spoken)
    {
        (IReadOnlyList<string> Units, ScriptMatch Match)? best = null;
        foreach (var script in scripts)
        {
            var units = Split(script);
            var match = ScriptAlign.Match(units, spoken);
            if (match.IsGood && (best is null || match.Covered > best.Value.Match.Covered))
                best = (units, match);
        }
        return best is { } found ? Make(found.Units, found.Match, spoken) : null;
    }

    private static List<TimedLine> Make(IReadOnlyList<string> units, ScriptMatch match, IReadOnlyList<TimedLine> spoken)
    {
        var (starts, places, times) = (match.Starts, match.Places, new SpokenTimes(spoken));
        var known = Enumerable.Range(0, units.Count).Where(i => starts[i] is not null).ToList();
        var made = new List<TimedLine>();
        for (var k = 0; k < known.Count; k++)
        {
            var (at, start) = (known[k], starts[known[k]]!.Value);
            var next = k + 1 < known.Count ? known[k + 1] : -1;
            var until = next < 0 ? int.MaxValue : starts[next]!.Value;
            // 合った行の間に挟まれた、合わなかった行（聞き間違い・息づかい）は、字数で割り振る。
            // 話した言葉がその間に足りていれば、言葉の時刻で割り振る（間のあく所をまたいで、早く出さない）
            var between = next < 0 ? [] : Enumerable.Range(at, next - at).ToList();
            var letters = between.Sum(i => Weight(units[i]));
            var (place, spokenLetters) = (places[at]!.Value, next < 0 ? times.Text.Length - places[at]!.Value : places[next]!.Value - places[at]!.Value);
            if (between.Count > 1 && letters <= Fastest * (until - start) / 1000)
            {
                var before = 0;
                if (spokenLetters >= 0.4 * letters && times.IsExact(place))
                {
                    int PlaceAfter(int before) => times.NearLineStart(place + (int)((double)spokenLetters * before / letters));
                    int TimeAfter(int before) => Math.Clamp(times.At(PlaceAfter(before)), start, until);
                    foreach (var i in between)
                    {
                        var from = i == at ? start : TimeAfter(before);
                        before += Weight(units[i]);
                        // 合った行は、その行の字数だけ話している
                        var last = i == at ? Math.Min(PlaceAfter(before), place + Weight(units[at])) : PlaceAfter(before);
                        made.Add(new(from, Ending(from, i + 1 < next ? TimeAfter(before) : until, last, units[i]), units[i]));
                    }
                    continue;
                }
                foreach (var i in between)
                {
                    var from = start + (int)((until - start) * (double)before / letters);
                    before += Weight(units[i]);
                    made.Add(new(from, Math.Min(start + (int)((until - start) * (double)before / letters), from + Longest(units[i])), units[i]));
                }
            }
            else
                made.Add(new(start, Ending(start, until, place + Math.Min(spokenLetters, Weight(units[at])), units[at]), units[at]));
        }

        // 次の文が来るまで出しておくが、言葉の時刻が分かっていれば、話し終わって少ししたら消す
        int Ending(int from, int until, int place, string unit)
        {
            var end = Math.Min(until, from + Longest(unit));
            return place > 0 && times.IsExact(place - 1) ? Math.Min(end, Math.Max(from + Shortest, times.At(place - 1) + Lingers)) : end;
        }
        made = Join(made);
        // 台本の字幕が出ていない所で話していれば、聞き取った文で埋める
        var filled = new List<TimedLine>(made);
        foreach (var line in spoken)
        {
            var end = line.EndMs ?? line.StartMs + 3000;
            var shared = made.Sum(m => Math.Max(0, Math.Min(end, m.EndMs!.Value) - Math.Max(line.StartMs, m.StartMs)));
            if (line.Text.Trim().Length > 0 && shared < 0.3 * Math.Max(1, end - line.StartMs) && !made.Exists(m => m.StartMs >= line.StartMs && m.StartMs < end))
                filled.Add(line with { EndMs = end });
        }
        return [.. filled.OrderBy(l => l.StartMs)];
    }

    /// <summary>読む間もなく消えるもの（字数で割り振った短い文）は、続きの文とつなぐ。</summary>
    private static List<TimedLine> Join(List<TimedLine> lines)
    {
        var joined = new List<TimedLine>();
        foreach (var line in lines)
        {
            if (joined.Count > 0 && joined[^1] is var last && (last.EndMs - last.StartMs < TooShort || line.EndMs - line.StartMs < TooShort)
                && line.StartMs - last.EndMs < 200 && last.Text.Length + line.Text.Length <= Long)
                joined[^1] = new(last.StartMs, Math.Max(last.EndMs!.Value, line.EndMs!.Value), $"{last.Text} {line.Text}");
            else
                joined.Add(line);
        }
        return joined;
    }

    private static int Weight(string unit) => Math.Max(1, ScriptAlign.Letters(unit).Length);

    /// <summary>次の文が来なくても消すまでの長さ（ミリ秒）。</summary>
    private static int Longest(string unit) => Math.Clamp((Weight(unit) * 300) + 1500, 2500, 15000);

    /// <summary>ms に出す字幕の番号（なければ -1）。</summary>
    public static int At(IReadOnlyList<TimedLine> lines, double ms)
    {
        var (low, high) = (0, lines.Count);
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (lines[middle].StartMs <= ms)
                low = middle + 1;
            else
                high = middle;
        }
        return low > 0 && ms < (lines[low - 1].EndMs ?? (low < lines.Count ? lines[low].StartMs : lines[low - 1].StartMs + 5000)) ? low - 1 : -1;
    }

    /// <summary>台本を、声に出す文だけにして、字幕の長さに分ける（ト書き・効果音の括弧は外す。「」があれば中だけ）。</summary>
    public static IReadOnlyList<string> Split(string script)
    {
        var units = new List<string>();
        foreach (var line in script.Split('\n'))
        {
            var said = ScriptAlign.Said(line).Trim();
            var current = "";
            foreach (Match part in Sentence().Matches(said))
            {
                if (current.Length > 0 && current.Length + part.Length > Long)
                    Add();
                current += part.Value;
                if (current.Length >= Short)
                    Add();
            }
            Add();

            void Add()
            {
                if (ScriptAlign.Letters(current).Length > 0)
                    units.Add(current.Trim());
                current = "";
            }
        }
        return units;
    }

    // 句点・感嘆符・三点リーダーまで。長い文は読点でも切る
    [GeneratedRegex(@"[^。！？!?…]{0,40}[。！？!?…♡♥～~」]+\s*|[^。！？!?…]{20,40}[、，]|[^。！？!?…]{1,40}")]
    private static partial Regex Sentence();
}
