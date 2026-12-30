namespace MediaShelf.Collecting;

/// <summary>
/// 同じ人の、ほかの日・ほかの場所のサークル（2026-12-30 ユーザー指摘「２日目と３日目参加してる人だと、２日目しか登録されてないことがある」）。
/// コミケの一覧は、日ごとに別のサークルの番号を付けるので、お気に入りには片方の日しか入らない。
/// X・pixiv などのアカウントが同じか、サークル名と作者の両方が同じなら、同じ人とみなす。
/// </summary>
public sealed class ComikeSamePeople
{
    /// <summary>これより多くのサークルが同じアカウントを書いていれば、本人のものではない（催しや団体のアカウント）。</summary>
    const int Most = 4;

    readonly Dictionary<string, List<ComikeCircle>> byKey = new(StringComparer.Ordinal);

    /// <summary>もとの一覧（同じ一覧なら、作り直さない）。</summary>
    public IReadOnlyList<ComikeCircle> Circles { get; }

    public ComikeSamePeople(IReadOnlyList<ComikeCircle> circles)
    {
        Circles = circles;
        foreach (var circle in circles)
            foreach (var key in KeysOf(circle))
                (byKey.TryGetValue(key, out var list) ? list : byKey[key] = []).Add(circle);
    }

    /// <summary>その人のほかの場所（日 → ホール → 場所の順）。</summary>
    public IReadOnlyList<ComikeCircle> OthersOf(ComikeCircle circle) =>
        [.. KeysOf(circle).Select(k => byKey.GetValueOrDefault(k)).OfType<List<ComikeCircle>>().Where(l => l.Count <= Most).SelectMany(l => l)
            .Where(c => c.Id != circle.Id).DistinctBy(c => c.Id).Order(ComikeCircleOrder.Instance)];

    static IEnumerable<string> KeysOf(ComikeCircle circle)
    {
        if (ComikeCompanies.IsCompany(circle))
            return [];
        var keys = ComikeCreators.Accounts(circle).Where(a => a.Source != Sources.Web).Select(a => $"{a.Source}:{a.AccountId}").ToList();
        var (name, author) = (ComikeCreators.Key(circle.Name), ComikeCreators.Key(circle.Author));
        if (name.Length > 0 && author.Length > 0)
            keys.Add($"name:{name}|{author}");
        return keys.Distinct();
    }
}
