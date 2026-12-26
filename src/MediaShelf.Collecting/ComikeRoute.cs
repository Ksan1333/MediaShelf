namespace MediaShelf.Collecting;

/// <summary>回る所 1 つ。</summary>
public sealed record ComikeStop(long Id, MapRect Rect, bool Must);

/// <summary>並べた所 1 つ。</summary>
/// <param name="Path">前の所からの線の曲がり角（先頭で、今いる所もなければ空）。</param>
/// <param name="Meters">前の所からの長さの目安。</param>
public sealed record ComikeLeg(long Id, IReadOnlyList<MapPoint> Path, int? Meters);

/// <summary>
/// 即売会の「回る順」（2026-12-27 ユーザー希望。とれはんっ！のルート案内を参考に）。1 つのホールの中で、まだ回っていない所を近い順に並べ、
/// 通路を通る線を出す。Go の web/js/comike-route.js と同じ決まり（直すときは両方）。混雑・通行止めは分からないので、目安。
/// 図を升目に分け、机と壁をふさぐ。机の列の短い切れ目（サークルの人の出入り口）もふさぐ。列と列の間は通路なので、狭くてもふさがない。
/// </summary>
public static class ComikeRoute
{
    /// <summary>升目の大きさと、ふさぐ切れ目（どちらも机の奥行きの何倍か）。</summary>
    const double CellRatio = 0.5, GapRatio = 1.6;
    const int Margin = 6;
    static readonly (int X, int Y)[] Directions = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    /// <summary>歩ける所の升目。</summary>
    sealed record Way(double Cell, double X0, double Y0, int W, int H, bool[] Blocked);

    /// <param name="from">今いる所（最後に回った所）の机。なければ null。</param>
    /// <param name="first">次に行くと決めた所（なければ、近い所から）。</param>
    /// <param name="mustFirst">本命を先に全部回る。</param>
    public static IReadOnlyList<ComikeLeg> Of(ComikeMap map, int day, IReadOnlyList<ComikeStop> stops, MapRect? from = null, long? first = null, bool mustFirst = true)
    {
        var desks = map.Desks.Where(d => d.IsOn(day)).ToList();
        if (stops.Count == 0 || desks.Count == 0)
            return [];
        var way = Walkway(map, desks);
        var nodes = stops.Select(s => FrontOf(way, s.Rect)).ToList();
        if (from is { } here)
            nodes.Add(FrontOf(way, here));
        if (nodes.Contains(-1))
            return [];
        var steps = nodes.Select(n => StepsFrom(way, n)).ToList();
        var away = way.W * way.H;
        var far = steps.Select(s => nodes.Select(n => s[n] < 0 ? away : s[n]).ToArray()).ToArray();
        var chosen = stops.ToList().FindIndex(s => s.Id == first);
        var start = chosen >= 0 ? chosen : from is not null ? stops.Count : -1;
        var every = Enumerable.Range(0, stops.Count).Where(i => i != start).ToList();
        var musts = mustFirst ? every.Where(i => stops[i].Must).ToList() : [];
        var others = every.Except(musts).ToList();
        var order = musts.Count > 0 ? BestOrder(far, musts, start) : [];
        if (others.Count > 0 || order.Count == 0)
            order = order.Count > 0 ? [.. order[..^1], .. BestOrder(far, others, order[^1])] : BestOrder(far, others, start);
        if (chosen >= 0 && from is not null)
            order.Insert(0, stops.Count);
        var scale = way.Cell * 1.8 / Math.Max(desks[0].Rect.Width, desks[0].Rect.Height); // 机の長いほうが 1.8 m
        var legs = new List<ComikeLeg>();
        for (var i = 0; i < order.Count; i++)
        {
            if (order[i] >= stops.Count)
                continue;
            var n = i == 0 ? -1 : steps[order[i - 1]][nodes[order[i]]];
            legs.Add(new(stops[order[i]].Id, n < 0 ? [] : PathBack(way, steps[order[i - 1]], nodes[order[i]]), n < 0 ? null : (int)Math.Floor(n * scale + 0.5)));
        }
        return legs;
    }

    static Way Walkway(ComikeMap map, List<ComikeDesk> placed)
    {
        var cell = map.DeskSize * CellRatio;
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
        var most = (int)Math.Floor(GapRatio / CellRatio);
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

    /// <summary>steps の元から goal まで、なるべくまっすぐ進む道の曲がり角（図の座標）。</summary>
    static List<MapPoint> PathBack(Way way, int[] steps, int goal)
    {
        MapPoint Point(int cell) => new(way.X0 + (cell % way.W + 0.5) * way.Cell, way.Y0 + (cell / way.W + 0.5) * way.Cell);
        var points = new List<MapPoint> { Point(goal) };
        var (c, dir) = (goal, -1);
        while (steps[c] > 0)
        {
            bool Ok(int k)
            {
                var (i, n) = (c % way.W + Directions[k].X, c + Directions[k].X + Directions[k].Y * way.W);
                return i >= 0 && i < way.W && n >= 0 && n < steps.Length && steps[n] == steps[c] - 1;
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

    /// <summary>並べ方：far[a][b] は長さ（どちら向きも同じ）、from は先頭に置く番号（-1 なら、全体が短くなる所から）。from も入れて返す。</summary>
    internal static List<int> BestOrder(int[][] far, List<int> items, int from = -1)
    {
        if (from >= 0)
            return Shorten(far, Nearest(far, items, from));
        // はじめの所を全部試し、短かった 4 つだけを直して比べる
        List<int> best = [];
        var least = int.MaxValue;
        foreach (var tried in items.Select(s => Nearest(far, items.Where(x => x != s), s)).OrderBy(o => LengthOf(far, o)).Take(4).ToList())
        {
            var order = Shorten(far, tried);
            if (LengthOf(far, order) is var length && length < least)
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
    static List<int> Shorten(int[][] far, List<int> order)
    {
        var n = order.Count;
        int Gap(int a, int b) => b < n ? far[order[a]][order[b]] : 0;
        var better = true;
        for (var round = 0; better && round < 50; round++)
        {
            better = false;
            for (var a = 1; a < n - 1; a++)
                for (var b = a + 1; b < n; b++)
                {
                    var (cut, join) = (Gap(a - 1, a) + Gap(b, b + 1), far[order[a - 1]][order[b]] + (b + 1 < n ? far[order[a]][order[b + 1]] : 0));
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
                    var cut = Gap(a - 1, a) + Gap(a, a + 1) + Gap(p, q);
                    var join = (a + 1 < n ? far[order[a - 1]][order[a + 1]] : 0) + far[order[p]][x] + (q < n ? far[x][order[q]] : 0);
                    if (p == a || q == a || join >= cut)
                        continue;
                    order.RemoveAt(a);
                    order.Insert(b, x);
                    better = true;
                }
        }
        return order;
    }

    static int LengthOf(int[][] far, List<int> order)
    {
        var length = 0;
        for (var k = 1; k < order.Count; k++)
            length += far[order[k - 1]][order[k]];
        return length;
    }
}
