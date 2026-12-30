namespace MediaShelf.Collecting;

/// <summary>
/// 買うもの・メモを PC とスマホの両方で書いたときに、行ごとに合わせる（2026-12-27。前は、あとから届いたほうの全文で上書きし、もう片方の「買えた」や足した行が消えていた）。
/// 「見ていた文」との違いだけを、今の文に当てる。同じ行を両方で書き換えたときは、両方の行を残す。
/// </summary>
public static class ComikeTextMerge
{
    /// <param name="saved">今の文（ほかの画面が書いたかもしれない）。</param>
    /// <param name="seen">書き始めたときに見ていた文。</param>
    /// <param name="mine">書いた文。</param>
    public static string Of(string? saved, string? seen, string? mine)
    {
        var (now, before, next) = (Plain(saved), Plain(seen), Plain(mine));
        if (now == before || now == next)
            return next;
        if (next == before)
            return now;
        var (nowLines, beforeLines, nextLines) = (Lines(now), Lines(before), Lines(next));
        var (seenAt, mineAt) = (beforeLines.ToDictionary(l => l.Key), nextLines.ToDictionary(l => l.Key));
        var merged = new List<Line>();
        foreach (var line in nowLines)
        {
            var isSeen = seenAt.TryGetValue(line.Key, out var old);
            if (!mineAt.TryGetValue(line.Key, out var own))
            {
                if (!isSeen || old!.Mark != line.Mark)
                    merged.Add(line); // 見ていない間に足された行か、「買えた」「完売」の付いた行は、消さない
            }
            else
                merged.Add(isSeen && own.Mark == old!.Mark ? line : own); // 自分で印を変えた行は、自分の形
        }
        for (var i = 0; i < nextLines.Count; i++)
        {
            var line = nextLines[i];
            if (merged.Exists(l => l.Key == line.Key) || seenAt.TryGetValue(line.Key, out var old) && old.Mark == line.Mark)
                continue; // もうあるか、ほかの画面で消した行
            // 自分の文で、すぐ前にある行の次へ
            var at = -1;
            for (var before1 = i - 1; before1 >= 0 && at < 0; before1--)
                at = merged.FindIndex(l => l.Key == nextLines[before1].Key);
            merged.Insert(at < 0 && i > 0 ? merged.Count : at + 1, line);
        }
        return string.Join('\n', merged.Select(l => l.Text));
    }

    static string Plain(string? text) => (text ?? "").ReplaceLineEndings("\n").Trim();

    /// <param name="Key">印（「✓」「✕」）を除いた文と、同じ文の何行目か。</param>
    sealed record Line((string Text, int Number) Key, string Text, char Mark);

    static List<Line> Lines(string text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var lines = new List<Line>();
        foreach (var raw in text.Length == 0 ? [] : text.Split('\n').Select(l => l.TrimEnd()))
        {
            var bare = ComikeBuys.Untick(raw.TrimStart());
            lines.Add(new((bare, counts[bare] = counts.GetValueOrDefault(bare) + 1), raw, bare.Length == 0 ? ' ' : ComikeBuys.IsTicked(raw.TrimStart()) ? '✓' : ComikeBuys.IsCrossed(raw.TrimStart()) ? '✕' : ' '));
        }
        return lines;
    }
}
