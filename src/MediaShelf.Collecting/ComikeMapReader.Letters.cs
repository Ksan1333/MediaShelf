namespace MediaShelf.Collecting;

public static partial class ComikeMapReader
{
    /// <summary>
    /// ブロックの字が並ぶ順。1 枚の図の島は、どれかの続いた範囲になっている（公式の地図 24 枚で確かめた）。
    /// パ行・ぱ行は、「ハ」と区別するために使う回と使わない回がある。
    /// </summary>
    static readonly string[] Orders =
    [
        "ABCDEFGHIJKLMNOPQRSTUVWXYZアイウエオカキクケコサシスセソタチツテトナニヌネノハヒフヘホマミムメモヤユヨラリルレロワヲン",
        "ABCDEFGHIJKLMNOPQRSTUVWXYZアイウエオカキクケコサシスセソタチツテトナニヌネノハパヒピフプヘペホポマミムメモヤユヨラリルレロワヲン",
        "あいうえおかきくけこさしすせそたちつてとなにぬねのはひふへほまみむめもやゆよらりるれろわをん",
        "あいうえおかきくけこさしすせそたちつてとなにぬねのはぱひぴふぷへぺほぽまみむめもやゆよらりるれろわをん",
        "abcdefghijklmnopqrstuvwxyz",
    ];

    /// <summary>見本の要る字（<see cref="MapLetter"/>）。</summary>
    public static IReadOnlyList<char> Letters { get; } = [.. Orders.SelectMany(o => o).Distinct()];

    /// <summary>ブロックの字らしい図形のまとまり。</summary>
    sealed record Sign(List<PdfShape> Shapes, MapPicture Look);

    /// <summary>壁の横に書いてあるブロックの字。</summary>
    sealed record WallSign(char Name, Sign Sign);

    /// <summary>字体の見本と比べる。</summary>
    sealed class Alphabet(IEnumerable<MapLetter> letters)
    {
        readonly Dictionary<char, List<MapPicture>> looks = letters.Where(l => l.Rings.Any(r => r.Length > 2)).GroupBy(l => l.Text)
            .ToDictionary(g => g.Key, g => g.Select(l => MapPicture.Of([new PdfShape(l.Rings)], 24, 24)).ToList());

        public double Unlike(Sign sign, char letter) => looks.TryGetValue(letter, out var known)
            ? Math.Min(1, known.Min(k => sign.Look.Apart(k) + Math.Abs(Math.Log(sign.Look.Aspect / k.Aspect)) * 0.3)) : 1;
    }

    static bool IsInk(PdfShape s, double largest) => s.Dark && !s.Stroked && s.Width <= largest && s.Height <= largest
        && (s.Curved || s.Points > 6 || s.Area < 0.8 * s.Width * s.Height);

    /// <summary>島のすき間と、上下の 2 行ぶんにある、ブロックの字らしい図形を探す。</summary>
    static void FindSigns(IReadOnlyList<PdfShape> shapes, HashSet<PdfShape> numbers, List<Island> islands)
    {
        var ink = shapes.Where(s => !numbers.Contains(s) && s.Width >= 0.5 && s.Height >= 0.5 && IsInk(s, 20)).ToList();
        foreach (var island in islands)
        {
            var (wide, pitch) = (Middle(island.Desks.Select(d => d.Desk.Width)), island.Line.Pitch);
            var zones = new List<(double From, double To)> { (island.Groups[0][0].Top - pitch * 2.4, island.Groups[0][0].Top) };
            for (var i = 1; i < island.Groups.Count; i++)
                zones.Add((island.Groups[i - 1][^1].Bottom, island.Groups[i][0].Top));
            zones.Add((island.Groups[^1][^1].Bottom, island.Groups[^1][^1].Bottom + pitch * 2.4));
            island.Signs = [.. zones.Select(z => ink.Where(s => Math.Abs(s.CenterX - island.Line.Seam) < wide * 0.85 && s.CenterY > z.From && s.CenterY < z.To).ToList())
                .Where(found => found.Count > 0).Select(found => new Sign(found, MapPicture.Of(found, 24, 24)))
                .Where(s => s.Look.Box.Height > pitch * 0.45 && s.Look.Box.Height < pitch * 1.8 && s.Look.Box.Width < pitch * 1.9)];
        }
    }

    /// <summary>島に使わなかった、同じくらいの大きさの字（壁のブロックの字が入っている）。</summary>
    static List<Sign> FindLooseSigns(IReadOnlyList<PdfShape> shapes, HashSet<PdfShape> numbers, List<Island> islands)
    {
        var heights = islands.Where(i => i.Signs.Count > 0).Select(i => i.Signs[0].Look.Box.Height).ToList();
        if (heights.Count == 0)
            return [];
        var height = Middle(heights);
        var used = islands.SelectMany(i => i.Signs).SelectMany(s => s.Shapes).ToHashSet();
        var left = shapes.Where(s => !numbers.Contains(s) && !used.Contains(s) && IsInk(s, height * 1.6)).ToList();
        var (signs, seen) = (new List<Sign>(), new HashSet<PdfShape>());
        foreach (var start in left)
        {
            if (!seen.Add(start))
                continue;
            List<PdfShape> group = [start];
            for (var i = 0; i < group.Count; i++)
                group.AddRange(left.Where(b => Near(group[i], b) && seen.Add(b)).ToList());
            if (group.Count <= 6 && new Sign(group, MapPicture.Of(group, 24, 24)) is var sign
                && sign.Look.Box.Height >= height * 0.7 && sign.Look.Box.Height <= height * 1.45 && sign.Look.Box.Width <= height * 1.6)
                signs.Add(sign);
        }
        return signs;

        static bool Near(PdfShape a, PdfShape b) => b.X < a.X + a.Width + 2 && a.X < b.X + b.Width + 2 && b.Y < a.Y + a.Height + 2 && a.Y < b.Y + b.Height + 2;
    }

    /// <summary>
    /// 島のブロックの字を決める。1 つずつでは「む」と「あ」のように取り違えるので、字の並びの続いた範囲を全部試し、いちばん合う範囲にする。
    /// 返すのは、その範囲の前か次の字が書いてある所（壁のブロック）と、2 番目に合う範囲との差。
    /// </summary>
    static (List<WallSign> Walls, double Margin) NameIslands(List<Island> all, List<Sign> loose, Alphabet alphabet)
    {
        var islands = all.Where(i => i.Before is null).ToList();
        var costs = Letters.ToDictionary(c => c, c => islands.Select(i => i.Signs.Select(s => alphabet.Unlike(s, c)).DefaultIfEmpty(1).Min()).ToArray());
        var around = loose.Select(s => Letters.ToDictionary(c => c, c => alphabet.Unlike(s, c)) is var all ? (Sign: s, Costs: all, Least: all.Values.Min()) : default).ToList();
        var found = new List<(double Cost, string Names, int[] At, List<(char Name, double Extra)> Beside)>();
        foreach (var order in Orders)
            for (var i = 0; i + islands.Count <= order.Length; i++)
            {
                var names = order.Substring(i, islands.Count);
                var (cost, at) = Assign([.. islands.Select((_, k) => names.Select(c => costs[c][k]).ToArray())]);
                // 「今回「セ」ブロックはありません」のように、壁との間の 1 つが休みの回がある
                List<(char Name, double Extra)> Side(int next, int skipped) => [.. new (int At, double Extra)[] { (next, 0), (skipped, 0.1) }.Where(b => b.At >= 0 && b.At < order.Length).Select(b => (order[b.At], b.Extra))];
                var (before, after) = (Side(i - 1, i - 2), Side(i + islands.Count, i + islands.Count + 1));
                found.Add((cost + Written(before) + Written(after), names, at, [.. before, .. after]));
            }
        if (found.Count == 0)
            return ([], 0);
        var best = found.MinBy(f => f.Cost);
        for (var i = 0; i < islands.Count; i++)
            (islands[i].Name, islands[i].NameCost) = (best.Names[best.At[i]], costs[best.Names[best.At[i]]][i]);
        foreach (var rest in all.Where(i => i.Before is not null).OrderBy(i => i.Desks.Min(d => d.Number))) // 前の島から順に
            (rest.Name, rest.NameCost) = (rest.Before!.Name, rest.Before.NameCost);
        var walls = best.Beside.GroupBy(b => b.Extra).OrderBy(g => g.Key)
            .Select(g => g.SelectMany(b => around.Where(s => s.Costs[b.Name] < 0.55 && s.Costs[b.Name] <= s.Least + 0.02).Select(s => new WallSign(b.Name, s.Sign))).ToList())
            .FirstOrDefault(signs => signs.Count > 0) ?? [];
        return (walls, found.Where(f => f.Names != best.Names).Select(f => f.Cost - best.Cost).DefaultIfEmpty(1).Min());

        // 範囲の隣の字が、図のどこかに書いてあるか
        double Written(List<(char Name, double Extra)> side) =>
            side.SelectMany(b => around.Where(s => s.Costs[b.Name] <= s.Least + 0.02).Select(s => s.Costs[b.Name] + b.Extra)).Append(0.6).Min();
    }

    /// <summary>1 対 1 の割り当てのうち、重さの合計がいちばん小さいもの（ハンガリー法）。行ごとの列の番号を返す。</summary>
    static (double Cost, int[] At) Assign(double[][] costs)
    {
        var (n, m) = (costs.Length, costs[0].Length);
        var (u, v, rowOf, way) = (new double[n + 1], new double[m + 1], new int[m + 1], new int[m + 1]);
        for (var i = 1; i <= n; i++)
        {
            rowOf[0] = i;
            var column = 0;
            var (least, done) = (Enumerable.Repeat(double.MaxValue, m + 1).ToArray(), new bool[m + 1]);
            do
            {
                done[column] = true;
                var (row, step, next) = (rowOf[column], double.MaxValue, 0);
                for (var j = 1; j <= m; j++)
                {
                    if (done[j])
                        continue;
                    if (costs[row - 1][j - 1] - u[row] - v[j] is var cost && cost < least[j])
                        (least[j], way[j]) = (cost, column);
                    if (least[j] < step)
                        (step, next) = (least[j], j);
                }
                for (var j = 0; j <= m; j++)
                    if (done[j])
                    {
                        u[rowOf[j]] += step;
                        v[j] -= step;
                    }
                    else
                        least[j] -= step;
                column = next;
            }
            while (rowOf[column] != 0);
            for (; column != 0; column = way[column])
                rowOf[column] = rowOf[way[column]];
        }
        var at = new int[n];
        var total = 0.0;
        for (var j = 1; j <= m; j++)
            if (rowOf[j] > 0)
            {
                at[rowOf[j] - 1] = j - 1;
                total += costs[rowOf[j] - 1][j - 1];
            }
        return (total, at);
    }
}
