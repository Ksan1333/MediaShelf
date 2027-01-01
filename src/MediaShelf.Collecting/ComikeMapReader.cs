namespace MediaShelf.Collecting;

/// <summary>ブロックの字の見本（字体の輪郭。同じ字を、字体ごとに何個でも）。</summary>
public sealed record MapLetter(char Text, IReadOnlyList<MapPoint[]> Rings);

/// <summary>読んだ地図の、確かめてほしい所の種類。</summary>
public enum MapDoubtKind
{
    /// <summary>ブロックの字に自信がない。</summary>
    Block,
    /// <summary>壁の番号に自信がない（前後の番号との並びで決めた）。</summary>
    Number,
    /// <summary>番号らしい字はあるのに、読めなかった机。</summary>
    Unread,
}

/// <summary>確かめてほしい所 1 つ。</summary>
/// <param name="From">番号の始まり（<see cref="MapDoubtKind.Number"/> だけ）。</param>
/// <param name="Count">机の数。</param>
/// <param name="Area">図の中の場所。</param>
public sealed record MapDoubt(MapDoubtKind Kind, string Block, int From, int Count, MapRect Area);

/// <summary>公式の地図から読んだ結果（使う前に、画面で確かめてもらう）。直すと、新しい結果を返す。</summary>
/// <param name="Agree">島の番号と字の形が合った割合（0〜1）。低ければ、読み方が合っていない。</param>
public sealed record ComikeMapDraft(ComikeMap Map, IReadOnlyList<MapDoubt> Doubts, double Agree)
{
    /// <summary>黒い柱があって、机のない番号（試しで、前からある配置図と比べるとき用）。</summary>
    public IReadOnlyList<(string Block, int Number)> Pillars { get; init; } = [];

    /// <summary>ブロックの字を直す（机・字の場所・確かめる所をまとめて）。</summary>
    public ComikeMapDraft Rename(string from, string to) => this with
    {
        Map = Map with
        {
            Desks = [.. Map.Desks.Select(d => d.Block == from ? d with { Block = to } : d)],
            Labels = [.. Map.Labels.Select(l => l.Text == from ? l with { Text = to } : l)],
        },
        Doubts = [.. Doubts.Where(d => d.Kind != MapDoubtKind.Block || d.Block != from).Select(d => d.Block == from ? d with { Block = to } : d)],
    };

    /// <summary>「○ブロック2日目はありません」のように、置かない日を決める（<paramref name="offDays"/> は「2」など。空なら毎日ある）。</summary>
    public ComikeMapDraft SetOffDays(string block, string offDays) =>
        this with { Map = Map with { Desks = [.. Map.Desks.Select(d => d.Block == block ? d with { OffDays = offDays } : d)] } };

    /// <summary>自信のない番号のひと続きを、正しい番号から振り直す（null なら、机ごと消す）。これで合っているなら、今の番号を渡す。</summary>
    public ComikeMapDraft Renumber(MapDoubt doubt, int? from)
    {
        bool IsIn(ComikeDesk d) => d.Wall && d.Block == doubt.Block && d.Number >= doubt.From && d.Number < doubt.From + doubt.Count && doubt.Area.Contains(d.Rect.Center.X, d.Rect.Center.Y);
        return this with
        {
            Map = Map with { Desks = [.. Map.Desks.Where(d => from is not null || !IsIn(d)).Select(d => IsIn(d) ? d with { Number = d.Number - doubt.From + from!.Value } : d)] },
            Doubts = [.. Doubts.Where(d => d != doubt)],
        };
    }

    /// <summary>同じ場所が 2 つある番号（「ア12」）。どちらかが間違っているので、直すまで使えない。</summary>
    public IReadOnlyList<string> Twice => [.. Map.Desks.Where(d => d.Block.Length > 0).GroupBy(d => (d.Block, d.Number)).Where(g => g.Count() > 1).Select(g => $"{g.Key.Block}{g.Key.Number:00}").Order()];
}

/// <summary>
/// 公式サイトの「サークルスペース地図」（PDF）の図形から、配置図を作る（2027-01-01 ユーザー希望）。文字の情報は入っていないので、番号は手書き風の字の形で読む。
/// 島は、字の細さ（「1」）と並びの決まりだけで番号が決まる。その番号と字の組を見本にして、壁の番号を読む。ブロックの字は、字体の見本と並びの順で決める。
/// C104〜C109 の本物の 24 枚で確かめた（東8 のような、横に並ぶ島は読めない）。PDF を知らない形なので、架空の図形で試せる。
/// </summary>
public static partial class ComikeMapReader
{
    /// <exception cref="FormatException">机の並びが見つからない（ほかの図・描き方が変わった）。</exception>
    public static ComikeMapDraft Read(PdfDrawing page, IEnumerable<MapLetter> letters)
    {
        var found = FindDesks(page.Shapes);
        var (islands, agree) = NumberIslands(LinesOf(RunsOf(found)), found);
        if (islands.Count < 3)
            throw new FormatException("この図からは、机の並びを読めませんでした。");
        var numbers = found.SelectMany(d => d.Drawn).ToHashSet();
        FindSigns(page.Shapes, numbers, islands);
        var alphabet = new Alphabet(letters);
        var (signs, margin) = NameIslands(islands, FindLooseSigns(page.Shapes, numbers, islands), alphabet);
        foreach (var island in islands) // すき間には、柱や「インフォメーション」の字もある
            island.Signs = [.. island.Signs.Where(s => alphabet.Unlike(s, island.Name) <= Math.Min(0.99, island.NameCost + 0.15))];
        var samples = Learn(islands);

        var (desks, doubts, taken) = (new List<ComikeDesk>(), new List<MapDoubt>(), islands.SelectMany(i => i.Desks).SelectMany(d => d.Desk.Drawn).ToHashSet());
        var covers = CoversOf(page.Shapes);
        var pillars = new List<(string Block, int Number)>();
        foreach (var island in islands)
        {
            pillars.AddRange(island.Desks.Where(d => covers(d.Desk)).Select(d => (island.Name.ToString(), d.Number)));
            desks.AddRange(island.Desks.Where(d => !covers(d.Desk)).Select(d => new ComikeDesk(RectOf(d.Desk), island.Name.ToString(), d.Number, true, d.Up, false, "")));
            if (island.NameCost > 0.7 || margin < 0.1)
                doubts.Add(new(MapDoubtKind.Block, island.Name.ToString(), 0, island.Desks.Count, Around(island.Desks.Select(d => d.Desk))));
        }

        var onIslands = islands.SelectMany(i => i.Desks).Select(d => d.Desk).ToHashSet();
        var rest = found.Where(d => !onIslands.Contains(d)).ToList();
        TurnDigits(rest, samples);
        var walls = rest.GroupBy(d => signs.Count == 0 ? "" : signs.MinBy(s => Square(s.Sign.Look.Box.Center.X - d.X) + Square(s.Sign.Look.Box.Center.Y - d.Y))!.Name.ToString())
            .Select(g => new Wall(g.Key, [.. g], NumberWall([.. g], samples))).ToList();
        TakeBack(walls, samples);
        if (walls.Exists(w => w.Read.Count > 0))
            signs = [.. signs.Where(s => walls.Find(w => w.Name == s.Name.ToString()) is not { Read.Count: 0 })];
        foreach (var (name, all, read) in walls)
        {
            taken.UnionWith(read.SelectMany(d => d.Desk.Drawn));
            pillars.AddRange(read.Where(d => covers(d.Desk)).Select(d => (name, d.Number)));
            desks.AddRange(read.Where(d => !covers(d.Desk)).Select(d => Math.Abs(d.Next.X) > Math.Abs(d.Next.Y)
                ? new ComikeDesk(RectOf(d.Desk), name, d.Number, false, d.Next.X < 0, true, "")
                : new ComikeDesk(RectOf(d.Desk), name, d.Number, true, d.Next.Y < 0, true, "")));
            if (name.Length == 0 && read.Count > 0)
                doubts.Add(new(MapDoubtKind.Block, "", 0, read.Count, Around(read.Select(d => d.Desk))));
            foreach (var strip in Strips(read.Where(d => !d.Sure).OrderBy(d => d.Number)))
                doubts.Add(new(MapDoubtKind.Number, name, strip[0].Number, strip.Count, Around(strip.Select(d => d.Desk))));
            // 見取り図の字など、机の並びから離れた所のものは数えない
            var hall = Around(onIslands.Concat(read.Select(d => d.Desk)));
            var unread = all.Except(read.Select(d => d.Desk)).Where(d => hall.Contains(d.X, d.Y)).ToList();
            if (unread.Count > 0)
                doubts.Add(new(MapDoubtKind.Unread, name, 0, unread.Count, Around(unread)));
        }

        var pitch = Middle(islands.SelectMany(i => i.Groups).SelectMany(g => g.Zip(g.Skip(1), (a, b) => b.Y - a.Y))); // 2 重の枠では、机の四角が少し小さく読めるので、行の間で測る
        var labels = islands.SelectMany(i => i.Signs.Select(s => (Name: i.Name, s.Look.Box))).Concat(signs.Select(s => (s.Name, s.Sign.Look.Box)))
            .Select(l => new ComikeMapLabel(l.Box.Center, l.Box.Height, l.Name.ToString())).ToList();
        taken.UnionWith(islands.SelectMany(i => i.Signs).Concat(signs.Select(s => s.Sign)).SelectMany(s => s.Shapes));
        var bounds = desks.Select(d => d.Rect).ToList();
        var view = Grown(new(bounds.Min(r => r.X), bounds.Min(r => r.Y), bounds.Max(r => r.X + r.Width) - bounds.Min(r => r.X), bounds.Max(r => r.Y + r.Height) - bounds.Min(r => r.Y)), pitch * 5);
        var (buildings, structures, pictures) = Scenery([.. page.Shapes.Where(s => !taken.Contains(s))], found, view);
        return new(new(view, pitch, desks, labels, buildings, structures, [], []) { Meter = pitch / 1.8, Pictures = pictures }, doubts, agree) { Pillars = pillars };

        static List<List<WallDesk>> Strips(IEnumerable<WallDesk> desks)
        {
            var strips = new List<List<WallDesk>>();
            foreach (var desk in desks)
                if (strips.Count > 0 && strips[^1][^1].Number == desk.Number - 1)
                    strips[^1].Add(desk);
                else
                    strips.Add([desk]);
            return strips;
        }
    }

    static double Square(double v) => v * v;

    static MapRect Grown(MapRect r, double by) => new(r.X - by, r.Y - by, r.Width + by * 2, r.Height + by * 2);

    /// <summary>斜めの机は、隣と重ならない大きさの、まっすぐな四角で描く。</summary>
    static MapRect RectOf(Desk d)
    {
        var (w, h) = d.Turn == 0 ? (d.Width, d.Height) : (Math.Min(d.Width, d.Height), Math.Min(d.Width, d.Height));
        return new(d.X - w / 2, d.Y - h / 2, w, h);
    }

    static MapRect Around(IEnumerable<Desk> desks)
    {
        var all = desks.Select(RectOf).ToList();
        var (x, y) = (all.Min(r => r.X), all.Min(r => r.Y));
        return new(x, y, all.Max(r => r.X + r.Width) - x, all.Max(r => r.Y + r.Height) - y);
    }

    static bool IsSolid(PdfShape s) => !s.Stroked && Math.Min(s.Width, s.Height) >= 2.5 && s.Area >= 0.5 * s.Width * s.Height;

    static bool IsInside(PdfShape shape, double x, double y)
    {
        var inside = false;
        if (x >= shape.X && x <= shape.X + shape.Width && y >= shape.Y && y <= shape.Y + shape.Height)
            foreach (var ring in shape.Rings)
                for (var i = 0; i < ring.Length; i++)
                {
                    var (a, b) = (ring[i], ring[(i + 1) % ring.Length]);
                    if (a.Y <= y != b.Y <= y && a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X) > x)
                        inside = !inside;
                }
        return inside;
    }

    /// <summary>
    /// 黒く塗りつぶしてある机か（柱。番号は数えるが、机はない）。番号は黒い字なので、黒より先に書いてあってもあとに書いてあっても、紙の上では見えない。
    /// 黒の上に、机の白い地が重ねてあれば机。
    /// </summary>
    static Func<Desk, bool> CoversOf(IReadOnlyList<PdfShape> shapes)
    {
        var fills = shapes.Where(IsSolid).ToList(); // 描いた順
        return desk =>
        {
            var over = fills.Where(f => Math.Abs(f.CenterX - desk.X) < (f.Width + desk.Width) / 2 && Math.Abs(f.CenterY - desk.Y) < (f.Height + desk.Height) / 2 && !desk.Drawn.Contains(f)).ToList();
            if (!over.Exists(f => f.Dark))
                return false;
            var hidden = 0;
            for (var i = -2; i <= 2; i++)
                for (var k = -2; k <= 2; k++)
                    if (over.FindLast(f => IsInside(f, desk.X + i * desk.Width * 0.2, desk.Y + k * desk.Height * 0.2)) is { Dark: true })
                        hidden++;
            return hidden >= 15;
        };
    }

    /// <summary>机のほかの絵：黒い壁と柱・色の付いた場所（窓口など）・その上の文字と印。</summary>
    static (List<IReadOnlyList<IReadOnlyList<MapPoint>>> Buildings, List<IReadOnlyList<IReadOnlyList<MapPoint>>> Structures, List<ComikeMapPicture> Pictures) Scenery(List<PdfShape> shapes, List<Desk> desks, MapRect view)
    {
        var near = desks.SelectMany(d => Cells(d.X, d.Y, 1).Select(c => (Cell: c, Desk: d))).ToLookup(d => d.Cell, d => d.Desk);
        var (buildings, structures, pictures) = (new List<IReadOnlyList<IReadOnlyList<MapPoint>>>(), new List<IReadOnlyList<IReadOnlyList<MapPoint>>>(), new List<ComikeMapPicture>());
        var grounds = new List<PdfShape>();
        foreach (var shape in shapes.Where(s => !s.Stroked && view.Contains(s.CenterX, s.CenterY) && Math.Max(s.Width, s.Height) >= 1))
        {
            if (shape.White)
            {
                // 黒い丸の中の人の形など。下の絵を消すために置いた白い四角は、要らない
                if (shape.Curved && Math.Max(shape.Width, shape.Height) <= 30 && grounds.Exists(g => IsInside(g, shape.CenterX, shape.CenterY) || IsInside(g, shape.X + shape.Width / 2, shape.Y + 1)))
                    pictures.Add(new(ComikeMapTone.Ground, Rings(shape)));
                continue;
            }
            // 丸い柱は、色の付いた場所（トイレなど）の外に立っている
            var pillar = IsSolid(shape) && Math.Max(shape.Width, shape.Height) <= 12 && shape.Width / shape.Height is > 0.7 and < 1.4 && !grounds.Exists(g => IsInside(g, shape.CenterX, shape.CenterY));
            if (Math.Max(shape.Width, shape.Height) <= 30 && shape.Dark && !pillar && (shape.Curved || shape.Points > 6 && !IsSolid(shape)))
                pictures.Add(new(ComikeMapTone.Ink, Rings(shape)));
            else if (!shape.Dark)
                structures.Add(Rings(shape));
            else if (IsSolid(shape) || !HugsDesks(shape))
                buildings.Add(Rings(shape));
            else
                continue;
            grounds.Add(shape);
        }
        return (buildings, structures, pictures);

        static IEnumerable<(int, int)> Cells(double x, double y, int around)
        {
            for (var i = -around; i <= around; i++)
                for (var k = -around; k <= around; k++)
                    yield return ((int)Math.Floor(x / 20) + i, (int)Math.Floor(y / 20) + k);
        }

        // 机の枠の線か（点のほとんどが、どれかの机の縁にある）
        bool HugsDesks(PdfShape shape)
        {
            const double Reach = 2.6;
            var points = shape.Rings.SelectMany(r => r).ToList();
            return points.Count(p => near[((int)Math.Floor(p.X / 20), (int)Math.Floor(p.Y / 20))]
                .Any(d => Math.Abs(p.X - d.X) <= d.Width / 2 + Reach && Math.Abs(p.Y - d.Y) <= d.Height / 2 + Reach)) >= points.Count * 0.7;
        }

        // 近すぎる点は省く（字の曲線は点が多い）
        static IReadOnlyList<IReadOnlyList<MapPoint>> Rings(PdfShape shape) => [.. shape.Rings.Select(ring =>
        {
            List<MapPoint> kept = [];
            foreach (var p in ring)
                if (kept.Count == 0 || Math.Abs(p.X - kept[^1].X) + Math.Abs(p.Y - kept[^1].Y) >= 0.35)
                    kept.Add(p);
            return (IReadOnlyList<MapPoint>)kept;
        }).Where(ring => ring.Count > 2)];
    }
}
