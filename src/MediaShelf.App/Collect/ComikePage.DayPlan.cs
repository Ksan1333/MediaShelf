using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>1 日分の一覧の、ホールの見出し。</summary>
/// <param name="Key">ホール。</param>
/// <param name="Note">「12 サークル・約 340 m」。</param>
public sealed record ComikeHallRow(string Key, string Name, string Note, bool IsNow)
{
    public Visibility NowVisibility => IsNow ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>ホールとホールの間の行。向きごとに、自分のメモを 1 つ書ける（行きと帰りは別）。</summary>
/// <param name="Key"><see cref="ComikePlan.Between"/>。</param>
/// <param name="Before">前の回に、同じ向きに書いたメモ（なければ空）。</param>
public sealed partial class ComikeWayRow(string key, string text, string memo, string before) : ObservableObject
{
    public string Key => key;
    public string Text => text;
    public string Before => before.Length > 0 ? $"前の回のメモ：{before}" : "";
    public Visibility BeforeVisibility => before.Length > 0 && Memo.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(BeforeVisibility))]
    public partial string Memo { get; set; } = memo;
}

/// <summary>地図の右の一覧の行：サークルは「MapRow」、見出しと間の行は、型ごとの見た目。</summary>
public sealed class ComikeMapRows : DataTemplateSelector
{
    public DataTemplate? Circle { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container) => item is ComikeEntry ? Circle : base.SelectTemplate(item, container);
}

/// <summary>1 日分の回る順（2027-01-01 ユーザー希望。docs/design/features/event-route.md の段 4）。</summary>
public sealed partial class ComikePage
{
    IReadOnlyList<object>? dayRows;
    string dayNote = "";

    void OnWholeDay(object sender, RoutedEventArgs e) => ShowRoute();

    bool IsTwice => plan.GetValueOrDefault(ComikePlan.Twice(Day)) == "1";

    void OnTwice(object sender, RoutedEventArgs e)
    {
        SetPlan(ComikePlan.Twice(Day), TwiceCheck.IsChecked == true ? "1" : "");
        ShowRoute();
    }

    IReadOnlyList<ComikeHall> DayHalls(int day) => ComikeDayPlan.HallsInOrder(
        comike.Halls.Where(h => h.Key != Comike.Company.Key && favorites.Any(f => !f.IsVisited && f.Circle.Day == day && f.Circle.Hall == h.Key)),
        plan.GetValueOrDefault(ComikePlan.Halls(day)), h => plan.ContainsKey(ComikePlan.Start(day, h.Key)));

    /// <summary>その日のホールを回る順に並べ、ホールごとの順を計算する。途中で要らなくなったら null。</summary>
    /// <param name="mustFirst">◎を先に回る順にする（◎だけ先に全部のホールを回るとき。自分で直した順は使わない）。</param>
    async Task<List<(ComikeHall Hall, ComikeMap? Map, ComikeRouted Route)>?> PlanDayAsync(int day, bool mustFirst, Func<bool> stale)
    {
        var work = new List<(ComikeHall Hall, ComikeMap? Map, List<ComikeStop> Stops, ComikeRouteOptions Options)>();
        foreach (var hall in DayHalls(day))
        {
            if (!maps.TryGetValue(hall.Key, out var map))
            {
                var from = files;
                map = await Run(() => ReadMap(from, hall.Key));
                if (stale())
                    return null;
                maps[hall.Key] = map;
            }
            var options = map is null ? new() : OptionsFor(map, day, hall.Key);
            work.Add((hall, map, map is null ? [] : StopsIn(favorites, map, day, hall.Key), mustFirst ? options with { Order = ComikeRouteOrder.MustFirst, Manual = [] } : options));
        }
        // 番号から描いた地図は、本当の並びではないので、場所の順に並べるだけにする
        var found = await Run(() => work.Select(w => (w.Hall, w.Map, w.Map is { HasArea: false } map ? ComikeRoute.Plan(map, day, w.Stops, w.Options)
            : new ComikeRouted([.. w.Stops.Select(s => new ComikeLeg(s.Id, [], null))], null, 0, 0))).ToList());
        return stale() ? null : found;
    }

    static string ShortName(ComikeHall hall) => hall.Name.Replace("ホール", "");

    /// <summary>その日の全部のホールを並べ、ホールごとの見出しと、間の行を付けて出す。地図には、今のホールの道を出す。</summary>
    async Task ShowDayPlanAsync(int version)
    {
        var (here, twice) = (MapHall(), IsTwice);
        if (await PlanDayAsync(Day, twice, () => version != routeVersion) is not { } found)
            return;
        ClearNumbers();
        foreach (var legs in found.Select(f => f.Route.Legs))
            for (var i = 0; i < legs.Count; i++)
                if (entries.TryGetValue(legs[i].Id, out var entry))
                    (entry.RouteNumber, entry.LegText) = (i + 1, MetersText(legs[i].Meters));
        routed = found.Find(f => f.Hall.Key == here) is { Map.HasArea: false, Route: var now } ? now : ComikeRouted.None;
        route = routed.Legs;
        ShowOnRoute();

        var visits = ComikeDayPlan.Join([.. found.Select(f => (f.Hall, f.Route.Legs))], id => entries.GetValueOrDefault(id)?.Priority == ComikePriority.Must, twice);
        var once = twice ? ComikeDayPlan.Changes(ComikeDayPlan.Join([.. found.Select(f => (f.Hall, f.Route.Legs))], _ => false, false)) : 0;
        var rows = new List<object>();
        var memos = BeforeMemos();
        for (var i = 0; i < visits.Count; i++)
        {
            var visit = visits[i];
            if (i > 0 && visits[i - 1].Hall is var last && last.Key != visit.Hall.Key)
            {
                var key = ComikePlan.Between(last.Key, visit.Hall.Key);
                rows.Add(new ComikeWayRow(key, $"{ShortName(last)} → {ShortName(visit.Hall)}", plan.GetValueOrDefault(key, ""), memos.GetValueOrDefault(key, "")));
            }
            rows.Add(new ComikeHallRow(visit.Hall.Key, ShortName(visit.Hall) + (twice ? visit.Second ? "（2 周目）" : "（◎）" : ""), $"{visit.Legs.Count:N0} サークル" + (visit.Meters > 0 ? $"・約 {Near(visit.Meters):N0} m" : ""), visit.Hall.Key == here));
            rows.AddRange(visit.Legs.Select(l => entries.GetValueOrDefault(l.Id)).OfType<ComikeEntry>());
        }
        dayRows = rows;
        var changes = ComikeDayPlan.Changes(visits);
        dayNote = visits.Count == 0 ? "この日は、これから回るお気に入りがありません。"
            : $"{visits.Sum(v => v.Legs.Count):N0} サークル。ホールの移動は {changes} 回{(twice ? $"（1 周なら {once} 回）" : "")}。ホールの間の長さは、データがないので入っていません";
        leaving = null;
        TwiceCheck.IsChecked = twice;
        ShowMapList();
    }

    /// <summary>前の回に書いた、ホールの間のメモ（新しい回を先に）。</summary>
    Dictionary<string, string> BeforeMemos()
    {
        var found = new Dictionary<string, string>();
        foreach (var info in EventsNow().Where(e => e.IsComike && !e.Id.Equals(comike.Id, StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.Id, StringComparer.OrdinalIgnoreCase))
            foreach (var (key, memo) in store.GetComikePlan(info.Id).Where(p => p.Key.StartsWith("way:", StringComparison.Ordinal)))
                found.TryAdd(key, memo);
        return found;
    }

    internal void OnWayMemo(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeWayRow row && row.Memo.ReplaceLineEndings(" ").Trim() is var memo && memo != plan.GetValueOrDefault(row.Key, ""))
            SetPlan(row.Key, memo.Length > 200 ? memo[..200] : memo);
    }

    void OnHallRow(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ComikeHallRow row)
            GoToHall(row.Key);
    }

    /// <summary>1 日分の一覧を出したまま、地図のホールだけを替える。</summary>
    void GoToHall(string hall)
    {
        if (hall != MapHall())
            HallTabs.SelectedItem = halls.First(h => h.Key == hall);
    }

    internal void OnHallUp(object sender, RoutedEventArgs e) => MoveHall(sender, -1);

    internal void OnHallDown(object sender, RoutedEventArgs e) => MoveHall(sender, 1);

    void MoveHall(object sender, int by)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeHallRow row || ComikeDayPlan.Moved(DayHalls(Day), row.Key, by) is not { } order)
            return;
        SetPlan(ComikePlan.Halls(Day), order);
        ShowRoute();
    }
}
