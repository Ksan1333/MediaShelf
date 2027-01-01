using System.Globalization;

namespace MediaShelf.Collecting;

public static partial class ComikeMapReader
{
    /// <summary>島の番号から覚えた形（番号は並びで決まっているので、見本になる）。</summary>
    /// <param name="Digits">0〜9 の 1 字ずつ。</param>
    /// <param name="Whole">番号まるごと。</param>
    sealed record Samples(List<MapPicture>[] Digits, Dictionary<int, List<MapPicture>> Whole);

    /// <summary>壁に続けて並んだ机。</summary>
    /// <param name="Up">始まりの番号ごとの、並びの順に増えるとしたときの読みの悪さ（1 台の平均）。</param>
    /// <param name="Down">同じく、並びの逆に増えるとしたとき。</param>
    sealed record Strip(List<Desk> Desks, double[] Up, double[] Down);

    /// <summary>壁のひと続きに振った番号（<paramref name="Start"/> から。<paramref name="Forward"/> は並びの順に増える）。</summary>
    readonly record struct Placed(int Start, bool Forward);

    /// <summary>読んだ壁の机（<paramref name="Next"/> は番号の増える向き）。</summary>
    sealed record WallDesk(Desk Desk, int Number, bool Sure, MapPoint Next);

    /// <summary>壁 1 つ分（<paramref name="Desks"/> は、字がいちばん近い机。<paramref name="Read"/> は、番号を読めた机）。</summary>
    sealed record Wall(string Name, List<Desk> Desks, List<WallDesk> Read);

    /// <summary>1 字ずつに切り分ける。横に重なる図形（塗りと枠・縦に離れた画）は同じ字。</summary>
    static List<MapPicture> DigitsOf(List<PdfShape> marks)
    {
        var parts = new List<(double Left, double Right, double Top, double Bottom, List<PdfShape> Shapes)>();
        foreach (var m in marks.OrderBy(m => m.CenterX))
        {
            var (right, bottom) = (m.X + m.Width, m.Y + m.Height);
            var at = parts.FindIndex(p => Math.Abs((p.Left + p.Right) / 2 - m.CenterX) < 0.9 || Shared(p.Left, p.Right, m.X, right) is var wide
                && (wide > 0.6 || wide > 0.3 && Shared(p.Top, p.Bottom, m.Y, bottom) < 0.35));
            if (at < 0)
                parts.Add((m.X, right, m.Y, bottom, [m]));
            else
                parts[at] = (Math.Min(parts[at].Left, m.X), Math.Max(parts[at].Right, right), Math.Min(parts[at].Top, m.Y), Math.Max(parts[at].Bottom, bottom), [.. parts[at].Shapes, m]);
        }
        return [.. parts.OrderBy(p => p.Left + p.Right).Select(p => MapPicture.Upright(p.Shapes))];

        static double Shared(double a0, double a1, double b0, double b1) => (Math.Min(a1, b1) - Math.Max(a0, b0)) / Math.Max(0.1, Math.Min(a1 - a0, b1 - b0));
    }

    static Samples Learn(List<Island> islands)
    {
        var digits = Enumerable.Range(0, 10).Select(_ => new List<(MapPicture Look, int Count)>()).ToArray();
        var whole = new Dictionary<(int Kind, int Number), (MapPicture Look, int Count)>();
        foreach (var (desk, number, _) in islands.SelectMany(i => i.Desks))
        {
            whole[(desk.Kind, number)] = whole.TryGetValue((desk.Kind, number), out var seen) ? (seen.Look, seen.Count + 1) : (desk.Look, 1);
            var text = number.ToString(CultureInfo.InvariantCulture);
            desk.Digits = DigitsOf(desk.Marks);
            for (var i = 0; i < text.Length && desk.Digits.Count == text.Length; i++)
            {
                var (look, list) = (desk.Digits[i], digits[text[i] - '0']);
                if (list.FindIndex(s => Math.Abs(s.Look.Aspect - look.Aspect) < 0.4 && s.Look.Apart(look) < 0.25) is >= 0 and var at)
                    list[at] = (list[at].Look, list[at].Count + 1);
                else
                    list.Add((look, 1));
            }
        }
        return new([.. digits.Select(list => list.Where(s => s.Count >= 3).OrderByDescending(s => s.Count).Take(12).Select(s => s.Look).ToList())],
            whole.Where(w => w.Value.Count >= 2).GroupBy(w => w.Key.Number).ToDictionary(g => g.Key, g => g.OrderByDescending(w => w.Value.Count).Take(4).Select(w => w.Value.Look).ToList()));
    }

    /// <summary>1 字が、その数字と違う度合い。「1」は傾きと飾りがまちまちなので、細さで決める。</summary>
    static double Unlike(MapPicture look, int digit, Samples samples)
    {
        var least = samples.Digits[digit].Select(look.Unlike).DefaultIfEmpty(1).Min();
        return Math.Min(1, digit == 1 ? look.Aspect < 0.42 ? Math.Min(least, 0.1) : least : look.Aspect < 0.3 ? 1 : least);
    }

    /// <summary>机の字が、その番号と違う度合い。字が足りないとき（細い「1」が抜けた）は、読めた字だけで半分まで信じる。</summary>
    static double Unlike(Desk desk, int number, Samples samples)
    {
        var (text, count) = (number.ToString(CultureInfo.InvariantCulture), desk.Digits.Count);
        double Read(int from) => desk.Digits.Select((d, i) => Unlike(d, text[from + i] - '0', samples)).Average();
        var least = count == text.Length ? Read(0)
            : count > 0 && count < text.Length ? Math.Min(0.9, 0.5 + 0.5 * Enumerable.Range(0, text.Length - count + 1).Min(Read)) : 0.9;
        return samples.Whole.TryGetValue(number, out var looks) ? Math.Min(least, looks.Min(desk.Look.Unlike)) : least;
    }

    /// <summary>斜めの机の番号は、90 度ずつ回して、いちばんよく読める向きにする。</summary>
    static void TurnDigits(List<Desk> walls, Samples samples)
    {
        foreach (var desk in walls.Where(d => d.Turn == 0))
            desk.Digits = DigitsOf(desk.Marks);
        var slanted = walls.Where(d => d.Turn != 0).ToList();
        if (slanted.Count == 0)
            return;
        var best = Enumerable.Range(0, 4).Select(quarter => slanted.Select(d => quarter == 0 ? d.Marks : [.. d.Marks.Select(m => Turned(m, quarter * Math.PI / 2))]).Select(m => (Marks: m, Digits: DigitsOf(m))).ToList())
            .MinBy(turned => turned.Sum(t => t.Digits.Count is 1 or 2 ? t.Digits.Average(d => Enumerable.Range(0, 10).Min(n => Unlike(d, n, samples))) : 1))!;
        foreach (var (desk, (marks, digits)) in slanted.Zip(best))
            (desk.Look, desk.Digits) = (MapPicture.Upright(marks), digits);
    }

    /// <summary>接している壁の机を、ひと続きにまとめる（横か縦の、長いほうの順）。</summary>
    static List<List<Desk>> StripsOf(List<Desk> walls)
    {
        var (left, strips) = (new List<Desk>(walls), new List<List<Desk>>());
        while (left.Count > 0)
        {
            List<Desk> strip = [left[0]];
            left.RemoveAt(0);
            for (var i = 0; i < strip.Count; i++)
                foreach (var b in left.Where(b => Touches(strip[i], b)).ToList())
                {
                    left.Remove(b);
                    strip.Add(b);
                }
            var places = strip.ToDictionary(d => d, d => TurnPoint(new(d.X, d.Y), d.Turn));
            var wide = places.Values.Max(p => p.X) - places.Values.Min(p => p.X) > places.Values.Max(p => p.Y) - places.Values.Min(p => p.Y);
            strips.Add([.. strip.OrderBy(d => wide ? places[d].X : places[d].Y)]);
        }
        return strips;

        static bool Touches(Desk a, Desk b)
        {
            if (a.Turn != b.Turn)
                return false;
            var (p, q) = (TurnPoint(new(a.X, a.Y), a.Turn), TurnPoint(new(b.X, b.Y), a.Turn));
            var (dx, dy) = (Math.Abs(p.X - q.X), Math.Abs(p.Y - q.Y));
            return dy < 2 && Math.Abs(dx - (a.Width + b.Width) / 2) < 1.5 || dx < 2 && Math.Abs(dy - (a.Height + b.Height) / 2) < 1.5;
        }
    }

    /// <summary>
    /// 1 台も読めない壁の字は、隣のホールのもの（C107 の東7 の図にある、東8 の「V」）。その字に近かった机のひと続きを、近い順に、読めた壁へ足してみる。
    /// 受け取るのは、机 10 台分より近く、もとの番号が変わらず、足した机も自信を持って読めたときだけ（隣のホールの島にも、番号の続きに見える机がある）。
    /// </summary>
    static void TakeBack(List<Wall> walls, Samples samples)
    {
        const double Reach = 10;
        foreach (var wrong in walls.Where(w => w.Read.Count == 0).ToList())
            for (var (strips, taken) = (StripsOf(wrong.Desks), true); taken;)
            {
                taken = false;
                foreach (var (strip, at) in strips.Select(s => (s, Nearest(s))).Where(s => s.Item2.Away < Square(Math.Max(s.s[0].Width, s.s[0].Height) * Reach)).OrderBy(s => s.Item2.Away).ToList())
                {
                    var wall = walls[at.Wall];
                    var read = NumberWall([.. wall.Read.Select(d => d.Desk), .. strip], samples);
                    var numbers = read.ToDictionary(d => d.Desk, d => d);
                    if (read.Count != wall.Read.Count + strip.Count || !strip.TrueForAll(d => numbers[d].Sure) || wall.Read.Exists(d => numbers[d.Desk].Number != d.Number))
                        continue;
                    walls[at.Wall] = wall with { Desks = [.. wall.Desks, .. strip], Read = read };
                    wrong.Desks.RemoveAll(strip.Contains);
                    strips.Remove(strip);
                    taken = true;
                    break; // 壁が伸びたので、近い順を付け直す
                }
            }

        (int Wall, double Away) Nearest(List<Desk> strip) =>
            walls.Select((w, i) => (Wall: i, Away: w.Read.Select(d => strip.Min(s => Square(s.X - d.Desk.X) + Square(s.Y - d.Desk.Y))).DefaultIfEmpty(double.MaxValue).Min())).MinBy(w => w.Away);
    }

    /// <summary>
    /// 壁 1 つ分の机に番号を振る。読んだ形と、壁に沿って番号が続くこと（次の番号は近くにある）の両方がいちばんよくなる並びを探す。
    /// 返さなかった机は、読めなかったもの（見取り図の字など、机でないものも含む）。
    /// </summary>
    static List<WallDesk> NumberWall(List<Desk> desks, Samples samples)
    {
        var most = desks.Count + Math.Max(12, (int)Math.Round(desks.Count * 0.2));
        var strips = StripsOf(desks).Select(strip =>
        {
            var costs = strip.Select(d => Enumerable.Range(0, most + 1).Select(n => n == 0 ? 1 : Unlike(d, n, samples)).ToArray()).ToList();
            double[] Costs(bool forward) => [.. Enumerable.Range(0, most + 1).Select(start => start == 0 || start + strip.Count - 1 > most ? 1e9
                : Enumerable.Range(0, strip.Count).Average(i => costs[i][forward ? start + i : start + strip.Count - 1 - i]))];
            return new Strip(strip, Costs(true), strip.Count > 1 ? Costs(false) : []);
        }).ToList();
        var read = new WallPath(strips, most).Solve();
        return read.Count(d => d.Sure) * 2 < read.Count ? [] : read; // ほとんどに自信がなければ、壁ではない（横に並ぶ島など）
    }

    /// <summary>壁に沿った番号の並びを、少しずつ入れ替えて直していく。</summary>
    sealed class WallPath
    {
        /// <summary>机 1 台を読めないままにする重さ・遠くへ飛ぶ重さ（机 1 台分の長さごと）・番号が 1 つ抜ける重さ。</summary>
        const double Drop = 0.75, Jump = 0.04, Skip = 0.03;

        readonly List<Strip> strips;
        readonly int most;
        readonly double size;
        readonly Placed?[] at;
        readonly int[] owner;

        public WallPath(List<Strip> strips, int most)
        {
            (this.strips, this.most) = (strips, most);
            size = Middle(strips.Select(s => s.Desks.Count > 1 ? Far(s.Desks[0], s.Desks[1]) : Math.Max(s.Desks[0].Width, s.Desks[0].Height)));
            at = new Placed?[strips.Count];
            owner = [.. Enumerable.Repeat(-1, most + 2)];
        }

        static double Far(Desk a, Desk b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

        double Cost(int strip, Placed p) => (p.Forward ? strips[strip].Up : strips[strip].Down)[p.Start];

        /// <summary>そのひと続きで、いちばん小さい番号（<paramref name="last"/> なら、いちばん大きい番号）の机。</summary>
        Desk End(int strip, Placed p, bool last) => strips[strip].Desks[p.Forward == last ? ^1 : 0];

        /// <summary>前のひと続きから次のひと続きへ移る重さ（前がなければ、1 番から抜けている数だけ）。</summary>
        double Link(int before, int after)
        {
            if (after < 0)
                return 0;
            var next = at[after]!.Value;
            if (before < 0)
                return Skip * (next.Start - 1);
            var gap = next.Start - at[before]!.Value.Start - strips[before].Desks.Count + 1;
            return Jump * Math.Max(0, Far(End(before, at[before]!.Value, true), End(after, next, false)) / size - gap) + Skip * (gap - 1);
        }

        int Before(int number)
        {
            while (--number > 0 && owner[number] < 0) { }
            return number > 0 ? owner[number] : -1;
        }

        int After(int number)
        {
            while (number <= most && owner[number] < 0)
                number++;
            return number <= most ? owner[number] : -1;
        }

        void Set(int strip, Placed? placed)
        {
            if (at[strip] is { } old)
                for (var i = 0; i < strips[strip].Desks.Count; i++)
                    owner[old.Start + i] = -1;
            at[strip] = placed;
            if (placed is { } now)
                for (var i = 0; i < strips[strip].Desks.Count; i++)
                    owner[now.Start + i] = strip;
        }

        /// <summary>空いている番号に置いたときの、重さの増え方（読めないままにするのと比べて）。</summary>
        double Gain(int strip, Placed p)
        {
            var (before, after) = (Before(p.Start), After(p.Start + strips[strip].Desks.Count));
            var without = Link(before, after);
            at[strip] = p;
            var with = (Cost(strip, p) - Drop) * strips[strip].Desks.Count + Link(before, strip) + Link(strip, after);
            at[strip] = null;
            return with - without;
        }

        bool IsFree(int start, int count)
        {
            for (var i = 0; i < count; i++)
                if (owner[start + i] >= 0)
                    return false;
            return true;
        }

        IEnumerable<Placed> Places(int strip)
        {
            for (var start = 1; start + strips[strip].Desks.Count - 1 <= most; start++)
            {
                yield return new(start, true);
                if (strips[strip].Down.Length > 0)
                    yield return new(start, false);
            }
        }

        /// <summary>空いている番号のうち、いちばん軽くなる所に置く（重くなるだけなら、置かない）。</summary>
        void Put(int strip)
        {
            (double Gain, Placed At)? best = null;
            foreach (var p in Places(strip))
                if (IsFree(p.Start, strips[strip].Desks.Count) && Gain(strip, p) is var gain && gain < -1e-9 && (best is null || gain < best.Value.Gain - 1e-9))
                    best = (gain, p);
            if (best is { } found)
                Set(strip, found.At);
        }

        double Weight()
        {
            var (weight, before) = (0.0, -1);
            for (var i = 0; i < strips.Count; i++)
                weight += (at[i] is { } p ? Cost(i, p) : Drop) * strips[i].Desks.Count;
            foreach (var i in Enumerable.Range(0, strips.Count).Where(i => at[i] is not null).OrderBy(i => at[i]!.Value.Start))
            {
                weight += Link(before, i);
                before = i;
            }
            return weight;
        }

        void Restore(Placed?[] kept)
        {
            for (var i = 0; i < kept.Length; i++) Set(i, null);
            for (var i = 0; i < kept.Length; i++) Set(i, kept[i]);
        }

        public List<WallDesk> Solve()
        {
            var bySureness = Enumerable.Range(0, strips.Count).Select(i => (Strip: i, Best: Places(i).Select(p => (Cost: Cost(i, p), At: p)).OrderBy(p => p.Cost).ToList()))
                .OrderBy(s => s.Best[0].Cost - Math.Min(0.3, s.Best.Find(p => p.At.Start != s.Best[0].At.Start) is { Cost: > 0 and var second } ? second - s.Best[0].Cost : 0.3) - Math.Min(strips[s.Strip].Desks.Count, 4) * 0.02)
                .ToList();
            foreach (var (strip, _) in bySureness)
                Put(strip);
            var weight = Weight();
            for (var round = 0; round < 30; round++)
            {
                var start = weight;
                foreach (var (strip, best) in bySureness)
                {
                    var kept = (Placed?[])at.Clone();
                    // そのままの並びの中で置き直す
                    Set(strip, null);
                    Put(strip);
                    if (Keep())
                        continue;
                    // 読みのよい番号に割り込み、どかしたものと、読めていなかったものを置き直す
                    foreach (var (_, place) in best.Take(24))
                    {
                        var moved = Enumerable.Range(place.Start, strips[strip].Desks.Count).Select(n => owner[n]).Where(o => o >= 0 && o != strip).Distinct().ToList();
                        if (moved.Count > 4)
                            continue;
                        foreach (var m in moved) Set(m, null);
                        Set(strip, place);
                        foreach (var m in moved.OrderByDescending(m => strips[m].Desks.Count)) Put(m);
                        for (var i = 0; i < strips.Count; i++)
                            if (at[i] is null)
                                Put(i);
                        if (Keep())
                            break;
                    }

                    bool Keep()
                    {
                        if (Weight() is var now && now < weight - 1e-6)
                        {
                            weight = now;
                            return true;
                        }
                        Restore(kept);
                        return false;
                    }
                }
                if (weight >= start - 1e-6)
                    break;
            }
            return [.. Enumerable.Range(0, strips.Count).Where(i => at[i] is not null).SelectMany(Read)];
        }

        IEnumerable<WallDesk> Read(int strip)
        {
            var placed = at[strip]!.Value;
            var desks = placed.Forward ? strips[strip].Desks : [.. strips[strip].Desks.AsEnumerable().Reverse()];
            // 番号を変えるか読まないことにしても、あまり変わらないなら、自信がない
            Set(strip, null);
            var least = Gain(strip, placed);
            var other = Math.Min(0, Places(strip).Where(p => p.Start != placed.Start && IsFree(p.Start, desks.Count)).Select(p => Gain(strip, p)).DefaultIfEmpty(0).Min());
            var sure = other - least > 0.3 && Cost(strip, placed) < 0.5;
            // 1 台だけなら、前か次の番号の机へ向かう向き。角のそばでは、まっすぐ並んでいるほう（同じ壁の机）に合わせる
            var (before, after) = (Before(placed.Start), After(placed.Start + desks.Count));
            Set(strip, placed);
            var ways = new List<MapPoint>();
            if (after >= 0 && End(after, at[after]!.Value, false) is var a)
                ways.Add(new(a.X - desks[0].X, a.Y - desks[0].Y));
            if (before >= 0 && End(before, at[before]!.Value, true) is var b)
                ways.Add(new(desks[0].X - b.X, desks[0].Y - b.Y));
            var next = desks.Count > 1 ? new MapPoint(desks[^1].X - desks[0].X, desks[^1].Y - desks[0].Y)
                : ways.Count == 0 ? new(0, 1) : ways.MinBy(w => Math.Min(Math.Abs(w.X), Math.Abs(w.Y)) / Math.Max(0.1, Math.Max(Math.Abs(w.X), Math.Abs(w.Y))))!;
            return [.. desks.Select((d, i) => new WallDesk(d, placed.Start + i, sure, next))];
        }
    }
}
