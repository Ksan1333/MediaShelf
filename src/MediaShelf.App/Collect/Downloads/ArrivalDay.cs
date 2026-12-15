using System.Globalization;
using MediaShelf.Collecting;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Collect.Downloads;

/// <summary>
/// 届いた日 1 つ分（2026-12-16）。日の区切りは朝 6 時（<see cref="DownloadDay"/>）。<see cref="Items"/> は 1 日の中では古い順（新しく頼んだものは後ろに付くので、前のものの位置は動かない）。
/// </summary>
internal sealed record ArrivalDay(DateOnly Date, bool IsToday, IReadOnlyList<ArrivalItem> Items, IReadOnlyList<(string Source, int Count)> Sites)
{
    private static readonly CultureInfo Japanese = CultureInfo.GetCultureInfo("ja-JP");

    /// <summary>「今夜」「今日」「昨日」「12月14日」。</summary>
    public string Title { get; init; } = "";

    /// <summary>題名の右の「12月16日 水曜日」「月曜日」。</summary>
    public string Subtitle { get; init; } = "";

    /// <summary>右の日付の列に出す短い名前（「今夜」「15」）。</summary>
    public string Short => IsToday ? Title : Date.Day.ToString(CultureInfo.InvariantCulture);

    /// <summary>日ごとに分ける（新しい日から）。</summary>
    /// <param name="sites">日の見出しに、サイトごとの件数を並べる順。</param>
    public static List<ArrivalDay> Split(IEnumerable<ArrivalItem> items, DateTimeOffset now, IReadOnlyList<string> sites)
    {
        var today = DownloadDay.Of(now);
        var order = sites.Select((s, i) => (s, i)).ToDictionary(s => s.s, s => s.i);
        return [.. items.GroupBy(i => i.Day(today)).OrderByDescending(g => g.Key).Select(g => new ArrivalDay(g.Key, g.Key == today,
            [.. g.OrderBy(i => i.At)],
            [.. g.GroupBy(i => i.Source).Select(s => (s.Key, s.Count())).OrderBy(s => order.GetValueOrDefault(s.Key, int.MaxValue))])
        {
            Title = TitleOf(g.Key, now),
            Subtitle = SubtitleOf(g.Key, now),
        })];
    }

    private static string TitleOf(DateOnly date, DateTimeOffset now) => (DownloadDay.Of(now).DayNumber - date.DayNumber) switch
    {
        0 => now.ToLocalTime().Hour is >= 17 or < 6 ? "今夜" : "今日",
        1 => "昨日",
        _ => DateText(date, now),
    };

    private static string SubtitleOf(DateOnly date, DateTimeOffset now) =>
        (DownloadDay.Of(now).DayNumber - date.DayNumber is 0 or 1 ? DateText(date, now) + " " : "") + date.ToString("dddd", Japanese);

    private static string DateText(DateOnly date, DateTimeOffset now) => (date.Year == DownloadDay.Of(now).Year ? "" : $"{date.Year}年") + $"{date.Month}月{date.Day}日";

    /// <summary>言葉（空白で区切ると全部を含むもの）とサイトで絞る。言葉は題名・サイトの名前・作品の番号から探す。</summary>
    public static IEnumerable<ArrivalItem> Filter(IEnumerable<ArrivalItem> items, string text, string? source)
    {
        var words = SearchKeys.Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return items.Where(i => (source is null || i.Source == source)
            && (words.Length == 0 || SearchKeys.Normalize($"{i.Title} {Sources.DisplayName(i.Source)} {i.Id}") is var key && words.All(w => key.Contains(w, StringComparison.Ordinal))));
    }
}
