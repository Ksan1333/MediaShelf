namespace MediaShelf.Collecting;

/// <summary>見つけた品が、手元の本とどのくらい同じか。</summary>
/// <param name="IsSame">題名が同じ（空白と記号の違いだけ）。</param>
/// <param name="HasSamePerson">サークルか作者が同じ。</param>
/// <param name="Score">題名の似かた（1 は同じ）。</param>
public sealed record DlsiteBookMatch(DlsiteCandidate Work, bool IsSame, bool HasSamePerson, double Score);

/// <summary>本 1 冊を探した結果。Sure は入れてよい 1 つ、Others は選んでもらう候補。</summary>
public sealed record DlsiteBookChoice(DlsiteBookMatch? Sure, IReadOnlyList<DlsiteBookMatch> Others);

/// <summary>手元の本の年齢区分（探す売り場を決める）。</summary>
public enum BookAge
{
    Unknown,
    General,
    /// <summary>R15 と R18。</summary>
    Adult,
}

/// <summary>同人誌・CG 集（本）を DLsite で題名から探すときの、探す所と決め方（docs/design/features/doujin-info.md）。</summary>
public static class DlsiteBooks
{
    /// <summary>手元の名前からサークルも作者も分からないとき、題名だけで決めてよい、いちばん短い長さ（100 冊の試しを見て決めた。2027-01-01）。</summary>
    public const int LongTitle = 8;

    /// <summary>候補に出す、いちばん低い似かた。</summary>
    public const double Similar = 0.8;

    /// <summary>サークルか作者が同じときの、いちばん低い似かた。</summary>
    public const double SimilarBySamePerson = 0.6;

    private const int MostCandidates = 6;

    /// <summary>
    /// 題名で探す売り場。null なら、題名を送ってはいけない。成人向けの売り場（maniax）の検索には全年齢の品も入るので（2027-01-01 に確認）、
    /// 区分の分からない本は、見てよければ maniax の 1 回で済ませる。
    /// </summary>
    /// <param name="adult">成人向けの売り場も見てよいか。</param>
    public static string? FloorOf(BookAge age, bool adult) => age switch
    {
        BookAge.General => "home",
        BookAge.Adult => adult ? "maniax" : null,
        _ => adult ? "maniax" : "home",
    };

    /// <summary>漫画と CG 集を、題名で 1 回で探すページ（floor は <see cref="FloorOf"/>）。</summary>
    public static ShopPage SearchPage(string title, string floor) =>
        new(Shops.Dlsite, $"{Dlsite.Origin}/{floor}/fsr/=/language/jp/keyword/{Dlsite.SearchWords(DlsiteLookup.Words(title))}/work_type_category%5B0%5D/comic/work_type_category%5B1%5D/illust/", floor == "maniax");

    /// <summary>見つけた品を、似ている順に並べる。</summary>
    public static IReadOnlyList<DlsiteBookMatch> Rank(string title, IReadOnlyList<string> people, IEnumerable<DlsiteCandidate> found)
    {
        var (fold, names) = (NewReleases.FoldTitle(title), people.Select(CreatorSiteSearch.Key).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal));
        return [.. found.DistinctBy(f => f.Id)
            .Select(f => new DlsiteBookMatch(f, fold.Length > 0 && fold == NewReleases.FoldTitle(f.Title),
                (f.People ?? []).Append(f.Maker ?? "").Any(p => names.Contains(CreatorSiteSearch.Key(p))), DlsiteLookup.Score(title, f.Title)))
            .OrderByDescending(m => m.IsSame).ThenByDescending(m => m.HasSamePerson).ThenByDescending(m => m.Score)];
    }

    /// <summary>
    /// 1 つに決める：題名もサークル（か作者）も同じ品が 1 つ、または、手元の名前からサークルも作者も分からず、同じ題名の品が 1 つだけで、題名が短くないとき。
    /// </summary>
    public static DlsiteBookChoice Choose(string title, IReadOnlyList<string> people, IReadOnlyList<DlsiteBookMatch> ranked)
    {
        var same = ranked.Where(m => m.IsSame).ToList();
        if (same.Where(m => m.HasSamePerson).ToList() is [var known])
            return new(known, []);
        if (people.Count == 0 && same is [var only] && NewReleases.FoldTitle(title).Length >= LongTitle)
            return new(only, []);
        return new(null, [.. ranked.Where(m => m.IsSame || m.Score >= (m.HasSamePerson ? SimilarBySamePerson : Similar)).Take(MostCandidates)]);
    }
}
