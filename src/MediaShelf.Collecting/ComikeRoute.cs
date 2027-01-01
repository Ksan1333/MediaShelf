namespace MediaShelf.Collecting;

/// <summary>回る所 1 つ。</summary>
/// <param name="Rank">行きたさ（◎ 3・○ 2・ほか 1）。</param>
public sealed record ComikeStop(long Id, MapRect Rect, int Rank);

/// <summary>並べた所 1 つ。</summary>
/// <param name="Path">前の所からの線の曲がり角（先頭で、今いる所もなければ空）。</param>
/// <param name="Meters">前の所からの長さの目安。</param>
public sealed record ComikeLeg(long Id, IReadOnlyList<MapPoint> Path, int? Meters);

/// <summary>並べ方。</summary>
public enum ComikeRouteOrder
{
    /// <summary>近い順。</summary>
    Near,
    /// <summary>◎を先に全部回る。</summary>
    MustFirst,
    /// <summary>◎→○→△。</summary>
    ByMark,
}

/// <summary>回る順の決め方。何も決めなければ、◎を先に、近い順。</summary>
public sealed record ComikeRouteOptions
{
    /// <summary>今いる所（最後に回った所の机か、始める所）。なければ、全体が短くなる所から。</summary>
    public MapRect? From { get; init; }

    /// <summary>終わる所。</summary>
    public MapRect? Goal { get; init; }

    /// <summary>次に行くと決めた所（なければ、近い所から）。</summary>
    public long? First { get; init; }

    public ComikeRouteOrder Order { get; init; } = ComikeRouteOrder.MustFirst;

    /// <summary>なるべく広い通路を通る（長さは、本当に歩く長さ）。</summary>
    public bool Wide { get; init; }

    /// <summary>自分で直した順。あとで足した所は、いちばん遠回りにならない間に入れる。</summary>
    public IReadOnlyList<long> Manual { get; init; } = [];
}

/// <summary>回る順。</summary>
/// <param name="Goal">最後の所から、終わる所への線（決めていなければ null）。</param>
/// <param name="Meters">全部の長さ。</param>
/// <param name="MustMeters">◎が終わるまでの長さ。</param>
public sealed record ComikeRouted(IReadOnlyList<ComikeLeg> Legs, ComikeLeg? Goal, int Meters, int MustMeters)
{
    public static ComikeRouted None { get; } = new([], null, 0, 0);
}

/// <summary>
/// 即売会の「回る順」（2026-12-27 ユーザー希望。とれはんっ！のルート案内を参考に。2027-01-01 に、始める所・終わる所・並べ方・広い通路・自分で直した順を足した）。
/// 1 つのホールの中で、まだ回っていない所を並べ、通路を通る線を出す。Go の web/js/comike-route.js と同じ決まり（直すときは両方）。混雑・通行止めは分からないので、目安。
/// 図を升目に分け、机と壁をふさぐ。机の列の短い切れ目（サークルの人の出入り口）もふさぐ。列と列の間は通路なので、狭くてもふさがない。
/// </summary>
public static class ComikeRoute
{
    /// <summary>升目の大きさと、ふさぐ切れ目（どちらも机の奥行きの何倍か）。</summary>
    const double CellRatio = 0.5, GapRatio = 1.6;

    /// <summary>公式の地図から作った図（1 m の長さが分かる）では、メートルで決める。「広い通路」は、幅 4 m から。</summary>
    const double CellMeters = 0.45, GapMeters = 1, WideMeters = 4;

    /// <summary>狭い所は、2 倍の長さとみなす。</summary>
    const int Narrow = 2;
    const int Margin = 6;
    static readonly (int X, int Y)[] Directions = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    /// <summary>歩ける所の升目。</summary>
    sealed record Way(double Cell, double X0, double Y0, int W, int H, bool[] Blocked);

    public static ComikeRouted Plan(ComikeMap map, int day, IReadOnlyList<ComikeStop> stops, ComikeRouteOptions options)
    {
        var desks = map.Desks.Where(d => d.IsOn(day)).ToList();
        if (stops.Count == 0 || desks.Count == 0)
            return ComikeRouted.None;
        var way = Walkway(map, desks);
        var scale = way.Cell * (map.Meter is { } meter ? 1 / meter : 1.8 / Math.Max(desks[0].Rect.Width, desks[0].Rect.Height)); // 分からない図では、机の長いほうが 1.8 m
        var weight = options.Wide ? Weights(way, WideMeters / scale) : null;
        var nodes = stops.Select(s => FrontOf(way, s.Rect)).ToList();
        int Add(MapRect? at)
        {
            if (at is { } rect) nodes.Add(FrontOf(way, rect));
            return at is null ? -1 : nodes.Count - 1;
        }
        var (from, goal) = (Add(options.From), Add(options.Goal));
        if (nodes.Contains(-1))
            return ComikeRouted.None;
        var steps = nodes.Select(n => weight is null ? StepsFrom(way, n) : WeighedFrom(way, weight, n)).ToList();
        var away = way.W * way.H * Narrow;
        var far = steps.Select(s => nodes.Select(n => s[n] < 0 ? away : s[n]).ToArray()).ToArray();
        for (var a = 0; a < far.Length; a++)
            for (var b = a + 1; b < far.Length; b++)
                far[a][b] = far[b][a] = Math.Min(far[a][b], far[b][a]); // 重さを付けると、行きと帰りで少し違う

        var chosen = options.Manual.Count > 0 ? -1 : stops.ToList().FindIndex(s => s.Id == options.First);
        var start = chosen >= 0 ? chosen : from;
        var every = Enumerable.Range(0, stops.Count).ToList();
        List<int> line = start >= 0 ? [start] : [];
        if (options.Manual.Count > 0)
            line = ByHand(far, every, options.Manual, stops, from, goal);
        else
        {
            var rest = every.Where(i => i != start).ToList();
            var groups = (options.Order switch { ComikeRouteOrder.Near => rest.GroupBy(_ => 0), ComikeRouteOrder.ByMark => rest.GroupBy(i => 3 - stops[i].Rank), _ => rest.GroupBy(i => stops[i].Rank == 3 ? 0 : 1) })
                .OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
            for (var k = 0; k < groups.Count; k++)
                line = [.. line.SkipLast(1), .. BestOrder(far, groups[k], line.Count > 0 ? line[^1] : -1, k == groups.Count - 1 ? goal : -1)];
            if (chosen >= 0 && from >= 0)
                line.Insert(0, from);
        }

        (IReadOnlyList<MapPoint> Path, int? Meters) Leg(int before, int to)
        {
            if (before < 0 || steps[before][nodes[to]] < 0)
                return ([], null);
            var path = PathBack(way, steps[before], nodes[to], weight);
            var n = weight is null ? steps[before][nodes[to]] : (int)Math.Floor(path.Zip(path.Skip(1), (p, q) => Math.Abs(p.X - q.X) + Math.Abs(p.Y - q.Y)).Sum() / way.Cell + 0.5);
            return (path, (int)Math.Floor(n * scale + 0.5));
        }
        var legs = new List<ComikeLeg>();
        for (var i = 0; i < line.Count; i++)
            if (line[i] != from && Leg(i == 0 ? -1 : line[i - 1], line[i]) is var (path, meters))
                legs.Add(new(stops[line[i]].Id, path, meters));
        var last = goal >= 0 && Leg(line[^1], goal) is var (way2, long2) ? new ComikeLeg(0, way2, long2) : null;
        var rank = stops.ToDictionary(s => s.Id, s => s.Rank);
        var musts = legs.FindLastIndex(l => rank[l.Id] == 3);
        return new(legs, last, legs.Sum(l => l.Meters ?? 0) + (last?.Meters ?? 0), legs.Take(musts + 1).Sum(l => l.Meters ?? 0));
    }

    static Way Walkway(ComikeMap map, List<ComikeDesk> placed)
    {
        var cell = map.Meter is { } meter ? meter * CellMeters : map.DeskSize * CellRatio;
        var (x0, y0) = (map.View.X - Margin * cell, map.View.Y - Margin * cell);
        var (w, h) = ((int)Math.Ceiling(map.View.Width / cell) + Margin * 2, (int)Math.Ceiling(map.View.Height / cell) + Margin * 2);
        var desks = new byte[w * h];
        int At(double v, double origin, int most) => Math.Clamp((int)Math.Floor((v - origin) / cell), 0, most - 1);
        foreach (var d in placed)
        {
            var r = d.Rect;
            var (right, bottom) = (At(r.X + r.Width - cell * 0.01, x0, w), At(r.Y + r.Height - cell * 0.01, y0, h));
            for (var j = At(r.Y, y0, h); j <= bottom; j++)
                for (var i = At(r.X, x0, w); i <= right; i++)
                    desks[j * w + i] = (byte)(d.Stacked ? 1 : 2); // 1 は列が上下、2 は左右
        }
        var blocked = desks.Select(d => d != 0).ToArray();
        var most = (int)Math.Floor(map.Meter is null ? GapRatio / CellRatio : GapMeters / CellMeters);
        void Close(int from, int step, int count, byte kind)
        {
            var last = -1;
            for (var k = 0; k < count; k++)
            {
                var here = desks[from + k * step];
                if (here != kind)
                {
                    if (here != 0) last = -1;
                    continue;
                }
                if (last >= 0 && k - last - 1 <= most)
                    for (var g = last + 1; g < k; g++) blocked[from + g * step] = true;
                last = k;
            }
        }
        for (var j = 0; j < h; j++) Close(j * w, 1, w, 2);
        for (var i = 0; i < w; i++) Close(i, w, h, 1);
        // 壁・柱（輪の中と、輪の線の上）
        foreach (var rings in map.Buildings.Concat(map.Structures))
            for (var j = 0; j < h; j++)
            {
                var y = y0 + (j + 0.5) * cell;
                var cuts = new List<double>();
                foreach (var ring in rings)
                    for (var k = 0; k < ring.Count; k++)
                    {
                        var (a, b) = (ring[k], ring[(k + 1) % ring.Count]);
                        if (a.Y <= y != b.Y <= y)
                            cuts.Add(a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                    }
                cuts.Sort();
                for (var k = 0; k + 1 < cuts.Count; k += 2)
                    for (var i = At(cuts[k], x0, w); i <= At(cuts[k + 1], x0, w); i++) blocked[j * w + i] = true;
            }
        return new(cell, x0, y0, w, h, blocked);
    }

    /// <summary>机の前（いちばん近い、歩ける升）。</summary>
    static int FrontOf(Way way, MapRect rect)
    {
        var (cx, cy) = ((rect.Center.X - way.X0) / way.Cell - 0.5, (rect.Center.Y - way.Y0) / way.Cell - 0.5);
        var (ci, cj) = ((int)Math.Floor(cx + 0.5), (int)Math.Floor(cy + 0.5));
        var (best, far) = (-1, double.PositiveInfinity);
        for (var r = 0; r <= Math.Max(way.W, way.H) && r - 1 <= far; r++)
            for (var j = cj - r; j <= cj + r; j++)
                for (var i = ci - r; i <= ci + r; i++)
                {
                    if (Math.Max(Math.Abs(i - ci), Math.Abs(j - cj)) != r || i < 0 || j < 0 || i >= way.W || j >= way.H || way.Blocked[j * way.W + i])
                        continue;
                    var d = Math.Sqrt((i - cx) * (i - cx) + (j - cy) * (j - cy));
                    if (d < far - 1e-9)
                        (far, best) = (d, j * way.W + i);
                }
        return best;
    }

    /// <summary>1 つの升から全部の升への歩数（行けない所は -1）。</summary>
    static int[] StepsFrom(Way way, int start)
    {
        var steps = new int[way.W * way.H];
        Array.Fill(steps, -1);
        var queue = new int[steps.Length];
        var (head, tail) = (0, 0);
        steps[start] = 0;
        queue[tail++] = start;
        while (head < tail)
        {
            var c = queue[head++];
            var (i, j) = (c % way.W, c / way.W);
            foreach (var (dx, dy) in Directions)
            {
                var (ni, nj) = (i + dx, j + dy);
                var n = nj * way.W + ni;
                if (ni < 0 || nj < 0 || ni >= way.W || nj >= way.H || way.Blocked[n] || steps[n] >= 0)
                    continue;
                steps[n] = steps[c] + 1;
                queue[tail++] = n;
            }
        }
        return steps;
    }

    /// <summary>升ごとの重さ：広い通路は 1、狭い所は 2（幅は、その升から横に続く長さと縦に続く長さの、短いほう）。</summary>
    static int[] Weights(Way way, double wide)
    {
        var (across, down) = (new int[way.Blocked.Length], new int[way.Blocked.Length]);
        void Runs(int from, int step, int count, int[] lengths)
        {
            for (var k = 0; k < count;)
            {
                if (way.Blocked[from + k * step]) { k++; continue; }
                var end = k;
                while (end < count && !way.Blocked[from + end * step]) end++;
                for (var i = k; i < end; i++) lengths[from + i * step] = end - k;
                k = end;
            }
        }
        for (var j = 0; j < way.H; j++) Runs(j * way.W, 1, way.W, across);
        for (var i = 0; i < way.W; i++) Runs(i, way.W, way.H, down);
        return [.. across.Select((a, c) => Math.Min(a, down[c]) >= wide ? 1 : Narrow)];
    }

    /// <summary>1 つの升から全部の升への、重さの合計（入る升の重さを足していく。行けない所は -1）。</summary>
    static int[] WeighedFrom(Way way, int[] weight, int start)
    {
        var (far, done) = (new int[way.Blocked.Length], new bool[way.Blocked.Length]);
        Array.Fill(far, -1);
        var rings = Enumerable.Range(0, Narrow + 1).Select(_ => new List<int>()).ToArray();
        far[start] = 0;
        rings[0].Add(start);
        for (var (d, empty) = (0, 0); empty <= Narrow; d++)
        {
            var ring = rings[d % rings.Length];
            empty = ring.Count > 0 ? 0 : empty + 1;
            rings[d % rings.Length] = [];
            foreach (var c in ring)
            {
                if (done[c] || far[c] != d) continue;
                done[c] = true;
                var (i, j) = (c % way.W, c / way.W);
                foreach (var (dx, dy) in Directions)
                {
                    var (ni, nj) = (i + dx, j + dy);
                    var n = nj * way.W + ni;
                    if (ni < 0 || nj < 0 || ni >= way.W || nj >= way.H || way.Blocked[n] || done[n]) continue;
                    var sum = d + weight[n];
                    if (far[n] >= 0 && sum >= far[n]) continue;
                    far[n] = sum;
                    rings[sum % rings.Length].Add(n);
                }
            }
        }
        return far;
    }

    /// <summary>steps の元から goal まで、なるべくまっすぐ進む道の曲がり角（図の座標）。<paramref name="weight"/> は、重さを付けて測ったとき。</summary>
    static List<MapPoint> PathBack(Way way, int[] steps, int goal, int[]? weight)
    {
        MapPoint Point(int cell) => new(way.X0 + (cell % way.W + 0.5) * way.Cell, way.Y0 + (cell / way.W + 0.5) * way.Cell);
        var points = new List<MapPoint> { Point(goal) };
        var (c, dir) = (goal, -1);
        while (steps[c] > 0)
        {
            bool Ok(int k)
            {
                var (i, n) = (c % way.W + Directions[k].X, c + Directions[k].X + Directions[k].Y * way.W);
                return i >= 0 && i < way.W && n >= 0 && n < steps.Length && steps[n] == steps[c] - (weight?[c] ?? 1) && !way.Blocked[n];
            }
            var next = dir >= 0 && Ok(dir) ? dir : Enumerable.Range(0, 4).First(Ok);
            if (next != dir && dir >= 0)
                points.Add(Point(c));
            dir = next;
            c += Directions[dir].X + Directions[dir].Y * way.W;
        }
        points.Add(Point(c));
        points.Reverse();
        return points;
    }

    /// <summary>自分で直した順：覚えている順に並べ、あとで足した所は、いちばん遠回りにならない間に入れる。</summary>
    static List<int> ByHand(int[][] far, List<int> every, IReadOnlyList<long> ids, IReadOnlyList<ComikeStop> stops, int start, int end)
    {
        var known = ids.Select(id => every.FindIndex(i => stops[i].Id == id)).Where(i => i >= 0).Distinct().ToList();
        List<int> order = start >= 0 ? [start, .. known] : [.. known];
        foreach (var x in every.Except(known))
        {
            var (best, least) = (-1, int.MaxValue);
            for (var k = start >= 0 ? 1 : 0; k <= order.Count; k++)
            {
                var (p, q) = (k > 0 ? order[k - 1] : -1, k < order.Count ? order[k] : end);
                var more = (p < 0 ? 0 : far[p][x]) + (q < 0 ? 0 : far[x][q]) - (p < 0 || q < 0 ? 0 : far[p][q]);
                if (more < least) (least, best) = (more, k);
            }
            order.Insert(best, x);
        }
        return order;
    }

    /// <summary>
    /// 並べ方：far[a][b] は長さ（どちら向きも同じ）、from は先頭に置く番号（-1 なら、全体が短くなる所から）、end は最後に行く所（-1 なら、決めない）。from も入れて返す。
    /// </summary>
    internal static List<int> BestOrder(int[][] far, List<int> items, int from = -1, int end = -1)
    {
        if (from >= 0)
            return Shorten(far, Nearest(far, items, from), end);
        // はじめの所を全部試し、短かった 4 つだけを直して比べる
        List<int> best = [];
        var least = int.MaxValue;
        foreach (var tried in items.Select(s => Nearest(far, items.Where(x => x != s), s)).OrderBy(o => LengthOf(far, o, end)).Take(4).ToList())
        {
            var order = Shorten(far, tried, end);
            if (LengthOf(far, order, end) is var length && length < least)
                (least, best) = (length, order);
        }
        return best;
    }

    /// <summary>いちばん近い所へ進んでいく。</summary>
    static List<int> Nearest(int[][] far, IEnumerable<int> items, int from)
    {
        var (order, rest) = (new List<int> { from }, items.ToList());
        while (rest.Count > 0)
        {
            var row = far[order[^1]];
            var k = 0;
            for (var n = 1; n < rest.Count; n++)
                if (row[rest[n]] < row[rest[k]]) k = n;
            order.Add(rest[k]);
            rest.RemoveAt(k);
        }
        return order;
    }

    /// <summary>先頭はそのままで、間をひっくり返すか 1 つを移して、短くなるあいだ直す。</summary>
    static List<int> Shorten(int[][] far, List<int> order, int end)
    {
        var n = order.Count;
        int To(int x, int b) => b < n ? far[x][order[b]] : end >= 0 ? far[x][end] : 0;
        int Gap(int a, int b) => To(order[a], b);
        var better = true;
        for (var round = 0; better && round < 50; round++)
        {
            better = false;
            for (var a = 1; a < n - (end >= 0 ? 0 : 1); a++)
                for (var b = a + 1; b < n; b++)
                {
                    var (cut, join) = (Gap(a - 1, a) + Gap(b, b + 1), far[order[a - 1]][order[b]] + To(order[a], b + 1));
                    if (join >= cut)
                        continue;
                    order.Reverse(a, b - a + 1);
                    better = true;
                }
            for (var a = 1; a < n; a++)
                for (var b = 1; b < n; b++)
                {
                    if (a == b)
                        continue;
                    var x = order[a];
                    var (p, q) = b > a ? (b, b + 1) : (b - 1, b); // x を p と q の間へ
                    if (p == a || q == a)
                        continue;
                    var cut = Gap(a - 1, a) + Gap(a, a + 1) + Gap(p, q);
                    var join = To(order[a - 1], a + 1) + far[order[p]][x] + To(x, q);
                    if (join >= cut)
                        continue;
                    order.RemoveAt(a);
                    order.Insert(b, x);
                    better = true;
                }
        }
        return order;
    }

    static int LengthOf(int[][] far, List<int> order, int end)
    {
        var length = end >= 0 && order.Count > 0 ? far[order[^1]][end] : 0;
        for (var k = 1; k < order.Count; k++)
            length += far[order[k - 1]][order[k]];
        return length;
    }
}
