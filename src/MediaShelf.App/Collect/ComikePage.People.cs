using System.Globalization;
using System.Windows;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>詳しい欄の「この人のほかの場所」の 1 つ。</summary>
public sealed record ComikeOther(ComikeEntry Entry, string Text);

/// <summary>
/// 同じ人の、ほかの日の場所（2026-12-30 ユーザー指摘「２日目と３日目参加してる人だと、２日目しか登録されてないことがある」）。
/// コミケの一覧は日ごとに別のサークルなので、片方だけがお気に入りに入っていた。入れるときは同じ印で一緒に入れ、前からの分は上の帯で足す。
/// </summary>
public partial class ComikePage
{
    /// <summary>同じ人のほかの場所（<see cref="circles"/> から作る。3 万サークルで 0.5 秒ほどかかるので、裏で作る）。</summary>
    ComikeSamePeople people = new([]);

    bool othersBarHidden;

    /// <summary>自分で外した場所（もう勧めない）。</summary>
    SortedSet<long> Declined => ComikePlan.IdsOf(plan.GetValueOrDefault(ComikePlan.Declined));

    /// <summary>同じ人の、まだお気に入りに入れていないほかの日の場所（終わった日と、自分で外した場所は除く）。</summary>
    IEnumerable<ComikeCircle> MissingDays(ComikeEntry entry, SortedSet<long> declined)
    {
        var today = clock();
        return comike.IsOver(today) ? [] : people.OthersOf(entry.Circle).Where(c => c.Day != entry.Circle.Day && !comike.IsPast(c.Day, today) && !declined.Contains(c.Id)
            && !(entries.TryGetValue(c.Id, out var other) && other.IsFavorite));
    }

    /// <summary>お気に入りの人の、足りないほかの日の場所と、付ける印（その人と同じ）。追加で買っただけの人は、ほかの日にも行くわけではないので除く。</summary>
    List<(ComikeCircle Circle, ComikePriority Priority)> MissingDays()
    {
        var declined = Declined;
        return [.. favorites.Where(f => f.Priority != ComikePriority.Extra).SelectMany(f => MissingDays(f, declined).Select(c => (Circle: c, Priority: f.Priority!.Value))).GroupBy(m => m.Circle.Id).Select(g => g.MaxBy(m => m.Priority)).OrderBy(m => m.Circle, ComikeCircleOrder.Instance)];
    }

    void ShowOthersBar()
    {
        var missing = othersBarHidden || Mode is not (View.Cuts or View.Map) ? [] : MissingDays();
        OthersBar.Visibility = missing.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OthersText.Text = $"お気に入りの人が、ほかの日にも出ます：{string.Join("・", missing.GroupBy(m => m.Circle.Day).Select(g => $"{ComikeEvent.DayName(g.Key)}に {g.Count():N0} か所"))}（まだお気に入りに入っていません）";
        OthersText.ToolTip = string.Join('\n', missing.Take(30).Select(m => $"{ComikeEvent.DayName(m.Circle.Day)}　{m.Circle.Place}　{m.Circle.Name}")) + (missing.Count > 30 ? $"\nほか {missing.Count - 30:N0} か所" : "");
        OthersButton.Content = $"{missing.Count:N0} か所を足す";
        ShowRegisterBar(); // 帯は一度に 1 つだけ
    }

    void OnHideOthersBar(object sender, RoutedEventArgs e)
    {
        othersBarHidden = true;
        ShowOthersBar();
    }

    async void OnAddOthers(object sender, RoutedEventArgs e) => await AddOthersAsync();

    /// <summary>足りないほかの日の場所を、その人と同じ印でまとめて入れる。</summary>
    internal async Task AddOthersAsync()
    {
        var missing = MissingDays();
        if (missing.Count == 0)
            return;
        SaveMemo();
        Save(missing);
        await ReloadAsync();
        status($"ほかの日の {missing.Count:N0} か所を、お気に入りに入れました（{string.Join("・", missing.GroupBy(m => m.Circle.Day).Select(g => $"{ComikeEvent.DayName(g.Key)} {g.Count():N0}"))}）。");
    }

    void Save(IReadOnlyList<(ComikeCircle Circle, ComikePriority Priority)> list)
    {
        store.SaveComikeFavorites(comike.Id, list);
        foreach (var (circle, _) in list)
            if (EntryOf(circle).Creator is { } creator)
            {
                store.SetComikeCreator(comike.Id, circle.Id, creator.Id);
                store.AddToCreator(creator.Id, ComikeCreators.EventTags(comike.Id, circle)); // 「C109-3日目」なども
            }
        writes++;
    }

    /// <summary>お気に入りに入れた人の、ほかの日の場所も同じ印で入れる。入れた場所を書いた文を返す（なければ空）。</summary>
    string AddOtherDays(ComikeEntry entry, ComikePriority priority)
    {
        var missing = MissingDays(entry, Declined).ToList();
        if (missing.Count == 0)
            return "";
        Save([.. missing.Select(c => (c, priority))]);
        foreach (var circle in missing)
        {
            var other = EntryOf(circle);
            other.Priority = priority;
            favorites.Add(other);
        }
        favorites = [.. favorites.OrderBy(e => e.Circle, ComikeCircleOrder.Instance)];
        return $"ほかの日の {string.Join("・", missing.Select(c => $"{ComikeEvent.DayName(c.Day)} {c.Place}"))} も入れました。";
    }

    /// <summary>自分で外した場所を覚える（入れ直したら忘れる）。</summary>
    void Decline(ComikeEntry entry, bool declined)
    {
        var list = Declined;
        if (declined ? people.OthersOf(entry.Circle).Any(c => c.Day != entry.Circle.Day) && list.Add(entry.Circle.Id) : list.Remove(entry.Circle.Id))
            SetPlan(ComikePlan.Declined, string.Join(' ', list));
    }

    /// <summary>詳しい欄の「この人のほかの場所」。</summary>
    void ShowOthers(ComikeEntry entry)
    {
        var others = people.OthersOf(entry.Circle).Select(c => new ComikeOther(EntryOf(c), string.Join("　", new[] { comike.DayText(c.Day), c.Place, c.Name == entry.Circle.Name ? "" : c.Name }.Where(t => t.Length > 0)))).ToList();
        OtherPlaces.ItemsSource = others;
        OthersPane.Visibility = others.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>行に出す、ほかに出る日（「3日目も」）。</summary>
    string OtherDaysOf(ComikeEntry entry) =>
        string.Join("・", people.OthersOf(entry.Circle).Select(c => c.Day).Where(d => d != entry.Circle.Day).Distinct().Order().Select(ComikeEvent.DayName)) is { Length: > 0 } others ? others + "も" : "";

    /// <summary>ほかの日の場所を押した：その日の一覧（地図なら、その場所）で見せる。</summary>
    void OnOther(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ComikeOther { Entry: var entry })
            GoToOther(entry);
    }

    internal void GoToOther(ComikeEntry entry)
    {
        if (Mode == View.Map)
        {
            ShowOnMap(entry);
            return;
        }
        if (Mode == View.Cuts && (Day != 0 && Day != entry.Circle.Day || Hall.Length > 0 && Hall != entry.Circle.Hall))
        {
            if (Day != 0)
                PickDay(entry.Circle.Day);
            PickHall("");
            ShowCircles();
        }
        Select(entry);
    }
}
