namespace MediaShelf.Collecting;

public static partial class ComikeMapReader
{
    /// <summary>番号の書かれた四角 1 つ。</summary>
    sealed class Desk
    {
        public required double X { get; init; }
        public required double Y { get; init; }
        public required double Width { get; init; }
        public required double Height { get; init; }

        /// <summary>まっすぐに直すために回した角度（ラジアン。0 なら回していない）。四角の大きさと番号の図形は、回したあとのもの。</summary>
        public double Turn { get; init; }

        /// <summary>番号の図形（回したなら、回したあとの形）。</summary>
        public required List<PdfShape> Marks { get; init; }

        /// <summary>番号の図形（回す前の、図のとおりの形）。</summary>
        public List<PdfShape> Drawn { get => field ?? Marks; init; }

        /// <summary>番号まるごとの形と、似た形をまとめた組。</summary>
        public MapPicture Look { get; set; } = null!;
        public int Kind { get; set; }

        /// <summary>1 字ずつに切り分けた形。</summary>
        public IReadOnlyList<MapPicture> Digits { get; set; } = null!;
    }

    /// <summary>区切りの線 1 本（<paramref name="At"/> が線の位置、<paramref name="From"/>〜<paramref name="To"/> が長さの範囲）。</summary>
    readonly record struct Bar(double At, double From, double To);

    sealed record Bars(List<Bar> Across, List<Bar> Down);

    /// <summary>番号らしい大きさと形（四角そのものは、区切りか柱）。「1」は 4〜5 点の多角形のことがある。</summary>
    static bool IsMark(PdfShape s) => s.Dark && s.Width is >= 0.7 and <= 7.5 && s.Height >= (s.Curved ? 2 : 2.8) && s.Height <= 10
        && (s.Curved || s.Points >= 6 || s.Points >= 4 && s.Area < 0.93 * s.Width * s.Height);

    /// <summary>斜めの机の番号らしい形。図を回しても、番号は横や逆さに向いていることがあるので、縦と横のどちらでもよい。</summary>
    static bool IsTurnedMark(PdfShape s) => s.Dark && Math.Min(s.Width, s.Height) >= 0.7 && Math.Min(s.Width, s.Height) <= 7.5
        && Math.Max(s.Width, s.Height) >= (s.Curved ? 2 : 2.8) && Math.Max(s.Width, s.Height) <= 10
        && (s.Curved || s.Points >= 6 || s.Points >= 4 && s.Area < 0.93 * s.Width * s.Height);

    /// <summary>区切り：横か縦の線、細い塗り、四角の枠の辺（回とホールで描き方が違う）。</summary>
    static Bars BarsOf(IEnumerable<PdfShape> shapes, bool turned)
    {
        var (across, down) = (new List<Bar>(), new List<Bar>());
        foreach (var s in shapes)
        {
            if (s.Curved || !turned && IsMark(s))
                continue;
            if (!s.Stroked && s.Height <= 2.2 && s.Width >= 5)
                across.Add(new(s.CenterY, s.X, s.X + s.Width));
            else if (!s.Stroked && s.Width <= (s.Height < 12 ? 0.9 : 2.2) && s.Height >= 5)
                down.Add(new(s.CenterX, s.Y, s.Y + s.Height));
            else if (Math.Max(s.Width, s.Height) >= 6.2 || turned && s.Points == 2)
                foreach (var ring in s.Rings)
                    for (var i = 1; i < ring.Length; i++)
                    {
                        var (a, b) = (ring[i - 1], ring[i]);
                        var (dx, dy) = (Math.Abs(a.X - b.X), Math.Abs(a.Y - b.Y));
                        if (dy < 0.3 && dx >= 3)
                            across.Add(new((a.Y + b.Y) / 2, Math.Min(a.X, b.X), Math.Max(a.X, b.X)));
                        else if (dx < 0.3 && dy >= 3)
                            down.Add(new((a.X + b.X) / 2, Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)));
                    }
        }
        across.Sort((a, b) => a.At.CompareTo(b.At));
        down.Sort((a, b) => a.At.CompareTo(b.At));
        return new(across, down);
    }

    /// <summary>番号の図形を、いちばん近い区切りで囲まれた四角ごとにまとめる。囲まれていない図形は <paramref name="loose"/> に入れる。</summary>
    static List<Desk> Cells(Bars bars, IEnumerable<PdfShape> marks, bool turned, double turn, ICollection<PdfShape> loose)
    {
        const double Smallest = 5, Largest = 17, Near = 2.5;
        var desks = new List<Desk>();
        foreach (var mark in marks)
        {
            var (x, y, inside) = (mark.CenterX, mark.CenterY, turned ? 1 : mark.Height * 0.2);
            if (Around(bars.Across, y, x, inside) is not var (top, bottom) || Around(bars.Down, x, y, 0.3) is not var (left, right)
                || right - left is < Smallest or > Largest || bottom - top is < Smallest or > Largest)
            {
                loose.Add(mark);
                continue;
            }
            var (cx, cy) = ((left + right) / 2, (top + bottom) / 2);
            if (desks.Find(d => Math.Abs(d.X - cx) < Near && Math.Abs(d.Y - cy) < Near) is { } same)
                same.Marks.Add(mark);
            else
                desks.Add(new() { X = cx, Y = cy, Width = right - left, Height = bottom - top, Turn = turn, Marks = [mark] });
        }
        return desks;

        // at の前と後ろでいちばん近い線（cross を通るもの）
        static (double Before, double After)? Around(List<Bar> bars, double at, double cross, double inside)
        {
            const double Spare = 0.7;
            var (low, high) = (0, bars.Count);
            while (low < high)
                if (bars[(low + high) / 2].At < at) low = (low + high) / 2 + 1;
                else high = (low + high) / 2;
            double? before = null, after = null;
            for (var i = low - 1; i >= 0 && before is null && at - bars[i].At <= Largest; i--)
                if (bars[i].At < at - inside && cross >= bars[i].From - Spare && cross <= bars[i].To + Spare)
                    before = bars[i].At;
            for (var i = low; i < bars.Count && after is null && bars[i].At - at <= Largest; i++)
                if (bars[i].At > at + inside && cross >= bars[i].From - Spare && cross <= bars[i].To + Spare)
                    after = bars[i].At;
            return before is { } b && after is { } a ? (b, a) : null;
        }
    }

    /// <summary>番号の書かれた四角を全部探す。</summary>
    static List<Desk> FindDesks(IReadOnlyList<PdfShape> shapes)
    {
        var marks = shapes.Where(IsMark).ToList();
        var loose = new HashSet<PdfShape>();
        var desks = Cells(BarsOf(shapes, false), marks, false, 0, loose);
        desks.AddRange(FindSlanted(shapes, loose, [.. desks.SelectMany(d => d.Marks)]));
        foreach (var desk in desks)
            desk.Look = MapPicture.Upright(desk.Marks);
        return desks;
    }

    /// <summary>斜めに並んだ壁の机（東7 など）。残った番号の近くの斜めの線に合わせて図を回し、もう一度探す。</summary>
    static List<Desk> FindSlanted(IReadOnlyList<PdfShape> shapes, HashSet<PdfShape> loose, HashSet<PdfShape> used)
    {
        const int Enough = 6;
        var lines = new List<(double X, double Y, double Angle)>();
        foreach (var ring in shapes.Where(s => !s.Curved).SelectMany(s => s.Rings))
            for (var i = 1; i < ring.Length; i++)
            {
                var (dx, dy) = (ring[i].X - ring[i - 1].X, ring[i].Y - ring[i - 1].Y);
                var angle = (Math.Atan2(dy, dx) * 180 / Math.PI % 90 + 90) % 90;
                if (Math.Sqrt(dx * dx + dy * dy) is >= 5 and <= 60 && angle is >= 3 and <= 87)
                    lines.Add(((ring[i].X + ring[i - 1].X) / 2, (ring[i].Y + ring[i - 1].Y) / 2, angle));
            }
        var counts = new Dictionary<int, int>();
        foreach (var mark in loose)
            foreach (var line in lines.Where(l => Math.Abs(l.X - mark.X) < 15 && Math.Abs(l.Y - mark.Y) < 15))
            {
                var angle = (int)Math.Floor(line.Angle + 0.5);
                counts[angle] = counts.GetValueOrDefault(angle) + 1;
            }
        if (counts.Count == 0 || counts.MaxBy(c => c.Value) is not { Value: >= Enough } top)
            return [];
        var centers = loose.Select(m => (X: m.CenterX, Y: m.CenterY)).ToList();
        bool Within(PdfShape s, double reach) => centers.Exists(c => Math.Abs(c.X - s.CenterX) < reach && Math.Abs(c.Y - s.CenterY) < reach);
        var near = new List<(PdfShape Shape, bool MayMark)>();
        foreach (var s in shapes.Where(s => !used.Contains(s)))
            if (loose.Contains(s) || s.Width <= 10 && s.Height <= 10 && Within(s, 8)) // 「1」は、斜めだと細くて、はじめは番号に見えない
                near.Add((s, true));
            else if (!s.Curved && Within(s, 60))
                near.Add((s, false));
        List<Desk> best = [];
        for (var step = -4; step <= 4; step++)
        {
            var turn = -(top.Key + step * 0.25) * Math.PI / 180;
            var (marks, others) = (new Dictionary<PdfShape, PdfShape>(), new List<PdfShape>());
            foreach (var (shape, mayMark) in near)
            {
                var turned = Turned(shape, turn);
                if (mayMark && IsTurnedMark(turned))
                    marks[turned] = shape;
                else
                    others.Add(turned);
            }
            var found = Cells(BarsOf(others, true), marks.Keys, true, turn, []);
            if (found.Count > best.Count)
                best = [.. found.Select(d => Straight(d, TurnPoint(new(d.X, d.Y), -turn), marks))];
        }
        return best.Count < Enough ? [] : best;

        // 場所だけを、図のとおりに戻す
        static Desk Straight(Desk d, MapPoint at, Dictionary<PdfShape, PdfShape> marks) =>
            new() { X = at.X, Y = at.Y, Width = d.Width, Height = d.Height, Turn = d.Turn, Marks = d.Marks, Drawn = [.. d.Marks.Select(m => marks[m])] };
    }

    static MapPoint TurnPoint(MapPoint p, double angle) => new(p.X * Math.Cos(angle) - p.Y * Math.Sin(angle), p.X * Math.Sin(angle) + p.Y * Math.Cos(angle));

    static PdfShape Turned(PdfShape shape, double angle) => shape.With(p => TurnPoint(p, angle));
}
