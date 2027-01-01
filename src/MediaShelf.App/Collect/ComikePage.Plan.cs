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

    // ───────────── 回る順（1 日分は ComikePage.DayPlan.cs） ─────────────

    IReadOnlyList<ComikeLeg> route = [];
    ComikeRouted routed = ComikeRouted.None;
    int routeVersion;

    /// <summary>「回った」にしたばかりのサークル（道を出し直したら、次に行く所を選ぶ）。</summary>
    ComikeEntry? leaving;

    /// <summary>回る順を出しているか。コミケ以外の地図は、本当の並びではないので出さない。</summary>
    bool Routing => RouteMode.IsChecked == true && comike.IsComike;

    ComikeRouteOrder RouteOrderNow => ComikePlan.OrderOf(plan.GetValueOrDefault(ComikePlan.MustFirst));

    bool IsWide => plan.GetValueOrDefault(ComikePlan.Wide) == "1";

    /// <summary>自分で直した順が、このホールにあるか。</summary>
    bool IsByHand(int day, string hall) => plan.ContainsKey(ComikePlan.Order(day, hall));

    /// <summary>道順の計算（テストで待つため）。</summary>
    internal Task RouteTask { get; private set; } = Task.CompletedTask;

    void OnRoute(object sender, RoutedEventArgs e) => ShowRoute();

    static string OrderName(ComikeRouteOrder order) => order switch { ComikeRouteOrder.Near => "近い順", ComikeRouteOrder.ByMark => "◎→○→△", _ => "◎を先に" };

    /// <summary>「並べ方」のメニュー。並べ方ごとの長さを計算してから出す（案を比べられるように）。</summary>
    void OnRouteOrder(object sender, RoutedEventArgs e) => RouteTask = OpenRouteMenuAsync();

    async Task OpenRouteMenuAsync()
    {
        var menu = await CreateRouteMenuAsync();
        menu.IsOpen = true;
    }

    internal async Task<ContextMenu> CreateRouteMenuAsync()
    {
        var (day, hall, map) = (Day, MapHall(), MapOf(MapHall()));
        Dictionary<ComikeRouteOrder, ComikeRouted> tried = [];
        if (map is { HasArea: false })
        {
            var (stops, options) = (StopsIn(WholeDay.IsChecked == true ? favorites : shown, map, day, hall), OptionsFor(map, day, hall) with { Manual = [] });
            tried = await Run(() => Enum.GetValues<ComikeRouteOrder>().ToDictionary(o => o, o => ComikeRoute.Plan(map, day, stops, options with { Order = o })));
        }
        var menu = new ContextMenu { PlacementTarget = RouteOrder, Placement = PlacementMode.Bottom, Style = (Style)FindResource("DarkContextMenu") };
        foreach (var (order, value) in new[] { (ComikeRouteOrder.Near, "0"), (ComikeRouteOrder.MustFirst, ""), (ComikeRouteOrder.ByMark, "3") })
        {
            var length = tried.GetValueOrDefault(order) is { Meters: > 0 } r ? $"　約 {Near(r.Meters):N0} m" + (r.MustMeters > 0 && r.MustMeters < r.Meters ? $"（◎まで {Near(r.MustMeters):N0} m）" : "") : "";
            menu.Items.Add(Item(OrderName(order) + length, () =>
            {
                SetPlan(ComikePlan.Order(day, hall), "");
                SetPlan(ComikePlan.MustFirst, value);
                ShowRoute();
            }, isChecked: !IsByHand(day, hall) && RouteOrderNow == order));
        }
        menu.Items.Add(new Separator());
        var wide = Item("なるべく広い通路を通る", () =>
        {
            SetPlan(ComikePlan.Wide, IsWide ? "" : "1");
            ShowRoute();
        }, isChecked: IsWide);
        wide.ToolTip = "幅 4 m より狭い所を、2 倍の長さとみなして道を選びます。出す長さは、本当に歩く長さです";
        menu.Items.Add(wide);
        var (clears, before) = (new (string Text, string Key)[] { ("自動の順に戻す", ComikePlan.Order(day, hall)), ("始める所を消す", ComikePlan.Start(day, hall)), ("終わる所を消す", ComikePlan.Goal(day, hall)) }, menu.Items.Count);
        foreach (var (text, key) in clears.Where(c => plan.ContainsKey(c.Key)))
            menu.Items.Add(Item(text, () =>
            {
                SetPlan(key, "");
                ShowRoute();
            }));
        if (menu.Items.Count > before)
            menu.Items.Insert(before, new Separator());
        return menu;
    }

    static int Near(int meters) => (int)Math.Round(meters / 10.0) * 10;

    /// <summary>「次はここへ」：その所から先を並べ直す。自分で直した順なら、いちばん前へ移す。</summary>
    internal void OnRouteFirst(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        var (day, hall) = (entry.Circle.Day, entry.Circle.Hall);
        if (IsByHand(day, hall))
            SetPlan(ComikePlan.Order(day, hall), string.Join(' ', route.Where(l => l.Id != 0).Select(l => l.Id).Where(id => id != entry.Circle.Id).Prepend(entry.Circle.Id)));
        else
            SetPlan(ComikePlan.First(day, hall), entry.Circle.Id.ToString(CultureInfo.InvariantCulture));
        ShowRoute();
    }

    internal void OnRouteUp(object sender, RoutedEventArgs e) => MoveInRoute(sender, e, -1);

    internal void OnRouteDown(object sender, RoutedEventArgs e) => MoveInRoute(sender, e, 1);

    /// <summary>回る順を、自分で 1 つ前か後ろへ動かす。動かしたら、その順を守る。</summary>
    void MoveInRoute(object sender, RoutedEventArgs e, int by)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is not ComikeEntry entry)
            return;
        var ids = route.Where(l => l.Id != 0).Select(l => l.Id).ToList();
        var at = ids.IndexOf(entry.Circle.Id);
        if (at < 0 || at + by < 0 || at + by >= ids.Count)
            return;
        (ids[at], ids[at + by]) = (ids[at + by], ids[at]);
        SetPlan(ComikePlan.Order(entry.Circle.Day, entry.Circle.Hall), string.Join(' ', ids));
        ShowRoute();
    }

    /// <summary>地図の何もない所を右クリック：始める所・終わる所を決める。</summary>
    internal ContextMenu? MapMenu(MapPoint at)
    {
        if (!comike.IsComike || MapOf(MapHall()) is not { HasArea: false })
            return null;
        var (day, hall) = (Day, MapHall());
        var menu = new ContextMenu { PlacementTarget = Map, Style = (Style)FindResource("DarkContextMenu") };
        foreach (var (text, key) in new[] { ("ここから始める", ComikePlan.Start(day, hall)), ("ここで終わる", ComikePlan.Goal(day, hall)) })
            menu.Items.Add(Item(text, () =>
            {
                SetPlan(key, ComikePlan.TextOf(at));
                RouteMode.IsChecked = true;
                ShowRoute();
            }));
        return menu;
    }

    void ShowRoute() => RouteTask = ShowRouteAsync();

    static MapRect? PlaceOf(ComikeMap map, int day, ComikeEntry entry) => ComikePlace.Parse(entry.Circle.Place) is { } place ? map.Find(place, day) : null;

    /// <summary>そのホールの、これから回るお気に入り。</summary>
    static List<ComikeStop> StopsIn(IReadOnlyList<ComikeEntry> from, ComikeMap map, int day, string hall) =>
        [.. from.Where(e => e.IsFavorite && !e.IsVisited && e.Circle.Day == day && e.Circle.Hall == hall)
            .Select(e => PlaceOf(map, day, e) is { } rect ? new ComikeStop(e.Circle.Id, rect, e.Priority switch { ComikePriority.Must => 3, ComikePriority.Want => 2, _ => 1 }) : null).OfType<ComikeStop>()];

    /// <summary>そのホールの決め方。1 つ回ったら、始める所より、最後に回った所から。</summary>
    ComikeRouteOptions OptionsFor(ComikeMap map, int day, string hall)
    {
        MapRect? At(string key) => ComikePlan.PointOf(plan.GetValueOrDefault(key)) is { } p ? new(p.X, p.Y, 0, 0) : null;
        var last = favorites.Where(f => f.VisitedAt is not null && f.Circle.Day == day && f.Circle.Hall == hall).MaxBy(f => f.VisitedAt);
        return new()
        {
            From = (last is null ? null : PlaceOf(map, day, last)) ?? At(ComikePlan.Start(day, hall)), Goal = At(ComikePlan.Goal(day, hall)),
            First = ComikePlan.Yen(plan.GetValueOrDefault(ComikePlan.First(day, hall))), Order = RouteOrderNow, Wide = IsWide,
            Manual = ComikePlan.ListOf(plan.GetValueOrDefault(ComikePlan.Order(day, hall))),
        };
    }

    /// <summary>地図に出ているホールの、まだ回っていないお気に入り（絞り込んだもの）を並べる。計算は裏でする（多い日で 0.2 秒ほど）。</summary>
    async Task ShowRouteAsync()
    {
        var version = ++routeVersion;
        RouteBar.Visibility = comike.IsComike ? Visibility.Visible : Visibility.Collapsed;
        RouteOrder.Visibility = WholeDay.Visibility = Routing ? Visibility.Visible : Visibility.Collapsed;
        RouteOrder.Content = (IsByHand(Day, MapHall()) ? "自分で直した順" : OrderName(RouteOrderNow)) + " ▾";
        if (Routing && WholeDay.IsChecked == true && Mode == View.Map)
        {
            await ShowDayPlanAsync(version);
            return;
        }
        dayRows = null;
        if (!Routing || Mode != View.Map || Hall.Length == 0 && comike.Halls.Count > 1 || MapOf(MapHall()) is not { HasArea: false } map)
        {
            SetRoute(ComikeRouted.None);
            return;
        }
        var (day, hall) = (Day, MapHall());
        var (stops, options) = (StopsIn(shown, map, day, hall), OptionsFor(map, day, hall));
        var found = await Run(() => ComikeRoute.Plan(map, day, stops, options));
        if (version == routeVersion)
            SetRoute(found);
    }

    static string MetersText(int? meters) => meters is { } m ? $"約 {Math.Max(5, (int)Math.Round(m / 5.0) * 5)} m" : "";

    void ClearNumbers()
    {
        foreach (var entry in entries.Values.Where(e => e.RouteNumber is not null))
            (entry.RouteNumber, entry.LegText) = (null, "");
    }

    void SetRoute(ComikeRouted found)
    {
        ClearNumbers();
        (routed, route) = (found, found.Legs);
        for (var i = 0; i < route.Count; i++)
            if (entries.TryGetValue(route[i].Id, out var entry))
                (entry.RouteNumber, entry.LegText) = (i + 1, MetersText(route[i].Meters));
        ShowOnRoute();
        if (leaving is not null && ReferenceEquals(leaving, selected) && route.Count > 0 && entries.TryGetValue(route[0].Id, out var next))
        {
            Select(next);
            swapped = true; // 指している所に、次の所の「回ったら押す」が来る
        }
        leaving = null;
        ShowMapList();
    }

    /// <summary>地図に、今のホールの道と、始める所・終わる所の旗を出す。</summary>
    void ShowOnRoute()
    {
        MapPoint? At(string key) => Routing ? ComikePlan.PointOf(plan.GetValueOrDefault(key)) : null;
        Map.SetRoute(routed, At(ComikePlan.Start(Day, MapHall())), At(ComikePlan.Goal(Day, MapHall())));
    }

    /// <summary>地図の右の一覧の並び：回る順では、これから回る所（順番）→ 回った所 → そのほか。1 日分では、ホールの見出しも入る。</summary>
    IReadOnlyList<object> MapOrder() => dayRows ??
        (route.Count == 0 ? shown : [.. shown.OrderBy(e => e.RouteNumber ?? (e.IsVisited ? 10_000 : 20_000))]);

    string ListNote() => dayRows is not null ? dayNote : shown.Count == 0 ? NoneText().Text
        : !Routing ? "場所の順。押すと、地図で場所を見せます"
        : MapOf(MapHall()) is { HasArea: true } ? "番号から描いた地図なので、回る順は出せません。公式の地図から配置図を作ると出ます。"
        : route.Count == 0 ? "このホールには、これから回るお気に入りがありません。"
        : $"{(IsByHand(Day, MapHall()) ? "自分で直した順" : OrderName(RouteOrderNow))}：{route.Count} サークル・全部で約 {routed.Meters:N0} m。混雑や通行止めは分からないので、目安です";
}
