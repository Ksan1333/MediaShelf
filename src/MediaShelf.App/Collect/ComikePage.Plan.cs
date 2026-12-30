using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>持ち物 1 つ（押すと「✓」が付く）。</summary>
public sealed record ComikeCheck(int Index, string Name, bool Done);

/// <summary>1 日分の軍資金。</summary>
public sealed partial class ComikeDayBudget(int day, string text, string summary, string budget, Action<ComikeDayBudget> changed) : ObservableObject
{
    public int Day => day;
    public string Text => text;

    /// <summary>もう使った金額。</summary>
    public string Summary => summary;

    [ObservableProperty]
    public partial string Budget { get; set; } = budget;

    [ObservableProperty]
    public partial string Rest { get; set; } = "";

    [ObservableProperty]
    public partial bool IsShort { get; set; }

    partial void OnBudgetChanged(string value) => changed(this);
}

/// <summary>
/// 買い物の準備と、回る順（2026-12-27 ユーザー希望「全部入れたい」。とれはんっ！の軍資金・持ち物・ルート案内を参考に）。
/// 軍資金・持ち物・次に行く所は、回ごとに collect.db の comike_plan に覚え、Go と共通（<see cref="ComikePlan"/>）。
/// </summary>
public partial class ComikePage
{
    Dictionary<string, string> plan = [];
    bool planOpen;

    void SetPlan(string key, string value)
    {
        value = value.Trim();
        if (value.Length == 0 && key != ComikePlan.Items) // 持ち物を全部消したことは覚える（消さないと、はじめの一覧に戻る）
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
        if (!entry.IsFavorite || result == entry.Result)
            return;
        var was = entry.Result.Outcome;
        entry.Buys = store.EditComikeBuys(comike.Id, entry.Circle.Id, entry.Buys, result.In(entry.Buys));
        writes++;
        if (was != result.Outcome && entry.IsVisited != (result.Outcome != ComikeOutcome.None))
            SetVisited(entry, result.Outcome != ComikeOutcome.None);
        else if (OnlyMissing.IsChecked == true)
            ShowCircles();
        else
            ShowTotals();
        ShowResult(entry);
    }

    /// <summary>「買えなかった」の絞り込みの前に見ていた日とホール（どの日のサークルでも、まとめて出すため）。</summary>
    (int Day, string Hall)? beforeMissing;

    void OnMissingFilter(object sender, RoutedEventArgs e)
    {
        if (OnlyMissing.IsChecked == true)
        {
            beforeMissing = (Day, Hall);
            OnlyNotVisited.IsChecked = false; // 買えなかったサークルは、回ったことになっている
            if (comike.DayCount > 1 && Mode != View.Map)
                PickDay(0);
            if (Mode != View.Map)
                PickHall("");
        }
        else if (beforeMissing is { } back && Day == 0 && Hall.Length == 0)
        {
            PickDay(back.Day);
            PickHall(back.Hall);
        }
        FilterChanged();
    }

    // ───────────── 準備（軍資金・持ち物） ─────────────

    void OnPlan(object sender, RoutedEventArgs e)
    {
        (planOpen, bulkOpen) = (!planOpen, false);
        ShowPane();
        ShowMapList();
    }

    void ShowPlan()
    {
        PlanButton.IsChecked = PlanPane.Visibility == Visibility.Visible;
        if (PlanPane.Visibility != Visibility.Visible)
            return;
        Budgets.ItemsSource = Enumerable.Range(1, comike.DayCount).Select(day =>
        {
            var (spent, unknown) = MoneyOf(day);
            var row = new ComikeDayBudget(day, comike.DayText(day), $"使った {ComikeBuys.Yen(spent)}{(unknown > 0 ? $"（金額を入れていないもの {unknown}）" : "")}",
                plan.GetValueOrDefault(ComikePlan.Budget(day), ""), OnBudget);
            ShowRest(row);
            return row;
        }).ToList();
        ShowItems();
    }

    /// <summary>その日に使った金額と、買えたのに金額を入れていないサークルの数。</summary>
    (long Spent, int Unknown) MoneyOf(int day) => MoneyOf(favorites.Where(f => f.Circle.Day == day));

    static (long Spent, int Unknown) MoneyOf(IEnumerable<ComikeEntry> list)
    {
        var bought = list.Where(c => c.Result.Outcome == ComikeOutcome.Bought).ToList();
        return (bought.Sum(c => c.Result.Paid ?? 0), bought.Count(c => c.Result.Paid is null));
    }

    void ShowRest(ComikeDayBudget row)
    {
        var rest = (Digits(row.Budget) ?? 0) - MoneyOf(row.Day).Spent;
        row.IsShort = Digits(row.Budget) is not null && rest < 0;
        row.Rest = Digits(row.Budget) is null ? "" : rest < 0 ? $"{ComikeBuys.Yen(-rest)} 多く使いました" : $"あと {ComikeBuys.Yen(rest)}";
    }

    void OnBudget(ComikeDayBudget row)
    {
        SetPlan(ComikePlan.Budget(row.Day), Digits(row.Budget)?.ToString(CultureInfo.InvariantCulture) ?? "");
        ShowRest(row);
    }

    string ItemsText => plan.GetValueOrDefault(ComikePlan.Items, ComikePlan.DefaultItems);

    void ShowItems()
    {
        var checks = ItemsText.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0)
            .Select((l, i) => new ComikeCheck(i, l.TrimStart('✓', ' '), l.StartsWith('✓'))).ToList();
        ItemChecks.ItemsSource = checks;
        ItemsHead.Text = $"持ち物　{checks.Count(c => c.Done)} / {checks.Count}";
        ItemsBox.Visibility = ItemsEdit.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        ItemChecks.Visibility = ItemsEdit.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;
    }

    void OnItemCheck(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeCheck item)
            return;
        SetPlan(ComikePlan.Items, string.Join('\n', ((IEnumerable<ComikeCheck>)ItemChecks.ItemsSource).Select(c => (c.Index == item.Index ? !c.Done : c.Done) ? $"✓ {c.Name}" : c.Name)));
        ShowItems();
    }

    /// <summary>「直す」：文字のまま書き足す・消す。もう一度押すと一覧に戻る。</summary>
    void OnItemsEdit(object sender, RoutedEventArgs e)
    {
        if (ItemsEdit.IsChecked == true)
            ItemsBox.Text = itemsSeen = ItemsText;
        else
            SaveItems(closing: true);
        ShowItems();
    }

    /// <summary>「直す」を開いたときの持ち物。</summary>
    string itemsSeen = "";

    void OnItemsLostFocus(object sender, System.Windows.Input.KeyboardFocusChangedEventArgs e) => SaveItems();

    /// <summary>書いている途中の持ち物を入れる（欄を離れた・画面を閉じた・別の回へ移ったときも）。</summary>
    void SaveItems(bool closing = false)
    {
        if (!closing && ItemsEdit.IsChecked != true || !Differs(ItemsBox.Text, itemsSeen))
            return;
        SetPlan(ComikePlan.Items, ComikeTextMerge.Of(ItemsText, itemsSeen, ItemsBox.Text));
        itemsSeen = ItemsText;
        if (Differs(ItemsBox.Text, itemsSeen))
            ItemsBox.Text = itemsSeen;
        ShowItems();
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
