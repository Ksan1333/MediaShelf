using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CommunityToolkit.Mvvm.ComponentModel;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>品物・持ち物 1 つ（押すと「✓」が付く）。</summary>
public sealed record ComikeCheck(int Index, string Name, string Price, bool Done, bool SoldOut = false, bool Mail = false, bool Got = false, string? Url = null)
{
    /// <summary>会場で買えなかったもの（「通販」「入手できた」のボタンを出す）。</summary>
    public bool Missed => SoldOut || Mail || Got;

    /// <summary>行に書いてある委託先のページ。</summary>
    public bool HasUrl => Url is not null;
}

/// <summary>1 日分の軍資金。</summary>
public sealed partial class ComikeDayBudget(int day, string text, string summary, string budget, Action<ComikeDayBudget> changed) : ObservableObject
{
    public int Day => day;
    public string Text => text;

    /// <summary>買うものの合計と、もう使った金額。</summary>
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

    // ───────────── 買えた・おつり ─────────────

    void ShowBuys()
    {
        var text = BuysBox.Text;
        var (items, total) = (ComikeBuys.Parse(text), ComikeBuys.Total(text));
        BuyChecks.ItemsSource = ChecksOf(text);
        AllBought.Visibility = RestSoldOut.Visibility = items.Any(b => b.IsOpen) ? Visibility.Visible : Visibility.Collapsed;
        RestSoldOut.Content = items.Any(b => !b.IsOpen) ? "残りは完売" : "全部完売";
        RestMail.Visibility = items.Count == 0 || items.Any(b => b.IsOpen || b.SoldOut) ? Visibility.Visible : Visibility.Collapsed;
        RestMail.Content = items.Any(b => !b.IsOpen && !b.SoldOut) ? "残りは通販で買う" : "あとで通販で買う";
        var missed = items.Any(b => (b.SoldOut || b.Mail) && !b.Got);
        MailPane.Visibility = missed ? Visibility.Visible : Visibility.Collapsed;
        MailButtons.ItemsSource = selected is { } entry && missed ? MailSitesOf(entry.Circle).ToList() : null;
        ChangePane.Visibility = total > 0 ? Visibility.Visible : Visibility.Collapsed;
        BuysTotal.Text = TotalText(text);
        ShowChange();
    }

    /// <summary>委託先：一覧に載っている店の商品のページと、サークル名で探すページ。</summary>
    static IEnumerable<ComikeSite> MailSitesOf(ComikeCircle circle) =>
        circle.Works.Where(w => Comike.IsShop(w.Site)).Select(w => new ComikeSite("mail", $"{Comike.SiteName(w.Site)}の商品", w.Url))
            .Concat(Shops.MailSearches(circle.Name, circle.Adult).Select(s => new ComikeSite("mail", $"{s.Name}{(char.IsAscii(s.Name[^1]) ? " " : "")}で探す", s.Url)));

    static string TotalText(string text)
    {
        var (all, total) = (ComikeBuys.Parse(text), ComikeBuys.Total(text));
        var (items, mail) = (all.Where(b => !b.Mail).ToList(), all.Where(b => b.Mail).ToList());
        var (free, sold) = (items.Count(b => b.Price is null && b.AtVenue), items.Count(b => b.SoldOut));
        string[] notes = [.. free > 0 ? [$"値段なし {free}"] : Array.Empty<string>(), .. sold > 0 ? [$"完売 {sold}"] : Array.Empty<string>()];
        var venue = items.Count == 0 ? "" : items.All(b => b.Price is null) ? "行の終わりに値段を書くと、合計を出します" : $"合計 {ComikeBuys.Yen(total)}" + (notes.Length > 0 ? $"（{string.Join("・", notes)}）" : "");
        var post = mail.Count == 0 ? "" : $"通販 {mail.Count} つ" + (ComikeBuys.MailTotal(text) is > 0 and var cost ? $" {ComikeBuys.Yen(cost)}" : "") + (mail.Count(b => b.Ordered && !b.Got) is > 0 and var ordered ? $"（注文済み {ordered}）" : "");
        var got = all.Count(b => b.Got) is > 0 and var had ? $"入手できた {had}" : "";
        return string.Join("　", new[] { venue, post, got }.Where(t => t.Length > 0));
    }

    static List<ComikeCheck> ChecksOf(string text) =>
        [.. ComikeBuys.Parse(text).Select((b, i) => new ComikeCheck(i, b.Count > 1 ? $"{b.Name} ×{b.Count}" : b.Name, b.Total is { } t ? ComikeBuys.Yen(t) : "", b.Bought || b.Ordered || b.Got, b.SoldOut, b.Mail, b.Got, b.Url))];

    void OnPaidChanged(object sender, TextChangedEventArgs e) => ShowChange();

    /// <summary>おつり：まだ買っていないものの合計（全部買えていれば、全部の合計）を払うとき。</summary>
    void ShowChange()
    {
        var text = BuysBox.Text;
        var cost = ComikeBuys.Total(text) - ComikeBuys.Spent(text) is > 0 and var rest ? rest : ComikeBuys.Total(text);
        ChangeText.Text = Digits(PaidBox.Text) is not { } paid ? $"代金 {ComikeBuys.Yen(cost)}" : paid >= cost ? $"おつり {ComikeBuys.Yen(paid - cost)}" : $"あと {ComikeBuys.Yen(cost - paid)}";
    }

    /// <summary>金額の欄（全角・「,」・「円」も可）。</summary>
    internal static long? Digits(string text) => ComikePlan.Yen(text.Normalize(System.Text.NormalizationForm.FormKC).Replace(",", "").Replace("円", "").Trim()) is { } yen and < 100_000_000 ? yen : null;

    void OnBuyCheck(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ComikeCheck item && selected is { } entry)
        {
            SaveMemo(); // 書いている途中の文から
            SetBuys(entry, ComikeBuys.WithBought(entry.Buys, item.Index, !item.Done));
        }
    }

    /// <summary>品物の右の「完売」（もう一度押すと外す）。</summary>
    void OnSoldOut(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ComikeCheck item && selected is { } entry)
        {
            SaveMemo();
            SetBuys(entry, ComikeBuys.WithSoldOut(entry.Buys, item.Index, !item.SoldOut));
        }
    }

    /// <summary>買えなかった品物の「通販」：あとで通販で買う（もう一度押すと、完売に戻す）。</summary>
    void OnMail(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ComikeCheck item && selected is { } entry)
        {
            SaveMemo();
            SetBuys(entry, ComikeBuys.WithMail(entry.Buys, item.Index, !item.Mail));
        }
    }

    /// <summary>買えなかった品物の「入手できた」：委託や通販で、あとから手に入った（もう一度押すと、買えなかったものに戻す）。</summary>
    void OnGot(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ComikeCheck item && selected is { } entry)
        {
            SaveMemo();
            SetBuys(entry, ComikeBuys.WithGot(entry.Buys, item.Index, !item.Got));
        }
    }

    /// <summary>品物の「委託先」：行に書いた URL を開く。</summary>
    void OnBuyUrl(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (((FrameworkElement)sender).DataContext is ComikeCheck { Url: { } url })
            OpenPage(new("mail", "委託先", url));
    }

    /// <summary>「あとで通販で買う」：買えていないものを全部通販にして、会場では回ったことにする。</summary>
    void OnRestMail(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        SaveMemo();
        SetBuys(entry, ComikeBuys.WithMail(entry.Buys, null, true));
        SetVisited(entry, true);
    }

    /// <summary>「通販で買う」の絞り込みの前に見ていた日とホール（どの日のサークルでも、まとめて出すため）。</summary>
    (int Day, string Hall)? beforeMail;

    void OnMailFilter(object sender, RoutedEventArgs e)
    {
        if (OnlyMail.IsChecked == true)
        {
            beforeMail = (Day, Hall);
            OnlyNotVisited.IsChecked = false; // 通販にしたサークルは、回ったことになっている
            if (comike.DayCount > 1 && Mode != View.Map)
                PickDay(0);
            if (Mode != View.Map)
                PickHall("");
        }
        else if (beforeMail is { } back && Day == 0 && Hall.Length == 0)
        {
            PickDay(back.Day);
            PickHall(back.Hall);
        }
        FilterChanged();
    }

    /// <summary>まだ買えていないものが全部完売なら、そのサークルは回ったことにする。</summary>
    void OnRestSoldOut(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        SaveMemo();
        SetBuys(entry, ComikeBuys.WithSoldOut(entry.Buys, null, true));
        SetVisited(entry, true);
    }

    /// <summary>全部買えたら、そのサークルは回ったことにする。</summary>
    void OnAllBought(object sender, RoutedEventArgs e)
    {
        if (selected is not { } entry)
            return;
        SaveMemo();
        SetBuys(entry, ComikeBuys.WithBought(entry.Buys, null, true));
        SetVisited(entry, true);
    }

    internal void SetBuys(ComikeEntry entry, string buys)
    {
        entry.Buys = store.EditComikeBuys(comike.Id, entry.Circle.Id, entry.Buys, buys);
        writes++;
        ShowTexts(entry);
        ShowTotals();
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
            var (left, spent) = MoneyOf(day);
            var row = new ComikeDayBudget(day, comike.DayText(day), $"これから買うもの {ComikeBuys.Yen(left)}　使った {ComikeBuys.Yen(spent)}",
                plan.GetValueOrDefault(ComikePlan.Budget(day), ""), OnBudget);
            ShowRest(row);
            return row;
        }).ToList();
        ShowItems();
    }

    /// <summary>その日の、これから回る所でまだ買っていないものと、もう使った分。完売のものと、回ったのに買えなかったものは数えない。</summary>
    (long Left, long Spent) MoneyOf(int day)
    {
        var circles = favorites.Where(f => f.Circle.Day == day).ToList();
        return (circles.Where(c => !c.IsVisited).Sum(c => ComikeBuys.Total(c.Buys) - ComikeBuys.Spent(c.Buys)), circles.Sum(c => ComikeBuys.Spent(c.Buys)));
    }

    void ShowRest(ComikeDayBudget row)
    {
        var (left, spent) = MoneyOf(row.Day);
        var rest = (Digits(row.Budget) ?? 0) - spent - left;
        row.IsShort = Digits(row.Budget) is not null && rest < 0;
        row.Rest = Digits(row.Budget) is null ? "" : rest < 0 ? $"{ComikeBuys.Yen(-rest)} 足りません" : $"全部買っても {ComikeBuys.Yen(rest)} 残ります";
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
            .Select((l, i) => new ComikeCheck(i, l.TrimStart('✓', ' '), "", l.StartsWith('✓'))).ToList();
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
