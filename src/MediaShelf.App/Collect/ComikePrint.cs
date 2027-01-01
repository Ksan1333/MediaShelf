using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>印刷するサークル 1 つ。</summary>
/// <param name="Number">回る順（地図のないホールは null）。</param>
internal sealed record ComikePrintRow(int? Number, ComikeCircle Circle, ComikePriority Priority, string Memo);

/// <summary>印刷するホール 1 つ。</summary>
/// <param name="Map">配置図（なければ null。番号から描いた地図は、本当の並びではないので渡さない）。</param>
/// <param name="Way">前のホールからの通り方のメモ（なければ空）。</param>
internal sealed record ComikePrintHall(int Day, string DayText, string Hall, ComikeMap? Map, ComikeRouted Route, MapPoint? Start, MapPoint? Goal, string Way, IReadOnlyList<ComikePrintRow> Rows);

/// <summary>
/// 回る順の印刷（A4 の PDF。スマホの電池が切れたとき用。2027-01-01 ユーザー希望。docs/design/features/event-route.md の段 5）。
/// ホールごとに、上に地図（回る順の番号と道）、下に順番の表。最後に会場の地図の絵。白黒で刷っても読めるように、印は濃さでも分ける。
/// </summary>
internal static class ComikePrint
{
    /// <summary>A4 と余白（1/72 インチ）。</summary>
    public static readonly Size Paper = new(595.28, 841.89);
    const double Left = 34, Top = 30, Bottom = 34, MapHeight = 310;
    static readonly double Wide = Paper.Width - Left * 2;

    /// <summary>表の欄の左端（回った印・順・場所・印・名前・メモ）。</summary>
    const double Box = Left, Order = Left + 14, Place = Left + 42, Mark = Left + 92, Name = Left + 108, Memo = Left + 312;

    static readonly CultureInfo Japanese = CultureInfo.GetCultureInfo("ja-JP");
    static readonly FontFamily Font = new("Yu Gothic UI, Meiryo, MS Gothic");
    static readonly Typeface Normal = new(Font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), Bold = new(Font, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);
    static readonly Brush Ink = Gray(0x18), Soft = Gray(0x66), Rule = Gray(0xC8), RouteInk = Frozen(Color.FromRgb(0xE0, 0x31, 0x5B));

    static SolidColorBrush Gray(byte v) => Frozen(Color.FromRgb(v, v, v));

    static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    static Pen Line(Brush brush, double width)
    {
        var pen = new Pen(brush, width) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    /// <summary>PDF に書く。</summary>
    public static void Save(string path, string title, IReadOnlyList<ComikePrintHall> halls, IReadOnlyList<ComikeVenuePicture> venue, DateTime now)
    {
        using (var file = File.Create(path + ".new"))
        {
            var pdf = new DrawingPdf(file);
            foreach (var page in Pages(title, halls, venue, now))
                pdf.AddPage(page, Paper);
            pdf.Finish(title);
        }
        File.Move(path + ".new", path, overwrite: true);
    }

    /// <summary>1 枚ずつの絵（画面にも描ける）。</summary>
    public static IReadOnlyList<DrawingGroup> Pages(string title, IReadOnlyList<ComikePrintHall> halls, IReadOnlyList<ComikeVenuePicture> venue, DateTime now)
    {
        var pages = new List<DrawingGroup>();
        foreach (var hall in halls)
        {
            var (done, first) = (0, true);
            while (first || done < hall.Rows.Count)
            {
                var page = new DrawingGroup();
                using (var dc = page.Open())
                    done = DrawHall(dc, title, hall, done, first);
                pages.Add(page);
                first = false;
            }
        }
        foreach (var picture in venue)
            if (ComikeCuts.Load(picture.Path, 0) is BitmapSource image)
            {
                var page = new DrawingGroup();
                using (var dc = page.Open())
                    DrawVenue(dc, title, picture, image);
                pages.Add(page);
            }
        foreach (var (page, i) in pages.Select((p, i) => (p, i)))
            using (var dc = page.Append())
            {
                var number = Text($"{i + 1} / {pages.Count}", 8, Soft);
                dc.DrawText(number, new Point(Paper.Width - Left - number.Width, Paper.Height - Bottom + 8));
                dc.DrawText(Text($"{now.ToString("M/d H:mm", CultureInfo.InvariantCulture)} に作成。混雑や通行止めは分からないので、道は目安です", 8, Soft), new Point(Left, Paper.Height - Bottom + 8));
            }
        return pages;
    }

    static FormattedText Text(string text, double size, Brush brush, bool bold = false, double width = 0, int lines = 1)
    {
        var made = new FormattedText(text, Japanese, FlowDirection.LeftToRight, bold ? Bold : Normal, size, brush, 1);
        if (width > 0)
            (made.MaxTextWidth, made.MaxLineCount, made.Trimming) = (width, lines, TextTrimming.CharacterEllipsis);
        return made;
    }

    /// <summary>1 枚に入るだけ描き、描き終えた行の数を返す。</summary>
    static int DrawHall(DrawingContext dc, string title, ComikePrintHall hall, int done, bool first)
    {
        var note = Text($"{hall.Rows.Count:N0} サークル" + (hall.Route.Meters > 0 ? $"・約 {Math.Round(hall.Route.Meters / 10.0) * 10:N0} m" : ""), 9, Soft);
        dc.DrawText(note, new Point(Paper.Width - Left - note.Width, Top + 5));
        var head = Text(string.Join("　", new[] { title, hall.DayText, hall.Hall + (first ? "" : "（続き）") }.Where(t => t.Length > 0)), 14, Ink, bold: true, Wide - note.Width - 12);
        dc.DrawText(head, new Point(Left, Top));
        var y = Top + head.Height + 4;
        if (first && hall.Way.Length > 0)
        {
            var way = Text(hall.Way, 9, Ink, width: Wide, lines: 2);
            dc.DrawText(way, new Point(Left, y));
            y += way.Height + 4;
        }
        if (first && hall.Map is { } map)
            y = DrawMap(dc, hall, map, y + 2) + 8;

        foreach (var (text, x) in new[] { ("順", Order), ("場所", Place), ("サークル", Name), ("メモ", Memo) })
            dc.DrawText(Text(text, 7.5, Soft), new Point(x, y));
        y += 12;
        for (; done < hall.Rows.Count; done++)
        {
            var row = hall.Rows[done];
            var name = Text(row.Circle.Name + (row.Circle.Author.Length > 0 ? "　" + row.Circle.Author : ""), 9.5, Ink, width: Memo - Name - 8);
            name.SetFontTypeface(Bold, 0, row.Circle.Name.Length);
            if (row.Circle.Author.Length > 0)
            {
                name.SetFontSize(8, row.Circle.Name.Length, row.Circle.Author.Length + 1);
                name.SetForegroundBrush(Soft, row.Circle.Name.Length, row.Circle.Author.Length + 1);
            }
            var memo = Text(string.Join("　", row.Memo.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), 8.5, Ink, width: Left + Wide - Memo, lines: 4);
            var height = Math.Max(16, Math.Max(name.Height, row.Memo.Length > 0 ? memo.Height : 0) + 4);
            if (y + height > Paper.Height - Bottom && (done > 0 || !first))
                break; // 次の紙へ（長い 1 行だけは、はみ出しても描く）
            dc.DrawLine(Line(Rule, 0.4), new Point(Left, y), new Point(Left + Wide, y));
            var line = y + 2;
            dc.DrawRectangle(null, Line(Soft, 0.6), new Rect(Box + 0.5, line + 2, 8, 8));
            if (row.Number is { } number)
            {
                var order = Text($"{number}", 10, Ink, bold: true);
                dc.DrawText(order, new Point(Order + 20 - order.Width, line - 0.5));
            }
            dc.DrawText(Text(row.Circle.Place, 9.5, Ink, bold: true, Mark - Place - 2), new Point(Place, line));
            dc.DrawText(Text(Comike.MarkOf(row.Priority), 9.5, Ink), new Point(Mark, line));
            dc.DrawText(name, new Point(Name, line));
            if (row.Memo.Length > 0)
                dc.DrawText(memo, new Point(Memo, line + 0.5));
            y += height;
        }
        return done;
    }

    /// <summary>机のある所だけを、紙の幅いっぱいに描く。描いた下の端を返す。</summary>
    static double DrawMap(DrawingContext dc, ComikePrintHall hall, ComikeMap map, double top)
    {
        var desks = map.Desks.Where(d => d.IsOn(hall.Day)).ToList();
        var seen = Rect.Empty;
        foreach (var r in desks.Select(d => d.Rect))
            seen.Union(new Rect(r.X, r.Y, r.Width, r.Height));
        foreach (var p in new[] { hall.Start, hall.Goal }.OfType<MapPoint>().Concat(hall.Route.Legs.SelectMany(l => l.Path)))
            seen.Union(new Point(p.X, p.Y));
        seen.Inflate(map.DeskSize * 1.5, map.DeskSize * 1.5);
        var scale = Math.Min(Wide / seen.Width, MapHeight / seen.Height);
        var frame = new Rect(Left, top, Wide, seen.Height * scale);
        var (ox, oy) = (Left + (Wide - seen.Width * scale) / 2 - seen.X * scale, top - seen.Y * scale);
        Point On(MapPoint p) => new(p.X * scale + ox, p.Y * scale + oy);

        dc.PushClip(new RectangleGeometry(frame));
        dc.PushTransform(new MatrixTransform(scale, 0, 0, scale, ox, oy));
        var px = 1 / scale;
        foreach (var shape in map.Structures)
            dc.DrawGeometry(Gray(0xF0), null, Polygon(shape));
        foreach (var shape in map.Buildings)
            dc.DrawGeometry(Gray(0xC4), null, Polygon(shape));
        foreach (var line in map.Lines.Where(l => l.Points.Count > 1))
            dc.DrawGeometry(null, Line(Gray(0xBE), line.Width), Polygon([line.Points], closed: false));
        foreach (var picture in map.Pictures)
            dc.DrawGeometry(picture.Tone == ComikeMapTone.Ground ? Brushes.White : Gray(0x9A), null, Polygon(picture.Rings));
        var (thin, wanted) = (Line(Gray(0xA4), 0.35 * px), hall.Rows.ToLookup(r => r.Circle.Place));
        foreach (var d in desks)
            dc.DrawRectangle(d.Wall ? Gray(0xF2) : Brushes.White, thin, new Rect(d.Rect.X, d.Rect.Y, d.Rect.Width, d.Rect.Height));
        foreach (var row in wanted.Select(g => g.First()))
            if (ComikePlace.Parse(row.Circle.Place) is { } at && map.Find(at, hall.Day) is { } r)
                dc.DrawRectangle(Tone(row.Priority), thin, new Rect(r.X, r.Y, r.Width, r.Height));
        foreach (var label in map.Labels.Where(l => desks.Exists(d => d.Block == l.Text)))
        {
            var text = Text(label.Text, Math.Clamp(label.Size, 7 * px, 13 * px), Gray(0x80), bold: true);
            dc.DrawText(text, new Point(label.Center.X - text.Width / 2, label.Center.Y - text.Height / 2));
        }
        dc.Pop();

        foreach (var leg in hall.Route.Legs.Append(hall.Route.Goal).OfType<ComikeLeg>().Where(l => l.Path.Count > 1))
            dc.DrawGeometry(null, Line(RouteInk, 1.1), Polygon([leg.Path.Select(On).Select(p => new MapPoint(p.X, p.Y)).ToList()], closed: false));
        var taken = new List<Point>();
        foreach (var (point, text) in new[] { (hall.Start, "始"), (hall.Goal, "終") })
            if (point is { } p)
            {
                var at = On(p);
                dc.DrawRoundedRectangle(RouteInk, null, new Rect(at.X - 6, at.Y - 6, 12, 12), 2, 2);
                Center(dc, Text(text, 8, Brushes.White, bold: true), at);
                taken.Add(at);
            }
        foreach (var row in hall.Rows.Where(r => r.Number is not null))
            if (ComikePlace.Parse(row.Circle.Place) is { } place && map.Find(place, hall.Day) is { } r)
                Badge(dc, row, On(r.Center), taken, frame);
        dc.Pop();
        dc.DrawRectangle(null, Line(Rule, 0.5), frame);
        return frame.Bottom;
    }

    /// <summary>印の濃さ（白黒で刷っても分かるように）。</summary>
    static SolidColorBrush Tone(ComikePriority priority) => priority switch { ComikePriority.Must => Gray(0x20), ComikePriority.Want => Gray(0x80), _ => Gray(0xD0) };

    /// <summary>回る順の番号の丸。ほかの丸と重なるなら、空いた所へずらして線でつなぐ。</summary>
    static void Badge(DrawingContext dc, ComikePrintRow row, Point desk, List<Point> taken, Rect frame)
    {
        const double radius = 5.4;
        var at = Places(desk).Where(p => frame.Contains(p) && taken.TrueForAll(t => (t - p).Length >= radius * 2 + 0.6)).Append(desk).First(); // どこも空いていなければ、重ねる
        taken.Add(at);
        if (at != desk)
            dc.DrawLine(Line(Ink, 0.6), desk, at);
        var dark = row.Priority is ComikePriority.Must or ComikePriority.Want;
        dc.DrawEllipse(dark ? Tone(row.Priority) : Brushes.White, Line(dark ? Brushes.White : Ink, 0.7), at, radius, radius);
        Center(dc, Text($"{row.Number}", row.Number > 99 ? 5 : 6.8, dark ? Brushes.White : Ink, bold: true), at);

        static IEnumerable<Point> Places(Point from)
        {
            yield return from;
            foreach (var far in new[] { 11.5, 15, 20, 26, 34, 44, 60 })
                for (var i = 0; i < 12; i++)
                    yield return from + new Vector(Math.Cos(i * Math.PI / 6) * far, Math.Sin(i * Math.PI / 6) * far);
        }
    }

    static void Center(DrawingContext dc, FormattedText text, Point at) => dc.DrawText(text, new Point(at.X - text.Width / 2, at.Y - text.Height / 2));

    static StreamGeometry Polygon(IReadOnlyList<IReadOnlyList<MapPoint>> rings, bool closed = true)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var g = geometry.Open())
            foreach (var ring in rings.Where(r => r.Count > 1))
            {
                g.BeginFigure(new Point(ring[0].X, ring[0].Y), isFilled: closed, isClosed: closed);
                g.PolyLineTo([.. ring.Skip(1).Select(p => new Point(p.X, p.Y))], isStroked: true, isSmoothJoin: true);
            }
        geometry.Freeze();
        return geometry;
    }

    static void DrawVenue(DrawingContext dc, string title, ComikeVenuePicture picture, BitmapSource image)
    {
        dc.DrawText(Text($"{title}　会場の地図", 14, Ink, bold: true), new Point(Left, Top));
        dc.DrawText(Text($"{picture.At.LocalDateTime.ToString("M/d H:mm", CultureInfo.InvariantCulture)} {(picture.Url is { } url ? "の投稿　" + url : "に入れた画像")}", 8, Soft, width: Wide), new Point(Left, Top + 20));
        var (top, height) = (Top + 36, Paper.Height - Bottom - Top - 36);
        var scale = Math.Min(Wide / image.PixelWidth, height / image.PixelHeight);
        dc.DrawImage(image, new Rect(Left + (Wide - image.PixelWidth * scale) / 2, top, image.PixelWidth * scale, image.PixelHeight * scale));
    }
}
