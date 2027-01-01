using System.Data.Common;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Features;
using MediaShelf.Core.Model;
using MediaShelf.Games;
using MediaShelf.Organizing;

namespace MediaShelf.App.ViewModels;

public enum StatsSpan { Week, Month, Year, All }

/// <summary>「よく開いたもの」の並べる単位。</summary>
public enum StatsTop { Author, Work, Media }

/// <summary>期間のボタン。</summary>
public sealed record StatsSpanChoice(StatsSpan Value, string Label, bool IsSelected);

/// <summary>「よく開いたもの」の単位のボタン。</summary>
public sealed record StatsTopChoice(StatsTop Value, string Label, bool IsSelected);

/// <summary>数字のカード。Diff は前の期間との差（比べられなければ空）。</summary>
public sealed record StatsCard(string Title, string Value, string Diff, bool IsUp);

/// <summary>「よく開いたもの」の 1 行。Share は、いちばん上を 1 とした長さ。</summary>
public sealed record StatsTopRow(int Rank, string Name, string Time, double Share, WorkSummary? Work = null, NavItem? Nav = null, string? Author = null);

/// <summary>その日に開いた作品。</summary>
public sealed record StatsDayWork(string Name, WorkSummary Work);

/// <summary>「今年まとめ」（12 月だけ）。</summary>
public sealed record StatsYear(string Title, IReadOnlyList<string> Lines);

/// <summary>画面に出すもの一式（裏で作り、まとめて差し替える）。</summary>
public sealed record StatsPageData(string RangeText, IReadOnlyList<StatsCard> Cards, IReadOnlyDictionary<DateOnly, long> Days, DateOnly Today, IReadOnlyList<long> Hours,
    IReadOnlyDictionary<StatsTop, IReadOnlyList<StatsTopRow>> Top, StatsYear? Year)
{
    public bool HasYear => Year is not null;
}

// 記録の画面（docs/design/features/stats.md）。書く側は ShellViewModel.Records.cs。
public partial class ShellViewModel
{
    public const string StatsLabel = "記録";

    private const int StatsTopCount = 10;

    private int _statsVersion;

    public bool IsStatsPage => SelectedNav?.IsStats == true;

    /// <summary>数え終えるまで（テスト・見本の絵）。</summary>
    internal Task StatsLoading { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatsSpans))]
    public partial StatsSpan StatsSpan { get; private set; } = StatsSpan.Month;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatsTops), nameof(StatsTopRows))]
    public partial StatsTop StatsTop { get; private set; } = StatsTop.Work;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStats), nameof(StatsTopRows))]
    public partial StatsPageData? Stats { get; private set; }

    public bool HasStats => Stats is not null;

    /// <summary>真ん中に出す文（数えている・まだない・読めない。なければ空）。</summary>
    [ObservableProperty]
    public partial string StatsMessage { get; private set; } = "";

    /// <summary>日ごとの表で押した日。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatsDay))]
    public partial DateOnly? StatsDay { get; private set; }

    public bool HasStatsDay => StatsDay is not null;

    [ObservableProperty]
    public partial string StatsDayText { get; private set; } = "";

    [ObservableProperty]
    public partial IReadOnlyList<StatsDayWork> StatsDayWorks { get; private set; } = [];

    public IReadOnlyList<StatsSpanChoice> StatsSpans =>
    [
        new(StatsSpan.Week, "今週", StatsSpan == StatsSpan.Week), new(StatsSpan.Month, "今月", StatsSpan == StatsSpan.Month),
        new(StatsSpan.Year, "今年", StatsSpan == StatsSpan.Year), new(StatsSpan.All, "すべて", StatsSpan == StatsSpan.All),
    ];

    public IReadOnlyList<StatsTopChoice> StatsTops =>
        [new(StatsTop.Author, "作者", StatsTop == StatsTop.Author), new(StatsTop.Work, "作品", StatsTop == StatsTop.Work), new(StatsTop.Media, "メディア", StatsTop == StatsTop.Media)];

    public IReadOnlyList<StatsTopRow> StatsTopRows => Stats?.Top[StatsTop] ?? [];

    /// <summary>画面を開いた・見終わった・一覧を読み直した: 数え直す（見ていなければ何もしない）。</summary>
    private void RefreshStats()
    {
        if (IsStatsPage && IsFeatureOn(Feature.Records))
            StatsLoading = LoadStatsAsync();
    }

    [RelayCommand]
    internal Task ChooseStatsSpan(StatsSpanChoice? choice)
    {
        if (choice is null || choice.Value == StatsSpan)
            return Task.CompletedTask;
        StatsSpan = choice.Value;
        return StatsLoading = LoadStatsAsync();
    }

    [RelayCommand]
    internal void ChooseStatsTop(StatsTopChoice? choice)
    {
        if (choice is not null)
            StatsTop = choice.Value;
    }

    private async Task LoadStatsAsync()
    {
        var version = ++_statsVersion;
        if (!_worksRead)
        {
            StatsMessage = "ライブラリを読み込んでいます…";
            return; // 読み終えたら、もう一度呼ばれる
        }
        if (Stats is null)
            StatsMessage = "数えています…";
        var count = StatsCounter(StatsSpan);
        try
        {
            var stats = await Task.Run(count);
            if (version != _statsVersion)
                return;
            Stats = stats;
            StatsMessage = stats is null ? "まだ記録がありません。作品を開くと、見た・読んだ・聴いた・遊んだ時間がここに集まります。" : "";
            if (StatsDay is { } day)
                await ShowStatsDayAsync(day);
        }
        catch (DbException ex)
        {
            if (version == _statsVersion)
                StatsMessage = $"記録を読めませんでした: {ex.Message}";
        }
    }

    /// <summary>期間の始まりと、比べる前の期間（今と同じ所まで。比べないなら null）。</summary>
    internal static (DateOnly From, (DateOnly From, DateOnly To)? Before, string Compare) StatsRange(StatsSpan span, DateOnly today, DateOnly first)
    {
        switch (span)
        {
            case StatsSpan.Week:
                var monday = MondayOf(today);
                return (monday, (monday.AddDays(-7), today.AddDays(-6)), "先週の同じ日までより");
            case StatsSpan.Month:
                var month = new DateOnly(today.Year, today.Month, 1);
                var end = month.AddMonths(-1).AddDays(today.Day); // 先月のほうが短ければ、先月の終わりまで
                return (month, (month.AddMonths(-1), end < month ? end : month), "先月の同じ日までより");
            case StatsSpan.Year:
                var year = new DateOnly(today.Year, 1, 1);
                return (year, (year.AddYears(-1), today.AddYears(-1).AddDays(1)), "去年の同じ日までより");
            default:
                return (first, null, "");
        }
    }

    private static DateOnly MondayOf(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>日ごとの表の初めの日（今週を入れて 53 週。月曜から）。</summary>
    internal static DateOnly DayGridStart(DateOnly today) => MondayOf(today).AddDays(-52 * 7);

    /// <summary>数える処理（今の一覧と絞り込みを受け取っておき、裏で呼ぶ）。記録がなければ null。</summary>
    private Func<Task<StatsPageData?>> StatsCounter(StatsSpan span)
    {
        var saving = _progressSave; // 閉じたばかりの作品の記録を、書き終えてから読む
        var today = DateOnly.FromDateTime(_library.UtcNow().ToLocalTime());
        var (works, matchers, navs, shown) = (_allWorks, _matchers, ShownMediaNavs.ToList(), StatsShown());
        return async () =>
        {
            await saving;
            if (_library.GetFirstViewDay() is not { } first)
                return null;
            var byId = works.ToDictionary(w => w.Id, StringComparer.Ordinal);
            var skip = LockedIds(works, matchers);
            var (from, before, compare) = StatsRange(span, today, first);
            var to = today.AddDays(1);
            var stats = _library.GetViewStats(from, to, skip);
            var yearAgo = DayGridStart(today);
            var days = from <= yearAgo ? stats.Days : _library.GetViewStats(yearAgo, to, skip).Days;
            var old = before is { } b && first < b.To ? _library.GetViewTotals(b.From, b.To, skip) : null; // 記録を始める前とは比べない
            StatsYear? year = null;
            if (today.Month == 12)
            {
                var all = span == StatsSpan.Year ? stats : _library.GetViewStats(new(today.Year, 1, 1), to, skip);
                year = YearOf(today.Year, all.Totals, TopOf(all.Works, byId, matchers, navs, shown));
            }
            var totals = stats.Totals;
            return new($"{from:yyyy年M月d日} ～ {today:M月d日}",
            [
                TimeCard("見た時間", totals.Seconds, old?.Seconds, compare), CountCard("読んだ巻数", totals.BooksFinished, old?.BooksFinished, "巻", compare),
                CountCard("見た動画", totals.Videos, old?.Videos, "本", compare), TimeCard("遊んだ時間", totals.PlaySeconds, old?.PlaySeconds, compare),
            ], days, today, stats.Hours, TopOf(stats.Works, byId, matchers, navs, shown), year);
        };
    }

    /// <summary>年齢区分で隠している作品の名前は出さない（合計には入れる）。</summary>
    private Func<WorkSummary, bool> StatsShown()
    {
        var (general, r15, r18, unrated) = (ShowGeneral, ShowR15, ShowR18, ShowUnrated);
        return w => w.EffectiveAgeRating switch { AgeRating.General => general, AgeRating.R15 => r15, AgeRating.R18 => r18, _ => unrated };
    }

    /// <summary>鍵付きのコレクションの作品（集計にも名前にも出さない）。</summary>
    private HashSet<string> LockedIds(IReadOnlyList<WorkSummary> works, IReadOnlyList<MediaMatcher> matchers) =>
        _library.LockedIds(works, (id, w) => matchers.Any(m => m.Media.Id == id && m.Contains(w)));

    private static Dictionary<StatsTop, IReadOnlyList<StatsTopRow>> TopOf(IReadOnlyList<(string WorkId, long Seconds)> opened, Dictionary<string, WorkSummary> works,
        IReadOnlyList<MediaMatcher> matchers, IReadOnlyList<NavItem> navs, Func<WorkSummary, bool> shown)
    {
        var all = new List<(WorkSummary Work, long Seconds)>();
        foreach (var (id, seconds) in opened)
            if (works.TryGetValue(id, out var work) && shown(work))
                all.Add((work, seconds));
        var authors = new Dictionary<string, (string Name, long Seconds)>(StringComparer.Ordinal);
        var media = new Dictionary<string, (MediaDefinition Media, long Seconds)>(StringComparer.Ordinal);
        foreach (var (work, seconds) in all)
        {
            if ((AuthorTags.In(work.Tags).FirstOrDefault() ?? AuthorFolders.Find(work.SourcePath)?.Name ?? TmpAuthorFolder(work.SourcePath)?.Name
                ?? work.Facts.FirstOrDefault(Services.RegisteredAuthors.IsAttached)?.Value) is { } author)
            {
                var key = AuthorFolders.Key(author);
                authors[key] = authors.TryGetValue(key, out var known) ? (known.Name, known.Seconds + seconds) : (author, seconds);
            }
            if (matchers.FirstOrDefault(m => !m.Media.Hidden && m.Contains(work))?.Media is { } place)
                media[place.Id] = (place, media.GetValueOrDefault(place.Id).Seconds + seconds);
        }
        return new()
        {
            [StatsTop.Work] = Rank(all.Select(a => (a.Seconds, new StatsTopRow(0, a.Work.Title, "", 0, Work: a.Work)))),
            [StatsTop.Author] = Rank(authors.Values.Select(a => (a.Seconds, new StatsTopRow(0, a.Name, "", 0, Author: a.Name)))),
            [StatsTop.Media] = Rank(media.Values.Select(m => (m.Seconds, new StatsTopRow(0, m.Media.Name, "", 0, Nav: navs.FirstOrDefault(n => n.Media!.Id == m.Media.Id))))),
        };

        static IReadOnlyList<StatsTopRow> Rank(IEnumerable<(long Seconds, StatsTopRow Row)> rows)
        {
            List<(long Seconds, StatsTopRow Row)> top = [.. rows.OrderByDescending(r => r.Seconds).Take(StatsTopCount)];
            return [.. top.Select((r, i) => r.Row with { Rank = i + 1, Time = TimeOf(r.Seconds), Share = (double)r.Seconds / Math.Max(1, top[0].Seconds) })];
        }
    }

    private static StatsYear YearOf(int year, ViewTotals totals, IReadOnlyDictionary<StatsTop, IReadOnlyList<StatsTopRow>> top)
    {
        List<string> lines = [$"見た時間 {TimeOf(totals.Seconds)}・読んだ本 {totals.BooksFinished:N0} 巻・見た動画 {totals.Videos:N0} 本・遊んだ時間 {TimeOf(totals.PlaySeconds)}"];
        if (top[StatsTop.Work] is [var work, ..])
            lines.Add($"いちばん開いた作品: {work.Name}（{work.Time}）");
        if (top[StatsTop.Author] is [var author, ..])
            lines.Add($"いちばん開いた作者: {author.Name}（{author.Time}）");
        return new($"{year} 年のまとめ", lines);
    }

    /// <summary>「412 時間」「3 時間 12 分」「12 分」「0 分」。</summary>
    internal static string TimeOf(long seconds) =>
        seconds >= 36_000 ? $"{seconds / 3600:N0} 時間" : seconds <= 0 ? "0 分" : PlayTimeText.Format(TimeSpan.FromSeconds(seconds));

    private static StatsCard TimeCard(string title, long now, long? before, string compare) =>
        new(title, TimeOf(now), before is { } old ? $"{compare} {Sign(now - old)}{(now == old ? "" : TimeOf(Math.Abs(now - old)))}" : "", now > before);

    private static StatsCard CountCard(string title, int now, int? before, string unit, string compare) =>
        new(title, $"{now:N0} {unit}", before is { } old ? $"{compare} {Sign(now - old)}{(now == old ? "" : $"{Math.Abs(now - old):N0} {unit}")}" : "", now > before);

    private static string Sign(long difference) => difference > 0 ? "＋" : difference < 0 ? "－" : "±0";

    /// <summary>日ごとの表の日を押した: その日に開いた作品を出す（同じ日をもう一度押すと閉じる）。</summary>
    [RelayCommand]
    internal Task OpenStatsDayAsync(DateOnly day)
    {
        if (StatsDay != day)
            return ShowStatsDayAsync(day);
        (StatsDay, StatsDayWorks) = (null, []);
        return Task.CompletedTask;
    }

    private async Task ShowStatsDayAsync(DateOnly day)
    {
        var (works, matchers, shown) = (_allWorks, _matchers, StatsShown());
        var title = day.ToString("yyyy年M月d日（ddd）", CultureInfo.GetCultureInfo("ja-JP"));
        if (StatsDay != day)
            (StatsDay, StatsDayText) = (day, title);
        try
        {
            var found = await Task.Run(() =>
            {
                var ids = _library.GetWorksViewedOn(day, LockedIds(works, matchers));
                var wanted = ids.ToHashSet(StringComparer.Ordinal);
                var byId = works.Where(w => wanted.Contains(w.Id) && shown(w)).ToDictionary(w => w.Id, StringComparer.Ordinal);
                return ids.Where(byId.ContainsKey).Select(id => new StatsDayWork(byId[id].Title, byId[id])).ToList();
            });
            if (StatsDay != day)
                return;
            StatsDayWorks = found;
            StatsDayText = found.Count == 0 ? $"{title}に開いた作品はありません" : $"{title}に開いた作品　{found.Count:N0}";
        }
        catch (DbException ex)
        {
            StatsDayText = $"記録を読めませんでした: {ex.Message}";
        }
    }

    [RelayCommand]
    private Task OpenStatsDayWork(StatsDayWork? item) => item is null ? Task.CompletedTask : OpenItemAsync(RowFor(item.Work));

    /// <summary>「よく開いたもの」の行を押した: 作品は開き、作者・メディアはそのページへ移る。</summary>
    [RelayCommand]
    internal async Task OpenStatsTopAsync(StatsTopRow? row)
    {
        if (row?.Work is { } work)
            await OpenItemAsync(RowFor(work));
        else if (row?.Nav is { } nav)
            GoToNav(nav);
        else if (row?.Author is { } author)
            OpenAuthorView(author);
    }
}
