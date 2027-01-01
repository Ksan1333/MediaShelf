using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace MediaShelf.Collecting;

/// <summary>PDF の 1 ページに描かれた図形 1 つ（上が小さい y）。</summary>
public sealed class PdfShape
{
    /// <summary>輪（点の列）。曲線は短い線に直してある。</summary>
    public IReadOnlyList<MapPoint[]> Rings { get; }

    /// <summary>線だけで描いた（塗っていない）。</summary>
    public bool Stroked { get; }

    public bool Curved { get; }

    /// <summary>黒に近い（番号・区切り・柱）。</summary>
    public bool Dark { get; }

    /// <summary>白に近い塗り（下の絵を消すために置いた四角など）。</summary>
    public bool White { get; }

    /// <summary>線の太さ。</summary>
    public double Line { get; }

    public double X { get; }
    public double Y { get; }
    public double Width { get; }
    public double Height { get; }
    public double CenterX => X + Width / 2;
    public double CenterY => Y + Height / 2;

    /// <summary>点の数（全部の輪）。</summary>
    public int Points { get; }

    /// <summary>囲まれた広さ（中の輪は引く）。</summary>
    public double Area { get; }

    public PdfShape(IReadOnlyList<MapPoint[]> rings, bool stroked = false, bool curved = false, bool dark = true, bool white = false, double line = 1)
    {
        (Rings, Stroked, Curved, Dark, White, Line) = (rings, stroked, curved, dark, white, line);
        var (x0, y0, x1, y1, area) = (double.MaxValue, double.MaxValue, double.MinValue, double.MinValue, 0.0);
        foreach (var ring in rings)
            for (var i = 0; i < ring.Length; i++)
            {
                var (p, q) = (ring[i], ring[(i + 1) % ring.Length]);
                (x0, y0, x1, y1) = (Math.Min(x0, p.X), Math.Min(y0, p.Y), Math.Max(x1, p.X), Math.Max(y1, p.Y));
                area += p.X * q.Y - q.X * p.Y;
                Points++;
            }
        (X, Y, Width, Height, Area) = (x0, y0, x1 - x0, y1 - y0, Math.Abs(area / 2));
    }

    /// <summary>形だけを替えた写し。</summary>
    public PdfShape With(Func<MapPoint, MapPoint> move) => new([.. Rings.Select(r => r.Select(move).ToArray())], Stroked, Curved, Dark, White, Line);
}

/// <summary>
/// PDF の 1 ページ目の図形を読む（公式の「サークルスペース地図」用。2027-01-01）。文字の情報・写真・影の付け方は見ない。
/// 作り方の違う PDF（暗号化・ほかの圧縮）は読めないと言う。中身のプログラムは動かさない。
/// </summary>
public sealed partial record PdfDrawing(double Width, double Height, IReadOnlyList<PdfShape> Shapes)
{
    /// <summary>広げたあとの大きさの上限（公式の地図は 1 枚 1〜5 MB ほど）。</summary>
    const int Largest = 200 * 1024 * 1024;

    /// <exception cref="FormatException">PDF ではない・読めない形。</exception>
    public static PdfDrawing Read(byte[] bytes)
    {
        try { return new Reader(bytes).Read(); }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IndexOutOfRangeException or InvalidOperationException or OverflowException or KeyNotFoundException)
        {
            throw new FormatException("PDF の中身を読めません。", ex);
        }
    }

    [GeneratedRegex(@"(?<![0-9])([0-9]{1,9})\s+[0-9]{1,5}\s+obj\b")]
    private static partial Regex ObjectStart();

    [GeneratedRegex(@"/Type\s*/Page(?![A-Za-z])")]
    private static partial Regex PageType();

    [GeneratedRegex(@"/Type\s*/ObjStm\b")]
    private static partial Regex PackedType();

    [GeneratedRegex(@"/Contents\s*(\[[^\]]*\]|[0-9]+\s+[0-9]+\s+R)")]
    private static partial Regex Contents();

    [GeneratedRegex(@"([0-9]+)\s+[0-9]+\s+R")]
    private static partial Regex Reference();

    [GeneratedRegex(@"/MediaBox\s*\[([^\]]*)\]")]
    private static partial Regex MediaBox();

    [GeneratedRegex(@"/Length\s+([0-9]+)(?!\s+[0-9]+\s+R)(?![0-9])")]
    private static partial Regex DirectLength();

    [GeneratedRegex(@"/(N|First)\s+([0-9]+)")]
    private static partial Regex PackedHeader();

    sealed class Reader(byte[] bytes)
    {
        readonly string text = Encoding.Latin1.GetString(bytes);

        /// <summary>番号 → 中身の始まる場所。同じ番号が 2 つあれば、あとのもの（書き足した PDF）。</summary>
        readonly Dictionary<int, int> objects = [];

        /// <summary>まとめて圧縮した中に入っている辞書。</summary>
        readonly Dictionary<int, string> packed = [];

        public PdfDrawing Read()
        {
            if (!text.AsSpan(0, Math.Min(text.Length, 1024)).Contains("%PDF-", StringComparison.Ordinal))
                throw new FormatException("PDF ではありません。");
            if (text.Contains("/Encrypt", StringComparison.Ordinal))
                throw new FormatException("鍵の付いた PDF は読めません。");
            foreach (Match m in ObjectStart().Matches(text))
                objects[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)] = m.Index + m.Length;
            var page = objects.OrderBy(o => o.Value).Select(o => Dictionary(o.Value)).FirstOrDefault(IsPage)
                ?? Unpack().FirstOrDefault(IsPage) ?? throw new FormatException("PDF のページが見つかりません。");
            var parts = Reference().Matches(Contents().Match(page).Groups[1].Value).Select(m => Stream(objects[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)])).ToList();
            var box = MediaBox().Match(page) is { Success: true } own ? own : MediaBox().Match(text);
            var size = box.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(n => double.Parse(n, NumberStyles.Float, CultureInfo.InvariantCulture)).ToList();
            if (size.Count != 4)
                throw new FormatException("PDF のページの大きさが分かりません。");
            return new(size[2] - size[0], size[3] - size[1], new PdfPainter(size[0], size[3]).Draw([.. parts.SelectMany(p => p.Append((byte)'\n'))]));
        }

        static bool IsPage(string dictionary) => PageType().IsMatch(dictionary) && Contents().IsMatch(dictionary);

        /// <summary>その番号の辞書（中身の流れの前まで）。</summary>
        string Dictionary(int start)
        {
            var end = text.IndexOf("endobj", start, StringComparison.Ordinal);
            var stream = text.IndexOf("stream", start, StringComparison.Ordinal);
            end = new[] { end, stream }.Where(i => i >= 0).DefaultIfEmpty(text.Length).Min();
            return text[start..end];
        }

        /// <summary>新しい形の PDF は、ページの辞書もまとめて圧縮している。</summary>
        IEnumerable<string> Unpack()
        {
            foreach (var start in objects.Values.Order().ToList())
            {
                var dictionary = Dictionary(start);
                if (!PackedType().IsMatch(dictionary))
                    continue;
                var header = PackedHeader().Matches(dictionary).ToDictionary(m => m.Groups[1].Value, m => int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture));
                var body = Encoding.Latin1.GetString(Stream(start));
                var places = body[..header["First"]].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(header["N"] * 2).Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToList();
                for (var i = 0; i + 1 < places.Count; i += 2)
                    packed[places[i]] = body[(header["First"] + places[i + 1])..(i + 3 < places.Count ? header["First"] + places[i + 3] : body.Length)];
            }
            return packed.Values;
        }

        byte[] Stream(int start)
        {
            var dictionary = Dictionary(start);
            var at = start + dictionary.Length;
            if (string.CompareOrdinal(text, at, "stream", 0, 6) != 0)
                throw new FormatException("PDF の絵の中身が見つかりません。");
            at += 6;
            if (text[at] == '\r') at++;
            if (text[at] == '\n') at++;
            var end = DirectLength().Match(dictionary) is { Success: true } m ? at + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : text.IndexOf("endstream", at, StringComparison.Ordinal);
            if (end < at || end > bytes.Length)
                throw new FormatException("PDF が途中で切れています。");
            if (!dictionary.Contains("/Filter", StringComparison.Ordinal))
                return bytes[at..end];
            if (!dictionary.Contains("/FlateDecode", StringComparison.Ordinal) || dictionary.Contains("/Predictor", StringComparison.Ordinal))
                throw new FormatException("この圧縮の PDF は読めません。");
            using var from = new ZLibStream(new MemoryStream(bytes, at, end - at), CompressionMode.Decompress);
            using var to = new MemoryStream();
            var buffer = new byte[81920];
            for (int read; (read = from.Read(buffer)) > 0;)
            {
                to.Write(buffer, 0, read);
                if (to.Length > Largest)
                    throw new FormatException("PDF が大きすぎます。");
            }
            return to.ToArray();
        }
    }
}

/// <summary>PDF のページの描き方（演算子の並び）をたどって、図形にする。</summary>
sealed class PdfPainter(double left, double top)
{
    readonly record struct Ink(bool Dark, bool White);

    readonly record struct State(double A, double B, double C, double D, double E, double F, Ink Fill, Ink Stroke, double Line);

    static readonly Ink Black = new(true, false);

    readonly List<PdfShape> shapes = [];
    readonly Stack<State> saved = new();
    readonly List<double> numbers = [];
    readonly List<List<MapPoint>> rings = [];
    State now = new(1, 0, 0, 1, 0, 0, Black, Black, 1);
    List<MapPoint>? ring;
    bool curved;
    (double X, double Y) last;

    public IReadOnlyList<PdfShape> Draw(byte[] code)
    {
        for (var i = 0; i < code.Length;)
        {
            var c = (char)code[i];
            if (char.IsAsciiDigit(c) || c is '-' or '+' or '.')
            {
                var (start, dot) = (i++, c == '.');
                while (i < code.Length && (char.IsAsciiDigit((char)code[i]) || code[i] == '.' && !dot))
                    dot |= code[i++] == '.';
                numbers.Add(double.TryParse(code.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : 0);
            }
            else if (char.IsAsciiLetter(c) || c is '\'' or '"' or '*')
            {
                var start = i++;
                while (i < code.Length && ((char)code[i] is '*' or '\'' or '"' || char.IsAsciiLetterOrDigit((char)code[i])))
                    i++;
                var name = Encoding.Latin1.GetString(code, start, i - start);
                Do(name);
                numbers.Clear();
                if (name == "ID")
                    i = EndOfPicture(code, i);
            }
            else if (c == '/')
                i = Skip(code, i + 1, b => !(char.IsWhiteSpace((char)b) || "/[]()<>{}%".Contains((char)b)));
            else if (c == '(')
                i = EndOfText(code, i);
            else if (c == '%')
                i = Skip(code, i, b => b is not ((byte)'\r' or (byte)'\n'));
            else if (c == '<' && i + 1 < code.Length && code[i + 1] != '<')
                i = Skip(code, i, b => b != '>') + 1;
            else
                i++;
        }
        return shapes;
    }

    static int Skip(byte[] code, int i, Func<byte, bool> more)
    {
        while (i < code.Length && more(code[i]))
            i++;
        return i;
    }

    static int EndOfText(byte[] code, int i)
    {
        var depth = 0;
        for (; i < code.Length; i++)
            if (code[i] == '\\') i++;
            else if (code[i] == '(') depth++;
            else if (code[i] == ')' && --depth == 0) return i + 1;
        return i;
    }

    /// <summary>じかに書いた写真（BI … ID 中身 EI）を飛ばす。</summary>
    static int EndOfPicture(byte[] code, int i)
    {
        for (; i + 3 < code.Length; i++)
            if (code[i] is (byte)' ' or (byte)'\n' or (byte)'\r' && code[i + 1] == 'E' && code[i + 2] == 'I' && char.IsWhiteSpace((char)code[i + 3]))
                return i + 3;
        return code.Length;
    }

    /// <summary>後ろから数えた数（足りなければ 0）。</summary>
    double Number(int fromEnd) => numbers.Count >= fromEnd ? numbers[^fromEnd] : 0;

    MapPoint Place(double x, double y) => new(now.A * x + now.C * y + now.E - left, top - (now.B * x + now.D * y + now.F));

    void Do(string name)
    {
        switch (name)
        {
            case "q": saved.Push(now); break;
            case "Q": if (saved.Count > 0) now = saved.Pop(); break;
            case "cm":
                var (a, b, c, d, e, f) = (Number(6), Number(5), Number(4), Number(3), Number(2), Number(1));
                now = now with
                {
                    A = a * now.A + b * now.C, B = a * now.B + b * now.D, C = c * now.A + d * now.C, D = c * now.B + d * now.D,
                    E = e * now.A + f * now.C + now.E, F = e * now.B + f * now.D + now.F,
                };
                break;
            case "w": now = now with { Line = Number(1) }; break;
            case "m": last = (Number(2), Number(1)); rings.Add(ring = [Place(last.X, last.Y)]); break;
            case "l": last = (Number(2), Number(1)); ring?.Add(Place(last.X, last.Y)); break;
            case "c": Curve([Number(6), Number(5), Number(4), Number(3), Number(2), Number(1)], true); break;
            case "v": Curve([last.X, last.Y, Number(4), Number(3), Number(2), Number(1)], false); break;
            case "y": Curve([Number(4), Number(3), Number(2), Number(1), Number(2), Number(1)], false); break;
            case "h": Close(); break;
            case "re":
                var (x, y, w, h) = (Number(4), Number(3), Number(2), Number(1));
                rings.Add(ring = [Place(x, y), Place(x + w, y), Place(x + w, y + h), Place(x, y + h), Place(x, y)]);
                last = (x, y);
                break;
            case "k": now = now with { Fill = Cmyk() }; break;
            case "K": now = now with { Stroke = Cmyk() }; break;
            case "rg": now = now with { Fill = Rgb() }; break;
            case "RG": now = now with { Stroke = Rgb() }; break;
            case "g": now = now with { Fill = Gray() }; break;
            case "G": now = now with { Stroke = Gray() }; break;
            case "sc" or "scn": now = now with { Fill = Special() }; break;
            case "SC" or "SCN": now = now with { Stroke = Special() }; break;
            case "f" or "F" or "f*" or "B" or "B*": Paint(false); break;
            case "b" or "b*": Close(); Paint(false); break;
            case "S": Paint(true); break;
            case "s": Close(); Paint(true); break;
            case "n": Forget(); break;
        }
    }

    Ink Cmyk() => new(Number(1) >= 0.6, Number(1) + Math.Max(Number(4), Math.Max(Number(3), Number(2))) < 0.05);

    Ink Rgb() => new(Math.Max(Number(3), Math.Max(Number(2), Number(1))) < 0.45, Math.Min(Number(3), Math.Min(Number(2), Number(1))) > 0.95);

    /// <summary>特色（1 つの数）は黒とみなす。3 つ・4 つなら RGB・CMYK と同じ読み方。</summary>
    Ink Special() => numbers.Count switch { 3 => Rgb(), 4 => Cmyk(), _ => Black };

    Ink Gray() => new(Number(1) < 0.45, Number(1) > 0.95);

    void Curve(double[] n, bool three)
    {
        if (ring is not null)
            foreach (var u in three ? (double[])[0.33, 0.67, 1] : [1])
            {
                var w = 1 - u;
                ring.Add(Place(w * w * w * last.X + 3 * w * w * u * n[0] + 3 * w * u * u * n[2] + u * u * u * n[4],
                    w * w * w * last.Y + 3 * w * w * u * n[1] + 3 * w * u * u * n[3] + u * u * u * n[5]));
            }
        last = (n[4], n[5]);
        curved = true;
    }

    void Close()
    {
        if (ring is { Count: > 0 })
            ring.Add(ring[0]);
    }

    void Paint(bool stroked)
    {
        if (rings.Count > 0)
        {
            var ink = stroked ? now.Stroke : now.Fill;
            shapes.Add(new([.. rings.Select(r => r.ToArray())], stroked, curved, ink.Dark, ink.White, now.Line * Math.Sqrt(Math.Abs(now.A * now.D - now.B * now.C))));
        }
        Forget();
    }

    void Forget()
    {
        rings.Clear();
        (ring, curved) = (null, false);
    }
}
