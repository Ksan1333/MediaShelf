using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace MediaShelf.Collecting.Tests;

/// <summary>
/// 公式の「サークルスペース地図」と同じ描き方（字も机も線の図。文字の情報なし）の、架空のホールの PDF を作る。本物の図は入れない（公開のリポジトリのため）。
/// 座標は図の向き（上が小さい y）で、書くときに PDF の向き（下が小さい y）へ直す。
/// </summary>
sealed class FakeHallMap
{
    /// <summary>机の枠の描き方（回とホールで違う）。</summary>
    public enum Frame { Lines, Bars, Boxes }

    public const double Width = 700, Height = 520, DeskWidth = 12, DeskHeight = 8.6;

    readonly StringBuilder code = new();

    public Frame Frames { get; init; } = Frame.Lines;

    public void Ink(double black, double blue = 0) => code.Append(CultureInfo.InvariantCulture, $"{blue} {blue / 2} 0 {black} k {blue} {blue / 2} 0 {black} K\n");

    string P(double x, double y) => string.Create(CultureInfo.InvariantCulture, $"{x:0.###} {Height - y:0.###}");

    public void Fill(params IEnumerable<(double X, double Y)[]> rings)
    {
        foreach (var ring in rings)
            code.Append(string.Join("", ring.Select((p, i) => P(p.X, p.Y) + (i == 0 ? " m " : " l ")))).Append("h ");
        code.Append("f\n");
    }

    public void Box(double x, double y, double w, double h) => Fill([(x, y), (x + w, y), (x + w, y + h), (x, y + h)]);

    void Line((double X, double Y) a, (double X, double Y) b) => code.Append(CultureInfo.InvariantCulture, $"0.25 w {P(a.X, a.Y)} m {P(b.X, b.Y)} l S\n");

    // ───────────── 字 ─────────────

    /// <summary>手書き風の数字の、画の通る点（4×6 の升）。</summary>
    static readonly (double X, double Y)[][] Digits =
    [
        [(1, 0), (3, 0), (4, 2), (4, 4), (3, 6), (1, 6), (0, 4), (0, 2), (1, 0)],
        [(1.4, 0.8), (2, 0), (2, 6)],
        [(0, 1), (1, 0), (3, 0), (4, 1), (4, 2), (0, 6), (4, 6)],
        [(0, 0), (4, 0), (2, 2), (4, 3.5), (4, 5), (3, 6), (1, 6), (0, 5)],
        [(3, 6), (3, 0), (0, 4), (4.4, 4)],
        [(4, 0), (1, 0), (0.5, 2.5), (3, 2.5), (4, 3.5), (4, 5), (3, 6), (0, 6)],
        [(3, 0), (1, 2), (0, 4), (1, 6), (3, 6), (4, 4.5), (3, 3), (0.5, 3.5)],
        [(0, 0), (4, 0), (1.5, 6)],
        [(2, 3), (0.5, 1.5), (1, 0), (3, 0), (3.5, 1.5), (2, 3), (0, 4.5), (1, 6), (3, 6), (4, 4.5), (2, 3)],
        [(4, 1.5), (3, 3), (1, 3), (0, 1.5), (1, 0), (3, 0), (4, 1.5), (3.5, 4), (2, 6)],
    ];

    /// <summary>真ん中を (x, y) にして番号を書く（<paramref name="turn"/> はラジアン）。</summary>
    public void Number(int number, double x, double y, double turn = 0)
    {
        const double Scale = 0.8, Gap = 1.2;
        var text = number.ToString(CultureInfo.InvariantCulture);
        double Wide(char c) => c == '1' ? 0.6 : 4;
        var at = -(text.Sum(Wide) + Gap * (text.Length - 1)) / 2;
        foreach (var c in text)
        {
            var left = c == '1' ? 1.4 : 0;
            var points = Digits[c - '0'].Select(p => ((p.X - left + at) * Scale, (p.Y - 3) * Scale)).ToList();
            Fill(points.Zip(points.Skip(1), (a, b) => Stroke(a, b, 0.45)).Select(q => q.Select(p => Turn(p, turn)).Select(p => (p.X + x, p.Y + y)).ToArray()));
            at += Wide(c) + Gap;
        }
    }

    /// <summary>線 1 本を、太さのある四角にする。</summary>
    static (double X, double Y)[] Stroke((double X, double Y) a, (double X, double Y) b, double half)
    {
        var (dx, dy) = (b.X - a.X, b.Y - a.Y);
        var length = Math.Sqrt(dx * dx + dy * dy);
        var (nx, ny) = (-dy / length * half, dx / length * half);
        return [(a.X + nx, a.Y + ny), (b.X + nx, b.Y + ny), (b.X - nx, b.Y - ny), (a.X - nx, a.Y - ny)];
    }

    static (double X, double Y) Turn((double X, double Y) p, double t) => (p.X * Math.Cos(t) - p.Y * Math.Sin(t), p.X * Math.Sin(t) + p.Y * Math.Cos(t));

    /// <summary>ブロックの字の代わりの、架空の印（字ごとに違う 5×5 の升）。</summary>
    static IEnumerable<(double X, double Y)[]> Sign(char letter, double size)
    {
        var random = new Random(letter);
        var cell = size / 5;
        foreach (var i in Enumerable.Range(0, 25).Where(i => i % 6 == 0 || random.Next(2) == 0)) // 斜めの 1 列は、いつも塗る（大きさをそろえるため）
            yield return [(i % 5 * cell, i / 5 * cell), ((i % 5 + 0.96) * cell, i / 5 * cell), ((i % 5 + 0.96) * cell, (i / 5 + 0.96) * cell), (i % 5 * cell, (i / 5 + 0.96) * cell)];
    }

    /// <summary>読み手に渡す、字の見本。</summary>
    public static IReadOnlyList<MapLetter> Letters { get; } =
        [.. ComikeMapReader.Letters.Select(c => new MapLetter(c, [.. Sign(c, 100).Select(r => r.Select(p => new MapPoint(p.X, p.Y)).ToArray())]))];

    public void Letter(char letter, double x, double y, double size = 10) => Fill(Sign(letter, size).Select(r => r.Select(p => (p.X + x - size / 2, p.Y + y - size / 2)).ToArray()));

    // ───────────── 机 ─────────────

    /// <summary>真ん中を (x, y) にして、番号の入った机を描く。</summary>
    public void Desk(int number, double x, double y, double width = DeskWidth, double height = DeskHeight, double turn = 0, double digits = 0)
    {
        (double X, double Y)[] corners = [.. new[] { (-width / 2, -height / 2), (width / 2, -height / 2), (width / 2, height / 2), (-width / 2, height / 2) }.Select(p => Turn(p, turn)).Select(p => (p.X + x, p.Y + y))];
        Ink(0.8);
        for (var i = 0; i < 4; i++)
            if (Frames == Frame.Lines || turn != 0)
                Line(corners[i], corners[(i + 1) % 4]);
            else if (Frames == Frame.Bars)
                Fill(Stroke(corners[i], corners[(i + 1) % 4], 0.2));
        if (Frames == Frame.Boxes && turn == 0)
        {
            code.Append(CultureInfo.InvariantCulture, $"0.5 w {P(x - width / 2, y + height / 2)} {width} {height} re S\n");
            code.Append(CultureInfo.InvariantCulture, $"0.25 w {P(x - width / 2 + 0.4, y + height / 2 - 0.4)} {width - 0.8} {height - 0.8} re S\n");
        }
        Number(number, x, y, turn + digits);
    }

    /// <summary>縦の島 1 つ。1 は右下の角で、右の列を上がり、左の列を下がる。<paramref name="rows"/> は、上からのまとまりごとの行の数。</summary>
    /// <param name="seam">左右の列の境。</param>
    /// <param name="top">いちばん上の机の上の縁。</param>
    public void Island(char letter, double seam, double top, params int[] rows) => Island(letter, 0, seam, top, rows);

    /// <summary>分かれた島の続き（字は書いていない）。<paramref name="before"/> は、前の島までの机の数。</summary>
    public void IslandRest(int before, double seam, double top, params int[] rows) => Island(null, before, seam, top, rows);

    void Island(char? letter, int before, double seam, double top, int[] rows)
    {
        const double Aisle = 16;
        var (all, at, y) = (rows.Sum(), 0, top);
        for (var g = 0; g < rows.Length; g++)
        {
            for (var i = 0; i < rows[g]; i++, at++, y += DeskHeight)
            {
                Desk(before + all - at, seam + DeskWidth / 2, y + DeskHeight / 2);
                Desk(before + all + 1 + at, seam - DeskWidth / 2, y + DeskHeight / 2);
            }
            if (g == 0 && letter is { } sign)
                Letter(sign, seam, y + Aisle / 2);
            y += Aisle;
        }
    }

    // ───────────── PDF ─────────────

    /// <param name="packed">ページの辞書も圧縮した、新しい形の PDF にする。</param>
    public byte[] ToPdf(bool packed = false)
    {
        var file = new MemoryStream();
        void Write(string text) => file.Write(Encoding.Latin1.GetBytes(text));
        void Stream(int id, string dictionary, byte[] body)
        {
            var zipped = new MemoryStream();
            using (var zip = new ZLibStream(zipped, CompressionLevel.Fastest, leaveOpen: true))
                zip.Write(body);
            Write($"{id} 0 obj\n<<{dictionary}/Filter/FlateDecode/Length {zipped.Length}>>stream\r\n");
            file.Write(zipped.ToArray());
            Write("\nendstream\nendobj\n");
        }
        var page = string.Create(CultureInfo.InvariantCulture, $"<</Type/Page/Parent 2 0 R/MediaBox[0 0 {Width} {Height}]/Contents 4 0 R>>");
        const string Pages = "<</Type/Pages/Kids[3 0 R]/Count 1>>";
        Write(packed ? "%PDF-1.5\n" : "%PDF-1.4\n");
        Write("1 0 obj\n<</Type/Catalog/Pages 2 0 R>>\nendobj\n");
        if (packed)
        {
            var header = $"2 0 3 {Pages.Length + 1} ";
            Stream(5, $"/Type/ObjStm/N 2/First {header.Length}", Encoding.Latin1.GetBytes(header + Pages + " " + page));
        }
        else
            Write($"2 0 obj\n{Pages}\nendobj\n3 0 obj\n{page}\nendobj\n");
        Stream(4, "", Encoding.Latin1.GetBytes(code.ToString()));
        Write("trailer<</Root 1 0 R>>\n%%EOF");
        return file.ToArray();
    }

    public ComikeMapDraft Read() => ComikeMapReader.Read(PdfDrawing.Read(ToPdf()), Letters);
}
