using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Services;

/// <summary>
/// WPF で描いたページを、線と字の形のまま PDF に書く（2027-01-01、即売会の印刷用）。画像にするより小さく、拡大しても荒れない。
/// 字は、使った字の形だけを 1 回ずつ入れて使い回す。字体にない字（絵文字など）も、画面と同じ代わりの字体の形になる。
/// </summary>
/// <param name="output">書く先（閉じない）。</param>
internal sealed class DrawingPdf(Stream output)
{
    /// <summary>字の形を入れるときの 1 文字の大きさと、曲線を直線にするときのずれ。</summary>
    private const double Em = 1000, GlyphError = 3;

    /// <summary>図形の曲線を直線にするときのずれ（ポイント）。</summary>
    private const double Error = 0.05;

    private const int JpegQuality = 88;

    private const int Catalog = 1, Tree = 2, Info = 3, Shared = 4;

    private readonly List<long> _offsets = [0, 0, 0, 0, 0]; // 番号 → 位置（0 番は使わない。1〜4 は最後に書く）
    private readonly List<int> _pages = [];
    private readonly Dictionary<(GlyphTypeface Face, ushort Glyph), string?> _glyphs = [];
    private readonly Dictionary<BitmapSource, string> _images = new(ReferenceEqualityComparer.Instance);

    /// <summary>名前と番号（全部のページで使い回す）。</summary>
    private readonly List<(string Name, int Number)> _parts = [];

    private long _position;

    /// <summary>1 ページ足す。</summary>
    /// <param name="page">左上が原点の絵。</param>
    /// <param name="size">紙の大きさ（1/72 インチ）。</param>
    public void AddPage(Drawing page, Size size)
    {
        if (_position == 0)
            Write("%PDF-1.7\n%âãÏÓ\n");
        var content = new StringBuilder($"1 0 0 -1 0 {N(size.Height)} cm\n"); // PDF は左下が原点
        Draw(content, page);
        var drawn = Stream("", Encoding.Latin1.GetBytes(content.ToString()), pack: true);
        _pages.Add(Begin());
        Write($"<</Type/Page/Parent {Tree} 0 R/MediaBox[0 0 {N(size.Width)} {N(size.Height)}]/Resources {Shared} 0 R/Contents {drawn} 0 R>>\nendobj\n");
    }

    /// <summary>目録を書く。1 ページもなければ呼ばない。</summary>
    public void Finish(string title)
    {
        if (_pages.Count == 0)
            throw new InvalidOperationException("PDF に入れるページがありません。");
        Begin(Shared);
        Write($"<</XObject<<{string.Concat(_parts.Select(p => $"/{p.Name} {p.Number} 0 R"))}>>>>\nendobj\n");
        Begin(Catalog);
        Write($"<</Type/Catalog/Pages {Tree} 0 R>>\nendobj\n");
        Begin(Tree);
        Write($"<</Type/Pages/Count {_pages.Count}/Kids[{string.Join(' ', _pages.Select(p => $"{p} 0 R"))}]>>\nendobj\n");
        Begin(Info);
        Write($"<</Title<FEFF{Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes(title))}>/Producer(MediaShelf)>>\nendobj\n");
        var table = _position;
        Write($"xref\n0 {_offsets.Count}\n0000000000 65535 f \n");
        foreach (var offset in _offsets.Skip(1))
            Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<</Size {_offsets.Count}/Root {Catalog} 0 R/Info {Info} 0 R>>\nstartxref\n{table}\n%%EOF\n");
        output.Flush();
    }

    // ───────────── 描く ─────────────

    private void Draw(StringBuilder to, Drawing? drawing)
    {
        switch (drawing)
        {
            case DrawingGroup group:
                to.Append("q\n");
                if (group.Transform?.Value is { IsIdentity: false } m)
                    to.Append($"{N(m.M11)} {N(m.M12)} {N(m.M21)} {N(m.M22)} {N(m.OffsetX)} {N(m.OffsetY)} cm\n");
                if (group.ClipGeometry is { } clip)
                    to.Append(Path(to, clip, Error, false) ? "W* n\n" : "W n\n");
                foreach (var child in group.Children)
                    Draw(to, child);
                to.Append("Q\n");
                break;
            case GeometryDrawing { Geometry: { } geometry } shape when (ColorOf(shape.Brush), ColorOf(shape.Pen?.Brush)) is var (fill, line) && (fill is not null || line is not null):
                if (fill is not null)
                    to.Append($"{fill} rg ");
                if (line is not null)
                    to.Append($"{line} RG {N(shape.Pen!.Thickness)} w {(shape.Pen.StartLineCap == PenLineCap.Round ? 1 : 0)} J {(shape.Pen.LineJoin == PenLineJoin.Round ? 1 : 0)} j ");
                var odd = Path(to, fill is null ? Filled(geometry) : geometry, Error, false);
                to.Append(fill is null ? "S\n" : line is null ? odd ? "f*\n" : "f\n" : odd ? "B*\n" : "B\n");
                break;
            case GlyphRunDrawing { GlyphRun: { } run } text when ColorOf(text.ForegroundBrush) is { } color:
                to.Append($"{color} rg\n");
                var (x, back) = (run.BaselineOrigin.X, (run.BidiLevel & 1) != 0); // 右から左へ書く字
                for (var i = 0; i < run.GlyphIndices.Count; i++)
                {
                    if (back)
                        x -= run.AdvanceWidths[i];
                    var shift = run.GlyphOffsets is { Count: > 0 } offsets ? offsets[i] : default;
                    if (GlyphOf(run.GlyphTypeface, run.GlyphIndices[i]) is { } glyph)
                        to.Append($"q {N(run.FontRenderingEmSize / Em)} 0 0 {N(run.FontRenderingEmSize / Em)} {N(x + shift.X)} {N(run.BaselineOrigin.Y - shift.Y)} cm /{glyph} Do Q\n");
                    if (!back)
                        x += run.AdvanceWidths[i];
                }
                break;
            case ImageDrawing { ImageSource: BitmapSource bitmap, Rect: var r } when !r.IsEmpty:
                to.Append($"q {N(r.Width)} 0 0 {N(-r.Height)} {N(r.X)} {N(r.Bottom)} cm /{ImageOf(bitmap)} Do Q\n");
                break;
        }
    }

    /// <summary>塗らない線も直線に直せるように、塗る形にした写し（塗らないままだと、<see cref="Geometry.GetFlattenedPathGeometry(double, ToleranceType)"/> が捨てる）。</summary>
    private static PathGeometry Filled(Geometry geometry)
    {
        var path = PathGeometry.CreateFromGeometry(geometry);
        foreach (var figure in path.Figures)
            figure.IsFilled = true;
        return path;
    }

    /// <summary>形の線を書く。塗り方が「重なった所は抜く」なら true。</summary>
    /// <param name="whole">座標を整数にする（字の形。1 文字が 1000 なので十分）。</param>
    private static bool Path(StringBuilder to, Geometry geometry, double error, bool whole)
    {
        var flat = geometry.GetFlattenedPathGeometry(error, ToleranceType.Absolute);
        foreach (var figure in flat.Figures)
        {
            Point(figure.StartPoint, 'm');
            foreach (var segment in figure.Segments)
                foreach (var point in segment switch { PolyLineSegment many => many.Points.AsEnumerable(), LineSegment one => [one.Point], _ => [] })
                    Point(point, 'l');
            if (figure.IsClosed)
                to.Append("h\n");
        }
        return flat.FillRule == FillRule.EvenOdd;

        void Point(Point p, char what) => to.Append(whole ? $"{Math.Round(p.X):0} {Math.Round(p.Y):0} {what}\n" : $"{N(p.X)} {N(p.Y)} {what}\n");
    }

    /// <summary>「赤 緑 青」（塗らないなら null）。透けた色は、白い紙に重ねた色にする。</summary>
    private static string? ColorOf(Brush? brush)
    {
        if (brush is not SolidColorBrush { Color: { A: > 0 } c })
            return null;
        double On(byte v) => (v * c.A + 255.0 * (255 - c.A)) / 255 / 255;
        return $"{N(On(c.R))} {N(On(c.G))} {N(On(c.B))}";
    }

    /// <summary>字の形（空白など、何も描かない字は null）。</summary>
    private string? GlyphOf(GlyphTypeface face, ushort glyph)
    {
        if (_glyphs.TryGetValue((face, glyph), out var known))
            return known;
        var path = new StringBuilder();
        var odd = Path(path, face.GetGlyphOutline(glyph, Em, Em), GlyphError, true);
        if (path.Length == 0)
            return _glyphs[(face, glyph)] = null;
        path.Append(odd ? "f*" : "f");
        return _glyphs[(face, glyph)] = Keep($"G{_glyphs.Count}", Stream("/Type/XObject/Subtype/Form/BBox[-2000 -2000 4000 4000]", Encoding.Latin1.GetBytes(path.ToString()), pack: true));
    }

    private string ImageOf(BitmapSource bitmap)
    {
        if (_images.TryGetValue(bitmap, out var known))
            return known;
        using var jpeg = new MemoryStream();
        var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0)));
        encoder.Save(jpeg);
        return _images[bitmap] = Keep($"I{_images.Count}",
            Stream($"/Type/XObject/Subtype/Image/Width {bitmap.PixelWidth}/Height {bitmap.PixelHeight}/BitsPerComponent 8/ColorSpace/DeviceRGB/Filter/DCTDecode", jpeg.ToArray(), pack: false));
    }

    private string Keep(string name, int number)
    {
        _parts.Add((name, number));
        return name;
    }

    // ───────────── 書く ─────────────

    private int Stream(string kind, byte[] data, bool pack)
    {
        if (pack)
        {
            using var packed = new MemoryStream();
            using (var zlib = new ZLibStream(packed, CompressionLevel.SmallestSize, leaveOpen: true))
                zlib.Write(data);
            data = packed.ToArray();
        }
        var number = Begin();
        Write($"<<{kind}{(pack ? "/Filter/FlateDecode" : "")}/Length {data.Length}>>stream\n");
        Write(data);
        Write("\nendstream\nendobj\n");
        return number;
    }

    private int Begin()
    {
        _offsets.Add(0);
        return Begin(_offsets.Count - 1);
    }

    private int Begin(int number)
    {
        _offsets[number] = _position;
        Write($"{number} 0 obj\n");
        return number;
    }

    private void Write(string text) => Write(Encoding.Latin1.GetBytes(text));

    private void Write(byte[] bytes)
    {
        output.Write(bytes);
        _position += bytes.Length;
    }

    private static string N(double value) => value.ToString("0.#####", CultureInfo.InvariantCulture) is var text && text == "-0" ? "0" : text;
}
