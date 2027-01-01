namespace MediaShelf.Collecting;

/// <summary>1 日分のうち、1 つのホールで回る分。</summary>
/// <param name="Second">2 周目（◎だけ先に全部のホールを回るとき）。</param>
public sealed record ComikeDayHall(ComikeHall Hall, IReadOnlyList<ComikeLeg> Legs, bool Second)
{
    /// <summary>そのホールで歩く長さの目安。</summary>
    public int Meters => Legs.Sum(l => l.Meters ?? 0);
}

/// <summary>
/// 1 日分の回る順（2027-01-01 ユーザー希望。docs/design/features/event-route.md の段 4）。ホールごとの回る順を、ホールの順につなぐ。
/// ホールの間の長さと時間は、データがないので出さない。
/// </summary>
public static class ComikeDayPlan
{
    /// <summary>ホールの順：自分で決めた順 → 始める所のあるホール → 同じ棟 → ほかの棟。</summary>
    /// <param name="saved"><see cref="ComikePlan.Halls"/> の中身。</param>
    public static IReadOnlyList<ComikeHall> HallsInOrder(IEnumerable<ComikeHall> halls, string? saved, Func<ComikeHall, bool> hasStart)
    {
        var (all, order) = (halls.ToList(), (saved ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList());
        var area = (all.Find(h => order.Count > 0 && h.Key == order[0]) ?? all.Find(h => hasStart(h)) ?? all.FirstOrDefault())?.Area;
        return [.. all.OrderBy(h => order.IndexOf(h.Key) is >= 0 and var at ? at : order.Count).ThenBy(h => hasStart(h) ? 0 : 1).ThenBy(h => h.Area == area ? 0 : 1)];
    }

    /// <summary>ホールを 1 つ前か後ろへ動かしたときの、<see cref="ComikePlan.Halls"/> の中身（動かせなければ null）。</summary>
    public static string? Moved(IReadOnlyList<ComikeHall> order, string hall, int by)
    {
        var keys = order.Select(h => h.Key).ToList();
        var at = keys.IndexOf(hall);
        if (at < 0 || at + by < 0 || at + by >= keys.Count)
            return null;
        (keys[at], keys[at + by]) = (keys[at + by], keys[at]);
        return string.Join(' ', keys);
    }

    /// <summary>ホールごとの回る順をつなぐ。</summary>
    /// <param name="twice">1 周目に ◎、2 周目は逆の順でほか。</param>
    public static IReadOnlyList<ComikeDayHall> Join(IReadOnlyList<(ComikeHall Hall, IReadOnlyList<ComikeLeg> Legs)> halls, Func<long, bool> isMust, bool twice)
    {
        if (!twice)
            return [.. halls.Where(h => h.Legs.Count > 0).Select(h => new ComikeDayHall(h.Hall, h.Legs, false))];
        return [.. halls.Select(h => new ComikeDayHall(h.Hall, [.. h.Legs.Where(l => isMust(l.Id))], false))
            .Concat(halls.Reverse().Select(h => new ComikeDayHall(h.Hall, [.. h.Legs.Where(l => !isMust(l.Id))], true))).Where(h => h.Legs.Count > 0)];
    }

    /// <summary>ホールを移る回数。</summary>
    public static int Changes(IReadOnlyList<ComikeDayHall> day) => day.Zip(day.Skip(1)).Count(p => p.First.Hall.Key != p.Second.Hall.Key);
}
