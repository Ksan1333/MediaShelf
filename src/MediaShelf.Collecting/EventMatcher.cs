namespace MediaShelf.Collecting;

/// <summary>作者とサークルを結び付けた理由。</summary>
public enum EventMatchKind { Account, Circle, Name }

/// <summary>登録した作者と、その人のサークル。</summary>
public sealed record EventMatch(long CreatorId, ComikeCircle Circle, EventMatchKind How);

/// <summary>
/// 即売会のサークルの一覧から、登録した作者を見つける（2026-12-23 ユーザー希望「他のイベントを自動で紐づけたり」）。
/// X・pixiv などのアカウントが同じ → サークル名が同じ → ペンネームが同じ、の順に確か。名前だけのときは、ありふれた短い名前・同じ名前の別のサークルがあるもの・
/// アカウントが食い違うものを除く（同じサークルが 2 日とも出ているのは、1 つと数える）。
/// 2 つ目からの X は、自己紹介に書いてあったほかの人のことがあるので、名前も合うときだけ使う（<see cref="ComikeCreators.IsOwn"/>）。
/// </summary>
public static class EventMatcher
{
    /// <summary>名前だけで同じ人とみなす、いちばん短い長さ。</summary>
    private const int LeastLetters = 4;

    public static List<EventMatch> Match(IReadOnlyList<CreatorSummary> creators, IReadOnlyList<ComikeCircle> circles)
    {
        var byAccount = new Dictionary<(string, string), CreatorSummary>();
        foreach (var creator in creators)
            foreach (var account in creator.Accounts.Where(a => a.Source != Sources.Web))
                byAccount.TryAdd((account.Source, account.AccountId), creator);
        var byCircle = Names(creators, c => c.Circles.Append(ComikeCreators.CircleIn(c.Name) ?? ""));
        var byName = Names(creators, c => c.Aliases.Append(ComikeCreators.NameOnly(c.Name)));
        var sameName = circles.SelectMany(c => ComikeCreators.Authors(c).Select(a => (Author: ComikeCreators.Key(a), Circle: ComikeCreators.Key(c.Name)))).Distinct()
            .GroupBy(k => k.Author).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var found = new List<EventMatch>();
        foreach (var circle in circles)
        {
            var accounts = AccountsOf(circle);
            var sure = accounts.Select(a => byAccount.GetValueOrDefault((a.Source, a.AccountId))).OfType<CreatorSummary>().DistinctBy(c => c.Id)
                .Where(c => ComikeCreators.IsOwn(c, circle)).ToList();
            if (sure.Count > 0)
            {
                found.AddRange(sure.Select(c => new EventMatch(c.Id, circle, EventMatchKind.Account)));
                continue;
            }
            if (byCircle.GetValueOrDefault(ComikeCreators.Key(circle.Name)) is { Count: 1 } own && !Differs(own[0], accounts))
                found.Add(new(own[0].Id, circle, EventMatchKind.Circle));
            else
                foreach (var key in ComikeCreators.Authors(circle).Select(ComikeCreators.Key).Distinct())
                    if (byName.GetValueOrDefault(key) is { Count: 1 } same && sameName[key] == 1 && !Differs(same[0], accounts))
                        found.Add(new(same[0].Id, circle, EventMatchKind.Name));
        }
        return found;
    }

    private static Dictionary<string, List<CreatorSummary>> Names(IReadOnlyList<CreatorSummary> creators, Func<CreatorSummary, IEnumerable<string>> namesOf)
    {
        var map = new Dictionary<string, List<CreatorSummary>>(StringComparer.Ordinal);
        foreach (var creator in creators)
            foreach (var key in namesOf(creator).Select(ComikeCreators.Key).Where(k => k.Length >= LeastLetters).Distinct())
                (map.TryGetValue(key, out var list) ? list : map[key] = []).Add(creator);
        return map;
    }

    /// <summary>同じサイトの、別のアカウントを持っている（名前が同じだけの別の人）。</summary>
    private static bool Differs(CreatorSummary creator, IReadOnlyList<AccountRef> accounts) =>
        accounts.Any(a => creator.Accounts.Any(b => b.Source == a.Source) && !creator.Accounts.Any(b => b.Source == a.Source && b.AccountId == a.AccountId));

    private static List<AccountRef> AccountsOf(ComikeCircle circle) => [.. ComikeCreators.Accounts(circle).Where(a => a.Source != Sources.Web)];
}
