using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>1 つも出せないときに、ほかの所へ移るボタン。</summary>
public sealed record ComikeJump(string Text, string? Hint, Action Go);

/// <summary>1 つも出せないときの文とボタンと、寄り道（すべてのサークルから探す・ジャンルで絞る）から前の見かたへの戻り。</summary>
public partial class ComikePage
{
    /// <summary>一覧の見かた：範囲・日・ホールと、印などの絞り込み（<see cref="Marks"/> のうち、入れてあるもの）。</summary>
    sealed record Seen(RadioButton Scope, int Day, string Hall, int Filters);

    /// <summary>寄り道の前の見かた。範囲を自分で選び直したら忘れる。</summary>
    Seen? before;

    /// <summary>日・ホールで分ける前の、絞り込みに合うサークル。</summary>
    IReadOnlyList<ComikeEntry> matches = [];

    ToggleButton[] Marks => [OnlyMust, OnlyWant, OnlyMaybe, OnlyNoMenu, OnlyNotVisited];

    Seen Now() => new(ShowEverything.IsChecked == true ? ShowEverything : ShowKnown.IsChecked == true ? ShowKnown : ShowFavorites,
        backToAllDays ? 0 : Day, backToAllHalls ? "" : Hall, Marks.Select((m, i) => m.IsChecked == true ? 1 << i : 0).Sum());

    void Look(Seen seen)
    {
        loading = true;
        seen.Scope.IsChecked = true;
        PickDay(seen.Day);
        PickHall(seen.Hall);
        foreach (var (mark, i) in Marks.Select((m, i) => (m, i)))
            mark.IsChecked = (seen.Filters & 1 << i) != 0;
        backToAllDays = backToAllHalls = false;
        loading = false;
    }

    /// <summary>探す言葉もジャンルもなくなったら、寄り道の前の見かたに戻す（一覧は描き直さない）。戻したら true。</summary>
    bool LookBack()
    {
        if (before is not { } seen || genre is not null || original is not null || SearchBox.Text.Trim().Length > 0)
            return false;
        before = null;
        if (seen.Scope == ShowFavorites && favorites.Count == 0 || seen.Scope == ShowKnown && known.Count == 0)
            return false; // 空の一覧には戻さない
        Look(seen);
        return true;
    }

    // ───────────── 1 つも出せないとき ─────────────

    /// <summary>印・ジャンル・ホールで絞っている（地図はいつも 1 つのホールなので、ホールは数えない）。</summary>
    bool IsNarrowed => genre is not null || original is not null || !Reviewing && Marks.Any(m => m.IsChecked == true) || Mode == View.Cuts && Hall.Length > 0;

    /// <summary>探した言葉が、すべてのサークルにもなかった。</summary>
    bool nowhere;

    (string Title, string Text) NoneText()
    {
        var place = PlaceName(Day, Hall);
        var at = place.Length > 0 ? place + "に、" : "";
        var scope = Reviewing ? "振り返り" : ShowEverything.IsChecked == true ? "" : ShowKnown.IsChecked == true ? "作者別の人" : "お気に入り";
        if (SearchBox.Text.Trim() is { Length: > 0 } text)
            return ("見つかりません", $"{(scope.Length > 0 ? $"{(place.Length > 0 ? place + "の" : "")}{scope}に、" : at)}「{text}」に合うサークルはありません。" + (nowhere ? "\nすべてのサークルにもありません。別の言葉で探してください。" : ""));
        if (Reviewing)
            return ("まだ何も付けていません", at + "「買えた」「買えなかった」を付けたサークルはありません。\nサークルを選んで付けると、ここで振り返れます。");
        var done = OnlyNotVisited.IsChecked == true ? Source.Count(e => PassesMark(e, visitedToo: true) && (Day == 0 || e.Circle.Day == Day) && (Hall.Length == 0 || e.Circle.Hall == Hall)) : 0;
        return done > 0 ? ("全部回りました", $"{(place.Length > 0 ? place + "の " : "")}{done:N0} サークルは、全部「回った」になっています。")
            : IsNarrowed ? ("サークルがありません", at + "この絞り込みに合うサークルはありません。")
            : ("サークルがありません", at + (scope.Length > 0 ? $"{scope}のサークルはありません。" : "サークルはありません。"));
    }

    int jumpsVersion;

    /// <summary>「すべてのサークル」での数を数える処理（テストで待つため）。</summary>
    internal Task JumpsTask { get; private set; } = Task.CompletedTask;

    /// <summary>1 つも出せないときに、合うサークルのいる日・ホールと、「すべてのサークルから探す」「絞り込みをやめる」のボタンを出す（一覧は真ん中、地図は右の一覧）。</summary>
    void ShowJumps(bool none)
    {
        var version = ++jumpsVersion;
        nowhere = false;
        EmptyJumps.ItemsSource = MapJumps.ItemsSource = null;
        if (!none)
            return;
        if (Reviewing && SearchBox.Text.Trim().Length == 0)
        {
            EmptyJumps.ItemsSource = new ComikeJump[] { new("＋ 追加で買ったサークルを入れる", "すべてのサークルから探して、「追加で買った」を押す", FindExtra), new("振り返りをやめる", null, () => SetReview(false)) };
            return;
        }
        var (words, onMap) = (ComikeEntry.WordsOf(SearchBox.Text), Mode == View.Map);
        var places = PlacesOf(onMap).ToList();
        var wider = (Reviewing || ShowEverything.IsChecked != true) && circles.Count > 0;
        Put(null);
        if (wider && words.Count > 0)
            JumpsTask = CountAsync();

        void Put(int? count)
        {
            List<ComikeJump> jumps = [.. places];
            if (wider && words.Count > 0 && count != 0)
                jumps.Add(new($"すべてのサークルから探す（{(count is { } n ? n.ToString("N0") : "…")}）", "お気に入りに入れていないサークルからも探す。言葉を消すと、今の一覧に戻る", SearchEverywhere));
            else if (wider && words.Count == 0 && !IsNarrowed)
                jumps.Add(new("すべてのサークルを見る", "◎・○・△ を押すと、お気に入りに入ります", () => ShowEverything.IsChecked = true));
            if (IsNarrowed)
                jumps.Add(new("絞り込みをやめる", onMap ? "印・ジャンルの絞り込みを外す" : "印・ジャンル・ホールの絞り込みを外す", ClearFilters));
            (onMap ? MapJumps : EmptyJumps).ItemsSource = jumps;
        }

        async Task CountAsync()
        {
            var (all, kind, work) = (circles, genre, original);
            var count = await Run(() => all.Count(c => (kind is null || c.Genre == kind) && (work is null || c.Originals.Contains(work)) && ComikeEntry.Matches(c, words)));
            if (version != jumpsVersion)
                return;
            nowhere = count == 0;
            Put(count);
            if (nowhere)
                EmptyText.Text = MapListText.Text = NoneText().Text;
        }
    }

    /// <summary>絞り込みに合うサークルのいる、ほかの日・ホール（今の日のほかのホールが先）。ホールで絞っていない一覧では、日だけ。</summary>
    IEnumerable<ComikeJump> PlacesOf(bool onMap)
    {
        const int most = 6;
        var byHall = comike.Halls.Count > 1 && (onMap || Hall.Length > 0);
        var order = halls.Select(h => h.Key).ToList();
        return matches.Where(e => !onMap || !ComikeCompanies.IsCompany(e.Circle)).CountBy(e => (e.Circle.Day, Hall: byHall ? e.Circle.Hall : ""))
            .Where(g => order.Contains(g.Key.Hall)).OrderBy(g => g.Key.Day != Day).ThenBy(g => g.Key.Day).ThenBy(g => order.IndexOf(g.Key.Hall)).Take(most)
            .Select(g => new ComikeJump($"{PlaceName(g.Key.Day == Day ? 0 : g.Key.Day, g.Key.Hall)}を見る（{g.Value:N0}）", null, () => GoToPlace(g.Key.Day, g.Key.Hall)));
    }

    /// <summary>「1日目の東1・2・3」（0 と空は、書かない）。</summary>
    string PlaceName(int day, string hall) =>
        string.Join("の", new[] { comike.DayCount == 1 || day == 0 ? "" : ComikeEvent.DayName(day), hall.Length == 0 ? "" : halls.First(h => h.Key == hall).Text }.Where(t => t.Length > 0));

    void OnJump(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not ComikeJump jump)
            return;
        jump.Go();
        swapped = true;
        FocusInside(); // 押したボタンは消える
    }

    void GoToPlace(int day, string hall)
    {
        PickDay(day);
        PickHall(hall);
        FilterChanged();
        SelectOnly();
    }

    /// <summary>地図では、1 つだけ見つかったサークルを選ぶ（机に印が付く）。</summary>
    void SelectOnly()
    {
        if (Mode == View.Map && shown is [var only])
            Select(only);
    }

    /// <summary>「すべてのサークルから探す」：この回の全部の日とホールから探す。</summary>
    void SearchEverywhere()
    {
        LeaveReview(); // 振り返りは、付けたものだけの一覧
        before ??= Now();
        Look(new(ShowEverything, comike.DayCount > 1 ? 0 : 1, "", 0));
        FilterChanged();
        if (shown.Count == 0 && matches.Count > 0)
            GoTo(View.Cuts); // 地図のない企業ブースだけが見つかった
        SelectOnly();
    }

    void ClearFilters()
    {
        genre = original = null;
        LookBack();
        loading = true;
        foreach (var mark in Marks)
            mark.IsChecked = false;
        if (Mode == View.Cuts)
            PickHall("");
        loading = false;
        FilterChanged();
    }
}
