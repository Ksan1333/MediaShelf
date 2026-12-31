using System.Windows;
using System.Windows.Threading;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>振り返りの、1 日に使った額（<paramref name="Note"/> は、◎ のうち買えた数など）。</summary>
public sealed record ComikeSumRow(string Title, string Spent, string Note);

/// <summary>振り返りの「追加で買ったサークルを入れる」。</summary>
public sealed record ComikeAddRow;

/// <summary>
/// その日に使った額と、振り返り（2026-12-31 ユーザー希望「買えなかったやつについては後から振り返りできるようにしたい」「追加で購入したサークルについては登録できるように」
/// 「その日使った値段を合計できるようにしたい」）。買うつもりだったのは ◎ だけとして数える（<see cref="ComikeTally"/>）。
/// </summary>
public partial class ComikePage
{
    /// <summary>
    /// 振り返りを出している（日のタブの右端。2026-12-31 ユーザー希望「振り返りを左上の３日目の右において」）。一覧の中身を、買えなかったもの → 追加で買ったもの → 買えたもの の順に替える。
    /// その間は、範囲・ホール・印の絞り込みを使わない（選んだまま残るので、日のタブを押せば元の一覧に戻る）。
    /// </summary>
    bool Reviewing => DayTabs.SelectedItem is ComikeTab { IsReview: true };

    /// <summary>振り返りの前に見ていた日（やめたら戻す）。</summary>
    int dayBefore = 1;

    ComikeTally TallyOf(int day) => ComikeTally.Of(favorites.Where(f => day == 0 || f.Circle.Day == day).Select(f => (f.Priority, f.Result)));

    /// <summary>まだ来ていない日か（日付の分からない回は false）。</summary>
    bool IsComing(int day) => day >= 1 && day <= comike.Days.Count && comike.Days[day - 1] > clock();

    /// <summary>振り返りの、どの見出しに入れるか（null は出さない。まだ来ていない日の「まだ付けていない」も出さない）。</summary>
    ComikeReviewGroup? GroupOf(ComikeEntry entry) =>
        ComikeReview.GroupOf(entry.Priority, entry.Result) is { } group && !(group == ComikeReviewGroup.Left && IsComing(entry.Circle.Day)) ? group : null;

    /// <summary>一覧の上：選んでいる日に使った額と、◎ のうち買えた数（絞り込みには関わらない）。</summary>
    void ShowDayTotal()
    {
        var tally = TallyOf(Day);
        DayTotal.Visibility = tally.Must > 0 || tally.Extra > 0 ? Visibility.Visible : Visibility.Collapsed;
        SpentText.Text = $"{(comike.DayCount == 1 ? "" : Day == 0 ? "全部の日で" : $"{ComikeEvent.DayName(Day)}に")}使った　{ComikeBuys.Yen(tally.Spent)}";
        TallyText.Text = NoteOf(tally);
    }

    /// <summary>「◎ 6 のうち 買えた 2…」と、次の行に「追加で買った 1　金額を入れていない 1」。</summary>
    static string NoteOf(ComikeTally tally)
    {
        var more = string.Join("　", new[] { tally.Extra > 0 ? $"追加で買った {tally.Extra:N0}" : "", tally.NoPrice > 0 ? $"金額を入れていない {tally.NoPrice:N0}" : "" }.Where(t => t.Length > 0));
        return string.Join('\n', new[] { tally.MustText, more }.Where(t => t.Length > 0));
    }

    /// <summary>振り返りを出す・やめる。出すときは、お気に入りの全部の日を、絞り込みなしで見せる。</summary>
    internal void SetReview(bool on)
    {
        if (!on)
            LeaveReview();
        else if (!Reviewing)
        {
            if (Mode != View.Cuts)
                GoTo(View.Cuts);
            searchTimer.Stop();
            loading = true;
            (SearchBox.Text, genre, original) = ("", null, null);
            loading = false;
            LookBack();
            dayBefore = Day;
            PickTab(days[^1]);
            bulkOpen = false;
        }
        FilterChanged();
        if (!on || shown.Count == 0)
            return;
        Select(shown[0]); // いちばん上（買えなかったもの）から見せる
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (Reviewing && Cards.Items.Count > 0)
                Cards.ScrollIntoView(Cards.Items[0]); // 日ごとの合計が見えるように（選んだ行へ送るのも、この順で待っている）
        });
    }

    /// <summary>振り返りをやめて、前に見ていた日へ戻す（一覧は描き直さない）。</summary>
    void LeaveReview()
    {
        if (Reviewing)
            PickDay(dayBefore);
    }

    /// <summary>振り返りの行：日ごとに使った額 → 見出しと、そのサークル。</summary>
    List<object> ReviewRows()
    {
        List<object> rows = [];
        if (Day == 0 && comike.DayCount > 1)
            rows.AddRange(Enumerable.Range(1, comike.DayCount).Select(day => (Day: day, Tally: TallyOf(day))).Where(d => d.Tally.Must > 0 || d.Tally.Extra > 0)
                .Select(d => new ComikeSumRow(comike.DayText(d.Day), ComikeBuys.Yen(d.Tally.Spent), IsComing(d.Day) ? $"◎ {d.Tally.Must:N0}（これから）" : NoteOf(d.Tally))));
        var groups = shown.ToLookup(GroupOf);
        foreach (var group in Enum.GetValues<ComikeReviewGroup>())
        {
            var extra = group == ComikeReviewGroup.Extra;
            if (!groups.Contains(group) && !extra)
                continue;
            rows.Add(new ComikeDayRow($"{ComikeReview.TitleOf(group)}　{groups[group].Count():N0}"));
            if (extra)
                rows.Add(new ComikeAddRow());
            rows.AddRange(groups[group]);
        }
        return rows;
    }

    /// <summary>「追加で買ったサークルを入れる」：すべてのサークルから探せるようにする。</summary>
    void OnFindExtra(object sender, RoutedEventArgs e) => FindExtra();

    internal void FindExtra()
    {
        SetReview(false);
        if (circles.Count == 0)
        {
            status("この回のサークルの一覧がないので、探せません。右上の「…」から取り込んでください。");
            return;
        }
        SearchEverywhere();
        SearchBox.Focus();
        status("サークルの名前か場所（ア05）を書いて探し、「＋ 追加で買った」を押してください。");
    }
}
