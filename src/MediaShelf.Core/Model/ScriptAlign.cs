using System.Text;
using System.Text.RegularExpressions;
using MediaShelf.Core.Catalog;

namespace MediaShelf.Core.Model;

/// <summary>台本の行ごとの、始まりの時刻（合わなかった行は null）。</summary>
/// <param name="Covered">話した言葉のうち、台本と合った割合（0〜1）。</param>
public sealed record ScriptMatch(IReadOnlyList<int?> Starts, double Covered)
{
    /// <summary>合った行の始まりの、話した言葉の中の場所（<see cref="SpokenTimes"/> の字の場所。合わなかった行は null）。</summary>
    public IReadOnlyList<int?> Places { get; init; } = [];

    public int Count => Starts.Count(s => s is not null);

    /// <summary>この台本で読んでいる曲だと言えるか。1 つの台本に全部の曲が入っていることがあるので、台本の側の割合では見ない。</summary>
    public bool IsGood => Count >= 2 && Covered >= 0.15;
}

/// <summary>
/// 台本（時刻のない文）の行に、字幕・文字起こしの時刻を付ける。
/// 文字起こしは聞き間違い・漢字とかなの違いがあるので、3 文字ずつのつながりが同じ所を拾い、前から後ろへ順に進むいちばん長い並びを残す。
/// </summary>
public static partial class ScriptAlign
{
    private const int Gram = 3;

    /// <summary>これより多く出てくる 3 文字（「あああ」など）は、場所の手がかりにしない。</summary>
    private const int MostRepeats = 6;

    /// <summary>ゆっくり話すときの、1 字の長さ（ミリ秒）。</summary>
    private const int SlowLetter = 250;

    public static ScriptMatch Match(IReadOnlyList<string> script, IReadOnlyList<TimedLine> spoken)
    {
        var starts = new int?[script.Count];
        var (read, readLines) = Join(script.Select(Spoken));
        var times = new SpokenTimes(spoken);
        var said = times.Text;
        if (read.Length < Gram || said.Length < Gram)
            return new(starts, 0);

        var chain = Chain(Pairs(read, said));
        var covered = new bool[said.Length];
        var at = 0;
        var kept = new List<(int Line, int Place, int Ms, int Length)>();
        var places = new int?[script.Count];
        for (var line = 0; line < script.Count; line++)
        {
            var (from, to) = (readLines[line], readLines[line + 1]);
            while (at < chain.Count && chain[at].Read < from)
                at++;
            var first = at;
            while (at < chain.Count && chain[at].Read < to)
                at++;
            if (at == first)
                continue;
            // 離れた所に偶然合ったものを外す: 行の中のずれの真ん中から遠いもの
            var shifts = chain.GetRange(first, at - first).Select(p => p.Said - p.Read).Order().ToList();
            var middle = shifts[shifts.Count / 2];
            var near = chain.GetRange(first, at - first).Where(p => Math.Abs(p.Said - p.Read - middle) <= Math.Max(10, (to - from) / 2)).ToList();
            var matched = 0;
            var end = from;
            foreach (var (r, _) in near)
            {
                var stop = Math.Min(to, r + Gram);
                matched += Math.Max(0, stop - Math.Max(end, r));
                end = Math.Max(end, stop);
            }
            if (matched < Gram || matched < 8 && matched < 0.34 * (to - from))
                continue;
            foreach (var (_, s) in near)
                Array.Fill(covered, true, s, Gram);
            // 行の初めの、合わなかった字（漢字とかな・聞き間違い）の分だけ前へ戻る。偶然合ったものを基準にしない
            var anchor = near.Find(p => Math.Abs(p.Said - p.Read - middle) <= 3);
            var unread = anchor.Read - from;
            var begin = times.NearLineStart(Math.Clamp(anchor.Said - unread, 0, said.Length - 1));
            var ms = times.At(begin);
            // 言葉の時刻が分かっていれば、間をまたいで前の文の終わりまでは戻らない
            if (times.IsExact(anchor.Said))
                ms = Math.Max(ms, times.At(anchor.Said) - (unread * SlowLetter) - 300);
            kept.Add((line, begin, ms, to - from));
        }

        var last = 0;
        for (var i = 0; i < kept.Count; i++)
        {
            var (line, place, ms, length) = kept[i];
            var alone = (i == 0 || line - kept[i - 1].Line > 12) && (i == kept.Count - 1 || kept[i + 1].Line - line > 12);
            if (alone && length < 14)
                continue; // 近くにほかの合った行がない短い行は、偶然とみなす
            places[line] = place;
            starts[line] = last = Math.Max(last, ms);
        }
        return new(starts, covered.Count(c => c) / (double)said.Length) { Places = places };
    }

    /// <summary>今読んでいる行（始まりが今より前の、最後の行）。まだ始まっていなければ -1。</summary>
    public static int LineAt(IReadOnlyList<int?> starts, double ms)
    {
        var found = -1;
        for (var i = 0; i < starts.Count; i++)
        {
            if (starts[i] is not { } start)
                continue;
            if (start > ms)
                break;
            found = i;
        }
        return found;
    }

    /// <summary>同じ 3 文字の場所の組（台本の順、同じ場所では話した側の後ろから）。</summary>
    private static List<(int Read, int Said)> Pairs(string read, string said)
    {
        var places = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i + Gram <= said.Length; i++)
        {
            var key = said.Substring(i, Gram);
            if (!places.TryGetValue(key, out var list))
                places[key] = list = [];
            list.Add(i);
        }
        var uses = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i + Gram <= read.Length; i++)
            uses[read.Substring(i, Gram)] = uses.GetValueOrDefault(read.Substring(i, Gram)) + 1;
        var pairs = new List<(int, int)>();
        for (var i = 0; i + Gram <= read.Length; i++)
        {
            var key = read.Substring(i, Gram);
            if (!places.TryGetValue(key, out var list) || list.Count > MostRepeats || uses[key] > MostRepeats)
                continue;
            for (var k = list.Count - 1; k >= 0; k--)
                pairs.Add((i, list[k]));
        }
        return pairs;
    }

    /// <summary>どちらも前から後ろへ進む、いちばん長い並び。</summary>
    private static List<(int Read, int Said)> Chain(List<(int Read, int Said)> pairs)
    {
        var tails = new List<int>(); // 長さ i+1 の並びの、最後の組の番号
        var before = new int[pairs.Count];
        for (var i = 0; i < pairs.Count; i++)
        {
            var (low, high) = (0, tails.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                if (pairs[tails[middle]].Said < pairs[i].Said)
                    low = middle + 1;
                else
                    high = middle;
            }
            before[i] = low > 0 ? tails[low - 1] : -1;
            if (low == tails.Count)
                tails.Add(i);
            else
                tails[low] = i;
        }
        var chain = new List<(int, int)>();
        for (var i = tails.Count > 0 ? tails[^1] : -1; i >= 0; i = before[i])
            chain.Add(pairs[i]);
        chain.Reverse();
        return chain;
    }

    internal static (string Text, int[] Starts) Join(IEnumerable<string> lines)
    {
        var text = new StringBuilder();
        var starts = new List<int>();
        foreach (var line in lines)
        {
            starts.Add(text.Length);
            text.Append(line);
        }
        starts.Add(text.Length);
        return (text.ToString(), [.. starts]);
    }

    private static string Spoken(string line) => Letters(Said(line));

    /// <summary>台本の行のうち、声に出す所（ト書き・効果音の括弧は外す。「」があれば中だけ）。</summary>
    internal static string Said(string line)
    {
        var words = Notes().Replace(line, "");
        var quoted = Quoted().Matches(words);
        return quoted.Count > 0 ? string.Join(' ', quoted.Select(m => m.Groups[1].Value)) : words;
    }

    /// <summary>文字と数字だけにし、カタカナはひらがなに、全角の英数字は半角の小文字にそろえる。</summary>
    public static string Letters(string text)
    {
        var made = new StringBuilder(text.Length);
        foreach (var c in text.Nfkc())
        {
            if (c is 'ー' || !char.IsLetterOrDigit(c))
                continue;
            made.Append(c is >= 'ァ' and <= 'ヶ' ? (char)(c - 0x60) : char.ToLowerInvariant(c));
        }
        return made.ToString();
    }

    [GeneratedRegex(@"（[^（）]{0,300}）|\([^()]{0,300}\)|【[^【】]{0,300}】|［[^［］]{0,300}］|\[[^\[\]]{0,300}\]|〈[^〈〉]{0,300}〉|＜[^＜＞]{0,300}＞|<[^<>]{0,300}>")]
    private static partial Regex Notes();

    [GeneratedRegex(@"「([^「」]{1,2000})」?")]
    private static partial Regex Quoted();
}
