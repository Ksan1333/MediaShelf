namespace MediaShelf.Collecting;

/// <summary>配置図の番号やブロックの字を、小さな升に縮めたもの（形を比べるため。升の値は、塗られている割合）。</summary>
sealed class MapPicture
{
    readonly float[] cells;

    /// <summary>縮める前の範囲。</summary>
    public MapRect Box { get; }

    /// <summary>幅 ÷ 高さ。</summary>
    public double Aspect => Box.Width / Box.Height;

    MapPicture(float[] cells, MapRect box) => (this.cells, Box) = (cells, box);

    /// <summary>図形を、縦 <paramref name="rows"/>・横 <paramref name="columns"/> の升に縮める。図形は重ねて塗る。</summary>
    /// <param name="narrowest">高さに対する幅の下限。細い字（1）を横に引き伸ばさず、左右を空けるため。</param>
    public static MapPicture Of(IReadOnlyList<PdfShape> shapes, int rows, int columns, double narrowest = 0)
    {
        var (x0, y0) = (shapes.Min(s => s.X), shapes.Min(s => s.Y));
        var (own, height) = (Math.Max(0.1, shapes.Max(s => s.X + s.Width) - x0), Math.Max(0.1, shapes.Max(s => s.Y + s.Height) - y0));
        var box = new MapRect(x0, y0, own, height);
        var width = Math.Max(own, narrowest * height);
        x0 -= (width - own) / 2;
        var (fineRows, fine) = (rows * 3, columns * 3);
        var (cells, row, cuts) = (new float[rows * columns], new bool[fine], new List<double>());
        for (var j = 0; j < fineRows; j++)
        {
            var y = y0 + (j + 0.5) * height / fineRows;
            Array.Clear(row);
            foreach (var shape in shapes)
                if (shape.Stroked)
                    Trace(shape, y);
                else
                    Fill(shape, y);
            for (var c = 0; c < fine; c++)
                if (row[c])
                    cells[j / 3 * columns + c / 3] += 1 / 9f;
        }
        return new(cells, box);

        double At(int c) => x0 + (c + 0.5) * width / fine;

        int First(double x) => Math.Max(0, (int)Math.Ceiling((x - x0) / width * fine - 0.5));

        // 塗り：その高さで輪と交わる所を並べ、1 つおきに塗る
        void Fill(PdfShape shape, double y)
        {
            cuts.Clear();
            foreach (var ring in shape.Rings)
                for (var i = 0; i < ring.Length; i++)
                {
                    var (a, b) = (ring[i], ring[(i + 1) % ring.Length]);
                    if (a.Y <= y != b.Y <= y)
                        cuts.Add(a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X));
                }
            cuts.Sort();
            for (var k = 0; k + 1 < cuts.Count; k += 2)
                for (var c = First(cuts[k]); c < fine && At(c) <= cuts[k + 1]; c++)
                    row[c] = true;
        }

        // 線：太さの半分より近い升を塗る
        void Trace(PdfShape shape, double y)
        {
            var r = Math.Max(shape.Line / 2, 0.25);
            foreach (var ring in shape.Rings)
                for (var i = 1; i < ring.Length; i++)
                {
                    var (a, b) = (ring[i - 1], ring[i]);
                    if (y < Math.Min(a.Y, b.Y) - r || y > Math.Max(a.Y, b.Y) + r)
                        continue;
                    var (dx, dy) = (b.X - a.X, b.Y - a.Y);
                    var length = dx * dx + dy * dy;
                    for (var c = First(Math.Min(a.X, b.X) - r); c < fine && At(c) <= Math.Max(a.X, b.X) + r; c++)
                    {
                        var x = At(c);
                        var t = length > 0 ? Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / length, 0, 1) : 0;
                        if (Square(x - a.X - t * dx) + Square(y - a.Y - t * dy) <= r * r)
                            row[c] = true;
                    }
                }
        }
    }

    static double Square(double v) => v * v;

    /// <summary>傾いた字（手書き風の斜体）を立ててから、24×16 の升に縮める。</summary>
    public static MapPicture Upright(IReadOnlyList<PdfShape> shapes)
    {
        const int Rows = 48, Columns = 32;
        var rough = Of(shapes, Rows, Columns);
        var (n, mx, my) = (0.0, 0.0, 0.0);
        for (var i = 0; i < rough.cells.Length; i++)
            (n, mx, my) = (n + rough.cells[i], mx + rough.cells[i] * X(i), my + rough.cells[i] * Y(i));
        if (n <= 0)
            return Of(shapes, 24, 16, 0.5);
        (mx, my) = (mx / n, my / n);
        var (across, down) = (0.0, 0.0);
        for (var i = 0; i < rough.cells.Length; i++)
            (across, down) = (across + rough.cells[i] * (X(i) - mx) * (Y(i) - my), down + rough.cells[i] * Square(Y(i) - my));
        var lean = down > 0 ? Math.Clamp(across / down, -0.6, 0.6) : 0;
        var middle = rough.Box.Y + my;
        return Of([.. shapes.Select(s => s.With(p => new(p.X - lean * (p.Y - middle), p.Y)))], 24, 16, 0.5);

        double X(int i) => (i % Columns + 0.5) * rough.Box.Width / Columns;

        double Y(int i) => (i / Columns + 0.5) * rough.Box.Height / Rows;
    }

    /// <summary>形の違い（0 は同じ、1 は重なりなし）。</summary>
    public double Apart(MapPicture other)
    {
        var (off, all) = (0.0, 0.0);
        for (var i = 0; i < cells.Length; i++)
        {
            off += Math.Abs(cells[i] - other.cells[i]);
            all += Math.Max(cells[i], other.cells[i]);
        }
        return all > 0 ? off / all : 1;
    }

    /// <summary>形の違いに、縦横の比の違いを足したもの。</summary>
    public double Unlike(MapPicture other) => Apart(other) + Math.Abs(Aspect - other.Aspect) * 0.3;
}
