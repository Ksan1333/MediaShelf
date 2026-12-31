using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// 買えた・買えなかったの記録と、回る順（2026-12-27 ユーザー希望「全部入れたい」。とれはんっ！のルート案内を参考に）。
/// 次に行く所などは、回ごとに collect.db の comike_plan に覚え、Go と共通（<see cref="ComikePlan"/>）。
/// </summary>
public partial class ComikePage
{
    Dictionary<string, string> plan = [];

    void SetPlan(string key, string value)
    {
        value = value.Trim();
        if (value.Length == 0)
            plan.Remove(key);
        else
            plan[key] = value;
        store.SetComikePlan(comike.Id, key, value);
        writes++;
    }

    // ───────────── 買えた・買えなかった ─────────────

    /// <summary>金額の欄（全角・「,」・「円」も可）。</summary>
    internal static long? Digits(string text) => ComikePlan.Yen(text.Normalize(System.Text.NormalizationForm.FormKC).Replace(",", "").Replace("円", "").Trim()) is { } yen and < 100_000_000 ? yen : null;

    /// <summary>「買えた・買えなかった」と金額・委託を付ける。付けたら回ったことにもし、外したら「回った」も外す（押し間違いを 1 回で戻せるように）。</summary>
    internal void SetResult(ComikeEntry entry, ComikeResult result)
    {
        if (result == entry.Result)
            return;
        var extra = !entry.IsFavorite;
        if (extra)
        {
            if (result.Outcome != ComikeOutcome.Bought)
                return;
            SaveMemo();
            AddFavorite(entry, ComikePriority.Extra);
        }
        else if (entry.Priority == ComikePriority.Extra && result.Outcome == ComikeOutcome.None)
            SaveMemo(); // 書いている途中のメモがあれば、お気に入りから外さない
        var was = entry.Result.Outcome;
        entry.Buys = store.EditComikeBuys(comike.Id, entry.Circle.Id, entry.Buys, result.In(entry.Buys));
        writes++;
        if (was != result.Outcome && entry.IsVisited != (result.Outcome != ComikeOutcome.None))
            SetVisited(entry, result.Outcome != ComikeOutcome.None);
        if (entry.Priority == ComikePriority.Extra && result.Outcome == ComikeOutcome.None && string.IsNullOrWhiteSpace(entry.Memo) && string.IsNullOrWhiteSpace(entry.Buys))
        {
            RemoveFavorite(entry); // 「追加で買った」を外したら、入れる前へ戻す（メモを書いていたら残す）
            extra = true;
            status($"「{entry.Name}」を、追加で買ったサークルから外しました。");
        }
        else if (extra)
            status($"「{entry.Name}」を、追加で買ったサークルに入れました。出した金額は、その日の合計に入ります。");
        if (extra)
            MarkChanged(entry);
        else if (Reviewing)
        {
            ShowCircles(); // 見出しが変わる
            if (ReferenceEquals(entry, selected))
                ScrollToCard(entry);
        }
        else
            ShowTotals();
        ShowResult(entry);
    }

    // ───────────── 回る順 ─────────────

    IReadOnlyList<ComikeLeg> route = [];
    int routeVersion;

    /// <summary>「回った」にしたばかりのサークル（道を出し直したら、次に行く所を選ぶ）。</summary>
    ComikeEntry? leaving;

    /// <summary>回る順を出しているか。コミケ以外の地図は、本当の並びではないので出さない。</summary>
    bool Routing => RouteMode.IsChecked == true && comike.IsComike;

    /// <summary>道順の計算（テストで待つため）。</summary>
    internal Task RouteTask { get; private set; } = Task.CompletedTask;

    void OnRoute(object sender, RoutedEventArgs e) => ShowRoute();

    void OnMustFirst(object sender, RoutedEventArgs e)
    {
        SetPlan(ComikePlan.MustFirst, MustFirst.IsChecked == true ? "" : "0");
        ShowRoute();
    }

    /// <summary>「次はここへ」：その所から先を並べ直す。</summary>
    void OnRouteFirst(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        SetPlan(ComikePlan.First(entry.Circle.Day, entry.Circle.Hall), entry.Circle.Id.ToString(CultureInfo.InvariantCulture));
        ShowRoute();
    }

    void ShowRoute() => RouteTask = ShowRouteAsync();

    /// <summary>地図に出ているホールの、まだ回っていないお気に入り（絞り込んだもの）を並べる。計算は裏でする（多い日で 0.2 秒ほど）。</summary>
    async Task ShowRouteAsync()
    {
        var version = ++routeVersion;
        RouteBar.Visibility = comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        MustFirst.Visibility = Routing ? Visibility.Visible : Visibility.Collapsed;
        MustFirst.IsChecked = plan.GetValueOrDefault(ComikePlan.MustFirst) != "0";
        if (!Routing || Mode != View.Map || Hall.Length == 0 && comike.Halls.Count > 1 || MapOf(MapHall()) is not { } map)
        {
            SetRoute([]);
            return;
        }
        var (day, hall) = (Day, MapHall());
        MapRect? PlaceOf(ComikeEntry e) => ComikePlace.Parse(e.Circle.Place) is { } place ? map.Find(place, day) : null;
        var stops = shown.Where(e => e.IsFavorite && !e.IsVisited && e.Circle.Day == day && e.Circle.Hall == hall)
            .Select(e => PlaceOf(e) is { } rect ? new ComikeStop(e.Circle.Id, rect, e.Priority == ComikePriority.Must) : null).OfType<ComikeStop>().ToList();
        var from = favorites.Where(f => f.VisitedAt is not null && f.Circle.Day == day && f.Circle.Hall == hall).MaxBy(f => f.VisitedAt) is { } last ? PlaceOf(last) : null;
        var first = ComikePlan.Yen(plan.GetValueOrDefault(ComikePlan.First(day, hall)));
        var must = MustFirst.IsChecked == true;
        var legs = await Run(() => ComikeRoute.Of(map, day, stops, from, first, must));
        if (version == routeVersion)
            SetRoute(legs);
    }

    void SetRoute(IReadOnlyList<ComikeLeg> legs)
    {
        foreach (var leg in route)
            if (entries.TryGetValue(leg.Id, out var old))
                (old.RouteNumber, old.LegText) = (null, "");
        route = legs;
        for (var i = 0; i < legs.Count; i++)
            if (entries.TryGetValue(legs[i].Id, out var entry))
                (entry.RouteNumber, entry.LegText) = (i + 1, legs[i].Meters is { } m ? $"約 {Math.Max(5, (int)Math.Round(m / 5.0) * 5)} m" : "");
        Map.SetRoute(legs);
        if (leaving is not null && ReferenceEquals(leaving, selected) && legs.Count > 0 && entries.TryGetValue(legs[0].Id, out var next))
        {
            Select(next);
            swapped = true; // 指している所に、次の所の「回ったら押す」が来る
        }
        leaving = null;
        ShowMapList();
    }

    /// <summary>地図の右の一覧の並び：回る順では、これから回る所（順番）→ 回った所 → そのほか。</summary>
    IReadOnlyList<ComikeEntry> MapOrder() =>
        route.Count == 0 ? shown : [.. shown.OrderBy(e => e.RouteNumber ?? (e.IsVisited ? 10_000 : 20_000))];

    string ListNote() => shown.Count == 0 ? NoneText().Text
        : !Routing ? "場所の順。押すと、地図で場所を見せます"
        : route.Count == 0 ? "このホールには、これから回るお気に入りがありません。"
        : $"近い順に {route.Count} サークル、全部で約 {route.Sum(l => l.Meters ?? 0):N0} m。混雑や通行止めは分からないので、目安です";
}
