namespace MediaShelf.Collecting;

public static partial class ComikeMapReader
{
    /// <summary>縦に続く机の列。</summary>
    sealed record Run(List<Desk> Desks, double Left, double Right, double Top, double Bottom);

    /// <summary>島の 1 行（左の列の机と、右の列の机）。</summary>
    sealed class Row(double y, double height)
    {
        public double Y { get; } = y;
        public double Height { get; } = height;
        public Desk?[] Sides { get; } = new Desk?[2];
        public double Top => Y - Height / 2;
        public double Bottom => Y + Height / 2;
    }

    /// <summary>縦に 1 本に並んだ島（<paramref name="Seam"/> は、左右の列の境の位置）。通路で切れたまとまりごとの行。</summary>
    sealed record IslandLine(double Seam, double Pitch, List<List<Row>> Groups);

    /// <summary>1 の机がある角。</summary>
    readonly record struct Corner(bool Bottom, bool Right);

    /// <summary>番号を振った机（<paramref name="Up"/> は、番号が上へ増える）。</summary>
    readonly record struct Numbered(Desk Desk, int Number, bool Up);

    /// <summary>ブロック 1 つ分の島。</summary>
    sealed class Island(IslandLine line, List<List<Row>> groups, List<Numbered> desks)
    {
        public IslandLine Line { get; } = line;
        public List<List<Row>> Groups { get; } = groups;
        public List<Numbered> Desks { get; } = desks;

        /// <summary>島のすき間と上下にある、ブロックの字らしい図形。</summary>
        public List<Sign> Signs { get; set; } = [];
        public char Name { get; set; }
        public double NameCost { get; set; } = 1;

        /// <summary>1 つのブロックがいくつかの島に分かれているとき、番号の続く前の島（C107 の東7「N」）。</summary>
        public Island? Before { get; set; }
    }

    static double Middle(IEnumerable<double> values) => values.Order().ToList() is var sorted ? sorted[sorted.Count / 2] : 0;

    /// <summary>まっすぐな机を、縦に続く列にまとめる（3 台以上）。</summary>
    static List<Run> RunsOf(IEnumerable<Desk> desks)
    {
        var sorted = desks.Where(d => d.Turn == 0).OrderBy(d => d.Y).ToList();
        var (next, taken) = (new Dictionary<Desk, Desk>(), new HashSet<Desk>());
        for (var i = 0; i < sorted.Count; i++)
        {
            var a = sorted[i];
            for (var k = i + 1; k < sorted.Count; k++)
            {
                var b = sorted[k];
                if (b.Y <= a.Y + 1 || Math.Abs(b.X - a.X) >= 1.6 || Math.Abs(b.Width - a.Width) >= 2 || b.Y - a.Y - (a.Height + b.Height) / 2 >= 3)
                    continue;
                if (taken.Add(b))
                    next[a] = b;
                break;
            }
        }
        var runs = new List<Run>();
        foreach (var start in sorted.Where(d => !taken.Contains(d)))
        {
            List<Desk> run = [start];
            while (next.TryGetValue(run[^1], out var more))
                run.Add(more);
            if (run.Count >= 3)
                runs.Add(new(run, Middle(run.Select(d => d.X - d.Width / 2)), Middle(run.Select(d => d.X + d.Width / 2)), run[0].Y - run[0].Height / 2, run[^1].Y + run[^1].Height / 2));
        }
        return runs;
    }

    /// <summary>左右に接した列を組にし、縦に並んだ組を 1 本の線にまとめ、通路で切れる所で分ける。</summary>
    static List<IslandLine> LinesOf(List<Run> runs)
    {
        var used = new HashSet<Run>();
        var pairs = new List<(double Seam, List<Desk> Left, List<Desk> Right)>();
        foreach (var a in runs.OrderByDescending(r => r.Desks.Count))
        {
            if (used.Contains(a))
                continue;
            double Shared(Run b) => Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
            var near = runs.Where(b => !used.Contains(b) && b != a && (Math.Abs(b.Left - a.Right) < 2.5 || Math.Abs(a.Left - b.Right) < 2.5) && Shared(b) > 0).ToList();
            if (near.Count == 0)
                continue;
            var right = near.MaxBy(b => near.Where(c => c.Left > a.Left == b.Left > a.Left).Sum(Shared))!.Left > a.Left;
            var beside = near.Where(b => b.Left > a.Left == right).ToList();
            used.Add(a);
            used.UnionWith(beside);
            var others = beside.SelectMany(b => b.Desks).ToList();
            pairs.Add(right ? (a.Right, a.Desks, others) : (a.Left, others, a.Desks));
        }
        var lines = new List<(double Seam, List<Desk> Left, List<Desk> Right)>();
        foreach (var pair in pairs.OrderBy(p => p.Seam))
            if (lines.FindIndex(l => Math.Abs(l.Seam - pair.Seam) < 3) is >= 0 and var at)
            {
                lines[at].Left.AddRange(pair.Left);
                lines[at].Right.AddRange(pair.Right);
            }
            else
                lines.Add((pair.Seam, [.. pair.Left], [.. pair.Right]));
        return [.. lines.Select(l => Group(l.Seam, l.Left, l.Right))];

        static IslandLine Group(double seam, List<Desk> left, List<Desk> right)
        {
            var rows = new List<Row>();
            foreach (var (desk, side) in left.Select(d => (d, 0)).Concat(right.Select(d => (d, 1))).OrderBy(d => d.d.Y))
            {
                if (rows.Count == 0 || Math.Abs(rows[^1].Y - desk.Y) >= desk.Height * 0.5 || rows[^1].Sides[side] is not null)
                    rows.Add(new(desk.Y, desk.Height));
                rows[^1].Sides[side] = desk;
            }
            var pitch = Middle(rows.Select(r => r.Height));
            var groups = new List<List<Row>>();
            for (var i = 0; i < rows.Count; i++)
                if (i > 0 && rows[i].Top - rows[i - 1].Bottom < pitch * 0.35)
                    groups[^1].Add(rows[i]);
                else
                    groups.Add([rows[i]]);
            return new(seam, pitch, groups);
        }
    }

    /// <summary>
    /// まとまりの並びをブロック 1 つとみなして番号を振る。1 のある角から列を進み、端で折り返して隣の列を戻る。
    /// <paramref name="missing"/> は、まとまりの前・間・後ろで欠けている行の数。
    /// </summary>
    static List<Numbered> Number(List<List<Row>> groups, int[] missing, Corner corner)
    {
        var (rows, n) = (new List<(Row Row, int At)>(), missing[0]);
        for (var i = 0; i < groups.Count; i++)
        {
            foreach (var row in groups[i])
                rows.Add((row, n++));
            n += missing[i + 1];
        }
        var (first, second) = corner.Right ? (1, 0) : (0, 1);
        var desks = new List<Numbered>();
        foreach (var (row, at) in rows)
        {
            var number = corner.Bottom ? n - at : at + 1;
            if (row.Sides[first] is { } near)
                desks.Add(new(near, number, corner.Bottom));
            if (row.Sides[second] is { } far)
                desks.Add(new(far, 2 * n + 1 - number, !corner.Bottom));
        }
        return desks;
    }

    /// <summary>縦に並んだまとまりを、いちばん点の高いブロックの分け方にする。</summary>
    static (double Score, List<(int From, int To, int[] Missing)> Parts) Split(IslandLine line, Func<List<List<Row>>, (double Score, int[] Missing)> score)
    {
        List<(double Score, List<(int, int, int[])> Parts)> best = [(0, [])];
        for (var to = 1; to <= line.Groups.Count; to++)
        {
            (double Score, List<(int, int, int[])> Parts)? top = null;
            for (var from = 0; from < to; from++)
            {
                var (value, missing) = score(line.Groups[from..to]);
                if (top is null || best[from].Score + value > top.Value.Score + 1e-9)
                    top = (best[from].Score + value, [.. best[from].Parts, (from, to, missing)]);
            }
            best.Add(top!.Value);
        }
        return best[^1];
    }

    /// <summary>
    /// ブロックの分け方と番号を決める。はじめは、角の字が「1」らしい細さかと、1 桁が 2 桁より細いかで見当を付け、
    /// 同じ番号が同じ形になるように直していく。返す割合は、番号と字の形が合った割合。
    /// </summary>
    static (List<Island> Islands, double Agree) NumberIslands(List<IslandLine> lines, List<Desk> desks)
    {
        if (lines.Count == 0)
            return ([], 0);
        SortKinds(desks);
        var corner = new[] { new Corner(true, true), new(true, false), new(false, true), new(false, false) }.MaxBy(c => lines.Sum(l => Split(l, FirstLook(c)).Score));
        var score = FirstLook(corner);
        List<Island> islands = [];
        var agree = 0.0;
        for (var round = 0; round < 5; round++)
        {
            islands = [.. lines.SelectMany(l => Split(l, score).Parts.Select(p => new Island(l, l.Groups[p.From..p.To], Number(l.Groups[p.From..p.To], p.Missing, corner))))];
            var all = islands.SelectMany(i => i.Desks).ToList();
            var usual = all.GroupBy(d => d.Desk.Kind).ToDictionary(g => g.Key, g => g.GroupBy(d => d.Number).MaxBy(n => n.Count())!.Key);
            agree = (double)all.Count(d => usual[d.Desk.Kind] == d.Number) / all.Count;
            var seen = all.GroupBy(d => d.Desk.Kind).ToDictionary(g => g.Key, g => g.Count());
            score = g => BestFit(g, corner, usual, seen);
        }
        foreach (var island in islands)
            if (island.Desks.Min(d => d.Number) is var first && first > Most + 1)
                island.Before = islands.Where(i => i != island && i.Desks.Max(d => d.Number) == first - 1).MinBy(i => Math.Abs(i.Line.Seam - island.Line.Seam));
        return (islands, agree);

        static Func<List<List<Row>>, (double, int[])> FirstLook(Corner corner) => groups =>
        {
            var none = new int[groups.Count + 1];
            var desks = Number(groups, none, corner);
            var one = desks.Find(d => d.Number == 1).Desk;
            var (single, twice) = (desks.Where(d => d.Number < 10).ToList(), desks.Where(d => d.Number >= 10).ToList());
            var wider = single.Count > 0 && twice.Count > 0 ? (twice.Average(d => d.Desk.Look.Aspect) - single.Average(d => d.Desk.Look.Aspect)) * 4 : -4;
            return ((one is null ? -1 : one.Look.Aspect < 0.55 ? 6 : -6) + wider, none);
        };
    }

    /// <summary>番号まるごとの形が似たものを、同じ組にする。</summary>
    static void SortKinds(List<Desk> desks)
    {
        var kinds = new List<MapPicture>();
        foreach (var desk in desks)
        {
            var (best, least) = (-1, 0.33);
            for (var i = 0; i < kinds.Count; i++)
                if (Math.Abs(kinds[i].Aspect - desk.Look.Aspect) <= 0.35 && kinds[i].Apart(desk.Look) is var apart && apart < least)
                    (best, least) = (i, apart);
            if (best < 0)
            {
                best = kinds.Count;
                kinds.Add(desk.Look);
            }
            desk.Kind = best;
        }
    }

    /// <summary>まとまりの前・間・後ろで、欠けているとみなす行の数の上限。</summary>
    const int Most = 4;

    /// <summary>いつもの番号にいちばん合う、欠けた行の入れ方を探す（ほとんど合っていれば、欠けはないとする）。</summary>
    /// <param name="seen">番号の形の組ごとの、図の中の数。</param>
    static (double Score, int[] Missing) BestFit(List<List<Row>> groups, Corner corner, Dictionary<int, int> usual, Dictionary<int, int> seen)
    {
        double Score(int[] missing) => Number(groups, missing, corner).Sum(d => usual[d.Desk.Kind] == d.Number ? 1 : -0.3) - 0.5 - 0.6 * missing.Sum();
        var missing = new int[groups.Count + 1];
        var best = Score(missing);
        if (best >= groups.Sum(g => g.Sum(r => r.Sides.Count(d => d is not null))) * 0.8)
            return (best, missing);
        for (var round = 0; round < 4; round++)
        {
            int[]? better = null;
            void Try(params ReadOnlySpan<(int At, int Count)> changes)
            {
                var tried = (int[])missing.Clone();
                foreach (var (at, count) in changes)
                    tried[at] = count;
                if (Score(tried) is var score && score > best + 1e-9)
                    (best, better) = (score, tried);
            }
            for (var i = 0; i < missing.Length; i++)
                for (var v = 0; v <= Most; v++)
                    if (v != missing[i])
                        Try((i, v));
            for (var i = 0; i < missing.Length; i++)
                for (var k = i + 1; k < missing.Length; k++)
                    for (var v = 1; v <= Most; v++)
                        for (var w = 1; w <= Most; w++)
                            Try((i, v), (k, w));
            if (better is null)
                break;
            missing = better;
        }
        return Continued(groups, corner, usual, seen, missing) ?? (best, missing);
    }

    /// <summary>
    /// ほかの島の番号の続きから始まる島か（C107 の東7「N」は、1〜12・13〜36・37〜60 の 3 つの島に分かれている）。
    /// ここにしかない形は、この島に振った番号がそのまま「いつもの番号」になっているので、ほかの島にもある番号と形だけで決める。
    /// </summary>
    static (double Score, int[] Missing)? Continued(List<List<Row>> groups, Corner corner, Dictionary<int, int> usual, Dictionary<int, int> seen, int[] missing)
    {
        const int Farthest = 60;
        var own = groups.SelectMany(g => g).SelectMany(r => r.Sides).OfType<Desk>().GroupBy(d => d.Kind).ToDictionary(g => g.Key, g => g.Count());
        bool IsElsewhere(int kind) => seen[kind] > own.GetValueOrDefault(kind);
        var numbers = usual.Where(k => IsElsewhere(k.Key)).Select(k => k.Value).ToHashSet();
        (int Same, int All) Fit(int[] tried) => Number(groups, tried, corner).Where(d => numbers.Contains(d.Number)).ToList() is var known
            ? (known.Count(d => IsElsewhere(d.Desk.Kind) && usual[d.Desk.Kind] == d.Number), known.Count) : default;
        var (same, all) = Fit(missing);
        if (same >= all * 0.8)
            return null;
        var best = Enumerable.Range(Most + 1, Farthest - Most).Select(rows =>
        {
            var tried = new int[groups.Count + 1];
            tried[corner.Bottom ? ^1 : 0] = rows;
            return (Fit: Fit(tried), Missing: tried);
        }).MaxBy(t => t.Fit.Same);
        return best.Fit.Same >= 8 && best.Fit.Same >= best.Fit.All * 0.8 ? (best.Fit.Same - 0.3 * (best.Fit.All - best.Fit.Same) - 3, best.Missing) : null;
    }
}
