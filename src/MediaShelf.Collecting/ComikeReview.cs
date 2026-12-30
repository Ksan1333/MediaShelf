namespace MediaShelf.Collecting;

/// <summary>振り返りの見出し（この順に並べる）。</summary>
public enum ComikeReviewGroup { Mail, Unknown, NoMail, Left, Extra, Bought, Got, Skip, Other }

/// <summary>
/// 即売会の数え方（2026-12-31 ユーザー希望「最終的に◎のみを購入意思のあったサークルとして扱いたい」「その日使った値段を合計できるようにしたい」）。
/// 買うつもりだったのは ◎ だけ。◎ のほかで買ったものは「追加」に数え、◎ のほかで買えなかったものは数に入れない。使った額は、印に関係なく全部。
/// Go も同じ決まり（web/js/comike-data.js の tallyOf・groupOf）。
/// </summary>
/// <param name="Must">◎ のサークルの数。</param>
/// <param name="Bought">そのうち、買えた数。</param>
/// <param name="Missed">そのうち、買えなかったままの数。</param>
/// <param name="Settled">そのうち、買えなかったが、あとで手に入れたか、買わないことにした数。</param>
/// <param name="Extra">◎ のほかで買った数。</param>
/// <param name="Spent">使った額。</param>
/// <param name="NoPrice">買えたのに、金額を入れていない数。</param>
public sealed record ComikeTally(int Must, int Bought, int Missed, int Settled, int Extra, long Spent, int NoPrice)
{
    /// <summary>◎ で、まだ何も付けていない数。</summary>
    public int Left => Must - Bought - Missed - Settled;

    public static ComikeTally Of(IEnumerable<(ComikePriority? Mark, ComikeResult Result)> circles)
    {
        var (must, bought, missed, settled, extra, spent, noPrice) = (0, 0, 0, 0, 0, 0L, 0);
        foreach (var (mark, result) in circles)
        {
            var wanted = mark == ComikePriority.Must;
            must += wanted ? 1 : 0;
            if (result.Outcome == ComikeOutcome.Bought)
            {
                (bought, extra) = wanted ? (bought + 1, extra) : (bought, extra + 1);
                spent += result.Paid ?? 0;
                noPrice += result.Paid is null ? 1 : 0;
            }
            else if (wanted && result.Outcome == ComikeOutcome.Missed)
                (missed, settled) = result.IsMissing ? (missed + 1, settled) : (missed, settled + 1);
        }
        return new(must, bought, missed, settled, extra, spent, noPrice);
    }

    /// <summary>「◎ 12 のうち 買えた 5・買えなかった 2・まだ 5」（◎ がなければ空）。</summary>
    public string MustText => Must == 0 ? "" : $"◎ {Must:N0} のうち "
        + string.Join("・", new[] { $"買えた {Bought:N0}", Missed > 0 ? $"買えなかった {Missed:N0}" : "", Left > 0 ? $"まだ {Left:N0}" : "" }.Where(t => t.Length > 0));
}

/// <summary>振り返り：付けたものを、見出しごとに分ける。</summary>
public static class ComikeReview
{
    /// <summary>どの見出しに入れるか（印も結果もないものは null）。</summary>
    public static ComikeReviewGroup? GroupOf(ComikePriority? mark, ComikeResult result) => (mark, result) switch
    {
        (null, _) => null,
        (ComikePriority.Must, { Outcome: ComikeOutcome.Bought }) => ComikeReviewGroup.Bought,
        (ComikePriority.Must, { Outcome: ComikeOutcome.None }) => ComikeReviewGroup.Left,
        (ComikePriority.Must, { Got: true }) => ComikeReviewGroup.Got,
        (ComikePriority.Must, { Skip: true }) => ComikeReviewGroup.Skip,
        (ComikePriority.Must, { Consigned: true }) => ComikeReviewGroup.Mail,
        (ComikePriority.Must, { Consigned: false }) => ComikeReviewGroup.NoMail,
        (ComikePriority.Must, _) => ComikeReviewGroup.Unknown,
        (_, { Outcome: ComikeOutcome.Bought }) => ComikeReviewGroup.Extra,
        (_, { Outcome: ComikeOutcome.Missed }) => ComikeReviewGroup.Other,
        _ => null,
    };

    public static string TitleOf(ComikeReviewGroup group) => group switch
    {
        ComikeReviewGroup.Mail => "買えなかった　委託あり",
        ComikeReviewGroup.Unknown => "買えなかった　委託は分からない",
        ComikeReviewGroup.NoMail => "買えなかった　委託なし",
        ComikeReviewGroup.Left => "◎ で、まだ付けていない",
        ComikeReviewGroup.Extra => "追加で買った",
        ComikeReviewGroup.Bought => "◎ で、買えた",
        ComikeReviewGroup.Got => "あとで手に入れた",
        ComikeReviewGroup.Skip => "買わないことにした",
        _ => "◎ のほかで、買えなかった",
    };
}
