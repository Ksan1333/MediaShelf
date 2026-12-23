namespace MediaShelf.Collecting;

/// <summary>ジャンルか原作の 1 つ分。</summary>
/// <param name="Count">サークルの数。</param>
/// <param name="PerDay">日ごとの数（1 日目から）。</param>
/// <param name="Halls">サークルのいるホール（多い順）。</param>
/// <param name="Favorites">そのうち、お気に入りの数。</param>
public sealed record ComikeGenre(string Name, int Count, IReadOnlyList<int> PerDay, IReadOnlyList<string> Halls, int Favorites)
{
    /// <summary>サークルがいちばん多い日（1 から）。</summary>
    public int MainDay => PerDay.Count == 0 ? 1 : PerDay.ToList().IndexOf(PerDay.Max()) + 1;
}

/// <summary>サークルの一覧を、ジャンルと原作で数える（2026-12-23 ユーザー希望「コミケをジャンルで一覧表示」）。多い順。</summary>
public static class ComikeGenres
{
    public static IReadOnlyList<ComikeGenre> ByGenre(IEnumerable<ComikeCircle> circles, int days, IReadOnlySet<long> favorites) =>
        Count(circles.Select(c => (c.Genre, c)), days, favorites);

    /// <summary>原作（作品名）。1 つのサークルに原作がいくつもあれば、それぞれに数える。</summary>
    public static IReadOnlyList<ComikeGenre> ByOriginal(IEnumerable<ComikeCircle> circles, int days, IReadOnlySet<long> favorites) =>
        Count(circles.SelectMany(c => c.Originals.Distinct().Select(o => (o, c))), days, favorites);

    private static IReadOnlyList<ComikeGenre> Count(IEnumerable<(string Name, ComikeCircle Circle)> pairs, int days, IReadOnlySet<long> favorites) =>
        [.. pairs.Where(p => p.Name.Length > 0).GroupBy(p => p.Name, p => p.Circle).Select(g =>
        {
            var perDay = new int[Math.Max(1, days)];
            foreach (var circle in g)
                if (circle.Day >= 1 && circle.Day <= perDay.Length)
                    perDay[circle.Day - 1]++;
            return new ComikeGenre(g.Key, g.Count(), perDay, [.. g.CountBy(c => c.Hall).OrderByDescending(h => h.Value).Select(h => h.Key)], g.Count(c => favorites.Contains(c.Id)));
        }).OrderByDescending(g => g.Count).ThenBy(g => g.Name, StringComparer.Ordinal)];
}
