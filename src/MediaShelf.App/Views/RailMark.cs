using System.Globalization;
using MediaShelf.App.Collect.Downloads;

namespace MediaShelf.App.Views;

/// <summary>
/// 日付の列（<see cref="DayRail"/>）の 1 行。Start は一覧の中の始まりの位置、Target はそこにあるもの。
/// Headings は上に出す見出し（「11月」「ファイル」）。IsText は日付でないまとまり（「フォルダー」「日付なし」。件数の棒を出さない）。
/// </summary>
internal sealed record RailMark(string Key, string Label, string Tip, int Count, object Target, int Start = 0)
{
    public IReadOnlyList<string> Headings { get; init; } = [];

    public bool IsText { get; init; }

    /// <summary>まとまりごと（日付の順に並んでいない）。</summary>
    internal const int Whole = int.MinValue;

    /// <summary>これより多ければ月ごとに、月でも多ければ年ごとにまとめる（何年分もの日を並べると、列のほうが長くなって選べない）。</summary>
    internal const int MostRows = 100;

    private static readonly CultureInfo Japanese = CultureInfo.GetCultureInfo("ja-JP");

    private sealed record Run(string Part, int Day, object Target, int Start, int Count);

    /// <summary>並びの順のまま、同じ日が続くところを 1 行にする。日付の行が 2 つなければ空（ふつうのスクロールバーを出す）。</summary>
    /// <param name="items">
    /// Part は並びのまとまり（フォルダー・ファイルなど。日付の順は、まとまりごとに始めから）。
    /// Day は 20241205 の形（月・日が分からなければ 0 にした 20241200・20240000）、日付がなければ 0、前のものに続けるなら -1、日付の順でないまとまりなら <see cref="Whole"/>。
    /// </param>
    public static IReadOnlyList<RailMark> Build(IEnumerable<(string Part, int Day, object Target)> items, DateOnly today)
    {
        var runs = new List<Run>();
        var (start, count) = (0, 0);
        var first = (Part: "", Day: 0, Target: (object)"");
        foreach (var item in items)
        {
            if (count > 0 && item.Part == first.Part && (item.Day == first.Day || item.Day == -1))
            {
                count++;
                continue;
            }
            if (count > 0)
                runs.Add(new Run(first.Part, first.Day, first.Target, start, count));
            (start, count, first) = (start + count, 1, (item.Part, item.Day == -1 ? 0 : item.Day, item.Target));
        }
        if (count > 0)
            runs.Add(new Run(first.Part, first.Day, first.Target, start, count));

        runs = [.. Parts(runs).SelectMany(p => IsInOrder(p) ? p : [p[0] with { Day = Whole, Count = p.Sum(r => r.Count) }])];
        foreach (var unit in (int[])[100, 10000])
            if (runs.Count(r => r.Day > 0) > MostRows)
                runs = Merge(runs, unit);
        if (runs.Count(r => r.Day > 0) < 2)
            return [];

        var marks = new List<RailMark>();
        var parts = Parts(runs);
        var named = parts.Count(p => p.Exists(r => r.Day > 0)) > 1;
        foreach (var part in parts)
        {
            var last = (today.Year, today.Month);
            var needsName = named;
            foreach (var run in part)
            {
                if (run.Day <= 0)
                {
                    var name = run.Day == 0 ? "日付なし" : run.Part.Length > 0 ? run.Part : "ほか";
                    marks.Add(new RailMark($"{run.Part}|{run.Day}", name, $"{name}　{run.Count:N0}件", run.Count, run.Target, run.Start) { IsText = true });
                    continue;
                }
                var (year, month, day) = (run.Day / 10000, run.Day / 100 % 100, run.Day % 100);
                var headings = new List<string>();
                if (needsName && run.Part.Length > 0)
                    headings.Add(run.Part);
                needsName = false;
                if (day > 0)
                    headings.AddRange(MonthHeading(year, month, last));
                else if (month > 0 && year != last.Year)
                    headings.Add($"{year}年");
                last = (year, day > 0 ? month : 0);
                var date = day > 0 ? new DateOnly(year, month, day) : (DateOnly?)null;
                var tip = (year == today.Year && month > 0 ? "" : $"{year}年") + (month > 0 ? $"{month}月" : "") + (date is { } d ? $"{day}日 {d.ToString("dddd", Japanese)}" : "");
                marks.Add(new RailMark($"{run.Part}|{run.Day}", date == today ? "今日" : day > 0 ? $"{day}" : month > 0 ? $"{month}月" : $"{year}",
                    $"{tip}　{run.Count:N0}件", run.Count, run.Target, run.Start) { Headings = headings });
            }
        }
        return marks;
    }

    /// <summary>ダウンロードの画面の日（日の区切りは朝 6 時）。件数が多くても日ごとのまま。</summary>
    public static IReadOnlyList<RailMark> Of(IReadOnlyList<ArrivalDay> days)
    {
        var marks = new List<RailMark>();
        var last = (DownloadDay.Today.Year, DownloadDay.Today.Month);
        foreach (var day in days)
        {
            marks.Add(new RailMark(KeyOf(day.Date), day.Short, $"{day.Date.Month}月{day.Date.Day}日 {day.Date.ToString("dddd", Japanese)}　{day.Items.Count:N0}件", day.Items.Count, day)
            {
                Headings = [.. MonthHeading(day.Date.Year, day.Date.Month, last)],
            });
            last = (day.Date.Year, day.Date.Month);
        }
        return marks;
    }

    public static string KeyOf(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static int DayOf(DateTime local) => local.Year * 10000 + local.Month * 100 + local.Day;

    /// <summary>その位置のものが入っている行。</summary>
    public static RailMark? At(IReadOnlyList<RailMark> marks, int index)
    {
        var (low, high) = (0, marks.Count);
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (marks[mid].Start <= index)
                low = mid + 1;
            else
                high = mid;
        }
        return low > 0 ? marks[low - 1] : null;
    }

    /// <summary>月が替わったところに「11月」（年も替わったら年から）。</summary>
    private static IEnumerable<string> MonthHeading(int year, int month, (int Year, int Month) last) =>
        (year, month) == last ? [] : [year == last.Year ? $"{month}月" : $"{year}年{month}月"];

    private static List<List<Run>> Parts(List<Run> runs)
    {
        var parts = new List<List<Run>>();
        foreach (var run in runs)
        {
            if (parts.Count == 0 || parts[^1][0].Part != run.Part)
                parts.Add([]);
            parts[^1].Add(run);
        }
        return parts;
    }

    /// <summary>日付の順（新しい順か古い順）に並んでいるか。日付のないものは、始めか終わりにまとまっていればよい。</summary>
    private static bool IsInOrder(List<Run> part)
    {
        var from = part[0].Day == 0 ? 1 : 0;
        var to = part.Count > 1 && part[^1].Day == 0 ? part.Count - 1 : part.Count;
        var direction = 0;
        for (var i = from; i < to; i++)
        {
            if (part[i].Day <= 0)
                return false;
            if (i == from)
                continue;
            var step = part[i].Day.CompareTo(part[i - 1].Day);
            if (step == 0 || direction != 0 && step != direction)
                return false;
            direction = step;
        }
        return true;
    }

    private static List<Run> Merge(List<Run> runs, int unit)
    {
        var merged = new List<Run>();
        foreach (var run in runs)
        {
            var day = run.Day > 0 ? run.Day / unit * unit : run.Day;
            if (merged.Count > 0 && merged[^1].Part == run.Part && merged[^1].Day == day)
                merged[^1] = merged[^1] with { Count = merged[^1].Count + run.Count };
            else
                merged.Add(run with { Day = day });
        }
        return merged;
    }
}
