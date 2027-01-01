using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.Collecting;

namespace MediaShelf.App.Collect;

/// <summary>
/// コミケの配置図（2026-12-15 ユーザー希望「配置図とそのサークルの場所を書き込んだり」）。机・番号・ブロックの文字・柱・トイレを描き、
/// お気に入りのサークルの机を行きたさの色で塗る。ホイールで大きさ、ドラッグで場所を変え、机を押すとそのサークルを選ぶ。
/// 机の形は 1 つの図形に、番号は 1 つの文字の並びにまとめてあるので、2,000 を超える机でも動かすたびに描き直さない（大きさを変えたときに印だけ描き直す）。
/// </summary>
public sealed class ComikeMapView : FrameworkElement, Themes.IRepaint
{
    // 地は本体の面（PanelBrush）、ほかはその上で読める明るさ
    static Brush Ground => Themes.Palette.Brush("Panel");
    static Brush DeskFill => Themes.Palette.Pick(0xFF3A3A42, 0xFFE9E9EE);
    static Brush WallFill => Themes.Palette.Pick(0xFF4A4A55, 0xFFDADAE3);
    static Brush BuildingFill => Themes.Palette.Pick(0xFF6B6B77, 0xFF9A9AA6);
    static Brush StructureFill => Themes.Palette.Pick(0xFF2D2D32, 0xFFEFEFF3);
    static Brush PictureFill => Themes.Palette.Pick(0xFFA0A0AE, 0xFF70707C);
    static Brush NumberBrush => Themes.Palette.Pick(0xFFC9C9D0, 0xFF45454D);
    Brush BlockBrush => Themes.PageAccent.Brush(this, "Accent2");
    static Brush ToiletBrush => Themes.Palette.Brush("Muted");
    static readonly Brush LabelGround = Frozen("#F0101012");
    // 枠の太さは、机の奥行き 20 のとき（コミケラボの図と、番号から描いた地図）に合わせてある
    Pen DeskPen => FrozenPen(Themes.Palette.Pick(0xFF62626E, 0xFFAFAFBA), 1.2 * map!.DeskSize / 20);
    Pen WallPen => FrozenPen(Themes.Palette.Pick(0xFFA0A0AE, 0xFF70707C), 2.4 * map!.DeskSize / 20);
    static Brush LineBrush => Themes.Palette.Pick(0xFF5A5A65, 0xFFB4B4BE);
    static readonly Brush DarkText = Frozen("#FF101012");
    static readonly Brush RouteBrush = Frozen("#FFE0315B");
    static readonly Brush DoubtBrush = Frozen("#FFF2B824");

    /// <summary>机の番号の文字（数字だけ）。</summary>
    static readonly Typeface NumberFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    static readonly Typeface LabelFace = new(new FontFamily("Yu Gothic UI, Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    /// <summary>番号を出す大きさ（画面でこれより小さければ読めないので出さない）。</summary>
    const double SmallestNumber = 6.5;

    /// <summary>いちばん大きくしたときの、机の奥行きの画面での大きさ。</summary>
    const double LargestDesk = 64;

    readonly VisualCollection visuals;
    readonly ContainerVisual world = new();
    readonly DrawingVisual shapes = new(), numbers = new(), marks = new();
    readonly MatrixTransform view = new();
    readonly ToolTip tip;

    ComikeMap? map;
    int day = 1;
    IReadOnlyDictionary<string, ComikeEntry> byPlace = new Dictionary<string, ComikeEntry>();
    ComikeEntry? selected, hovered;
    IReadOnlyList<ComikeLeg> route = [];

    /// <summary>画面の左上の、図での位置。</summary>
    Point origin;
    double zoom = 1;

    /// <summary>全体が見える大きさのままか（窓の大きさに合わせて描き直す）。</summary>
    bool fitted = true;

    Point? pressed;

    /// <summary>1 回目に押したサークル（端の机は、選ぶと図が動いて、2 回目が別の机に当たる）。</summary>
    ComikeEntry? clicked;
    Point pressedOrigin;
    bool dragging;

    public ComikeMapView()
    {
        visuals = new VisualCollection(this) { world };
        world.Children.Add(shapes);
        world.Children.Add(numbers);
        world.Children.Add(marks);
        world.Transform = view;
        ClipToBounds = true;
        Focusable = true;
        FocusVisualStyle = null;
        Cursor = Cursors.Hand;
        tip = new ToolTip { PlacementTarget = this, Placement = PlacementMode.Relative, HasDropShadow = false };
        System.Windows.Automation.AutomationProperties.SetName(this, "配置図");
        IsVisibleChanged += (_, e) => { if (e.NewValue is false) HideTip(); };
        Unloaded += (_, _) => HideTip();
    }

    /// <summary>机を押したとき（その机のサークル）。</summary>
    public event Action<ComikeEntry>? CircleClicked;

    /// <summary>机をダブルクリックしたとき。</summary>
    public event Action<ComikeEntry>? CircleOpened;

    /// <summary>大きさ（図の 1 が画面の何ピクセルか。テスト用）。</summary>
    internal double Zoom => zoom;

    internal bool ShowsNumbers => numbers.Opacity > 0;

    /// <summary>出す配置図と、その日の場所ごとのサークル。</summary>
    public void Show(ComikeMap? map, int day, IReadOnlyDictionary<string, ComikeEntry> byPlace, ComikeEntry? selected)
    {
        var same = ReferenceEquals(map, this.map);
        var sameDay = same && day == this.day;
        (this.map, this.day, this.byPlace, this.selected) = (map, day, byPlace, selected);
        HideTip();
        if (!sameDay)
            DrawBase();
        if (!same)
            FitAll();
        else
            DrawMarks();
    }

    /// <summary>印（行きたさ・カットの有無など）が変わった。</summary>
    public void Refresh() => DrawMarks();

    /// <summary>回る順の線（空なら出さない）。番号は <see cref="ComikeEntry.RouteNumber"/>。始める所と終わる所には、旗を立てる。</summary>
    public void SetRoute(ComikeRouted routed, MapPoint? start = null, MapPoint? goal = null)
    {
        if (route.Count == 0 && routed.Legs.Count == 0 && (flags.Start, flags.Goal) == (start, goal))
            return;
        (route, flags) = ([.. routed.Legs, .. routed.Goal is { } last ? [last] : (ComikeLeg[])[]], (start, goal));
        DrawMarks();
    }

    (MapPoint? Start, MapPoint? Goal) flags;

    /// <summary>画面の位置の、図の座標（図の外なら null）。</summary>
    public MapPoint? PointAt(Point screen) => map is not null && ToMap(screen) is var at && map.View.Contains(at.X, at.Y) ? new(at.X, at.Y) : null;

    /// <summary>選んだサークルを変える。見えていなければ、見えるところへ動かす。</summary>
    public void Select(ComikeEntry? entry)
    {
        selected = entry;
        if (entry is not null && !fitted && PartOf(entry) is { } part)
        {
            var at = ToScreen(part.Center);
            if (at.X < 60 || at.Y < 40 || at.X > ActualWidth - 60 || at.Y > ActualHeight - 40)
                CenterOn(part.Center);
        }
        DrawMarks();
    }

    /// <summary>そのサークルの場所を、番号が読める大きさで真ん中に出す。まだ画面に置かれていなければ、大きさが決まってから寄る。</summary>
    /// <param name="desk">机の奥行きの、画面での大きさ（今がこれより大きければ、そのまま）。</param>
    public void ZoomTo(ComikeEntry entry, double desk = 30)
    {
        waiting = ActualWidth > 0 ? null : (entry, desk);
        if (waiting is not null || map is null || PartOf(entry) is not { } part)
            return;
        SetZoom(Math.Clamp(desk / map.DeskSize, zoom, Math.Max(zoom, LargestZoom)));
        fitted = false;
        CenterOn(part.Center);
        DrawMarks();
    }

    /// <summary>確かめてほしい所（公式の地図から作る窓だけ）。黄色い枠で囲む。</summary>
    public IReadOnlyList<MapRect> Doubts { get; set; } = [];

    /// <summary>その四角の周りが見える大きさで、真ん中に出す。</summary>
    public void ZoomTo(MapRect area)
    {
        if (map is null || ActualWidth <= 0)
            return;
        SetZoom(Math.Clamp(Math.Min(ActualWidth / (area.Width + map.DeskSize * 14), ActualHeight / (area.Height + map.DeskSize * 14)), FitZoom, LargestZoom));
        fitted = false;
        CenterOn(area.Center);
        DrawMarks();
    }

    /// <summary>そのサークルの机の、画面での位置（この図にいなければ null。テスト用）。</summary>
    internal Point? PositionOf(ComikeEntry entry) => PartOf(entry) is { } part ? ToScreen(part.Center) : null;

    /// <summary>大きさが決まったら寄るサークル。</summary>
    (ComikeEntry Entry, double Desk)? waiting;

    /// <summary>ホイールだけで大きさを変えるか。詳しい欄の中の地図では、欄を送れるように Ctrl を押している間だけにする。</summary>
    public bool ZoomsByWheel { get; set; } = true;

    MapRect? PartOf(ComikeEntry entry) =>
        map is not null && entry.Circle.Day == day && ReferenceEquals(byPlace.GetValueOrDefault(entry.Circle.Place), entry) && ComikePlace.Parse(entry.Circle.Place) is { } place
            ? map.Find(place, day) : null;

    // ───────────── 大きさと場所 ─────────────

    double FitZoom => map is null || ActualWidth <= 0 || ActualHeight <= 0 ? 1
        : Math.Min(ActualWidth / map.View.Width, ActualHeight / map.View.Height);

    double LargestZoom => map is null ? 4 : Math.Max(FitZoom, LargestDesk / map.DeskSize);

    /// <summary>全体を見せる。</summary>
    public void FitAll()
    {
        fitted = true;
        if (map is null)
            return;
        SetZoom(FitZoom);
        CenterOn(map.View.Center);
        DrawMarks();
    }

    /// <summary>真ん中を動かさずに大きさを変える（「＋」「−」）。</summary>
    public void ZoomBy(double factor) => ZoomAt(new Point(ActualWidth / 2, ActualHeight / 2), factor);

    void ZoomAt(Point screen, double factor)
    {
        if (map is null)
            return;
        var at = ToMap(screen);
        var before = zoom;
        SetZoom(Math.Clamp(zoom * factor, FitZoom, LargestZoom));
        if (zoom == before)
            return;
        fitted = zoom <= FitZoom * 1.001;
        origin = new Point(at.X - screen.X / zoom, at.Y - screen.Y / zoom);
        Place();
        DrawMarks();
    }

    void SetZoom(double value)
    {
        zoom = value;
        numbers.Opacity = map is not null && map.DeskSize * NumberRatio * zoom >= SmallestNumber ? 1 : 0;
    }

    void CenterOn(MapPoint center)
    {
        origin = new Point(center.X - ActualWidth / 2 / zoom, center.Y - ActualHeight / 2 / zoom);
        Place();
    }

    /// <summary>はみ出しすぎないように場所を直して、図に当てる。</summary>
    void Place()
    {
        if (map is null)
            return;
        origin = new Point(Keep(origin.X, map.View.X, map.View.Width, ActualWidth / zoom), Keep(origin.Y, map.View.Y, map.View.Height, ActualHeight / zoom));
        view.Matrix = new Matrix(zoom, 0, 0, zoom, -origin.X * zoom, -origin.Y * zoom);

        // 図が画面より小さい向きは真ん中、大きい向きは端から 3 割まで
        static double Keep(double at, double start, double length, double window) =>
            length <= window ? start - (window - length) / 2 : Math.Clamp(at, start - window * 0.3, start + length - window * 0.7);
    }

    Point ToMap(Point screen) => new(origin.X + screen.X / zoom, origin.Y + screen.Y / zoom);

    Point ToScreen(MapPoint at) => new((at.X - origin.X) * zoom, (at.Y - origin.Y) * zoom);

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 600 : available.Width, double.IsInfinity(available.Height) ? 400 : available.Height);

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        if (map is null)
            return;
        if (fitted || zoom < FitZoom)
            FitAll();
        else
        {
            // 真ん中に見えていた所を、広さが変わっても真ん中に
            origin -= new Vector(info.NewSize.Width - info.PreviousSize.Width, info.NewSize.Height - info.PreviousSize.Height) / 2 / zoom;
            Place();
        }
        if (waiting is var (entry, desk))
            ZoomTo(entry, desk);
    }

    protected override int VisualChildrenCount => visuals.Count;

    protected override Visual GetVisualChild(int index) => visuals[index];

    protected override void OnRender(DrawingContext dc) => dc.DrawRectangle(Ground, null, new Rect(RenderSize)); // 何もない所もつかめるように

    // ───────────── 描く ─────────────

    /// <summary>番号の文字の大きさ（机の奥行きに対して。コミケラボの図と同じ）。</summary>
    const double NumberRatio = 0.56;

    /// <summary>机・柱・線・番号（その日に置く机だけ）。</summary>
    void Themes.IRepaint.Repaint()
    {
        DrawBase();
        DrawMarks();
    }

    void DrawBase()
    {
        using var dc = shapes.RenderOpen();
        using var text = numbers.RenderOpen();
        if (map is null)
            return;
        foreach (var building in map.Structures)
            dc.DrawGeometry(StructureFill, null, Polygon(building));
        foreach (var building in map.Buildings)
            dc.DrawGeometry(BuildingFill, null, Polygon(building));
        foreach (var line in map.Lines)
        {
            if (line.Points.Count < 2)
                continue;
            var geometry = new StreamGeometry();
            using (var g = geometry.Open())
            {
                g.BeginFigure(At(line.Points[0]), isFilled: false, isClosed: false);
                g.PolyLineTo(line.Points.Skip(1).Select(At).ToList(), isStroked: true, isSmoothJoin: false);
            }
            geometry.Freeze();
            dc.DrawGeometry(null, new Pen(LineBrush, line.Width), geometry);
        }
        foreach (var picture in map.Pictures)
            dc.DrawGeometry(picture.Tone == ComikeMapTone.Ground ? Ground : PictureFill, null, Polygon(picture.Rings));
        var desks = map.Desks.Where(d => d.IsOn(day)).ToList();
        dc.DrawGeometry(DeskFill, DeskPen, Boxes(desks.Where(d => !d.Wall)));
        dc.DrawGeometry(WallFill, WallPen, Boxes(desks.Where(d => d.Wall)));
        DrawNumbers(text, desks, map.DeskSize);
    }

    static Point At(MapPoint p) => new(p.X, p.Y);

    static StreamGeometry Polygon(IReadOnlyList<IReadOnlyList<MapPoint>> rings)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var g = geometry.Open())
            foreach (var ring in rings.Where(r => r.Count > 2))
            {
                g.BeginFigure(At(ring[0]), isFilled: true, isClosed: true);
                g.PolyLineTo(ring.Skip(1).Select(At).ToList(), isStroked: true, isSmoothJoin: false);
            }
        geometry.Freeze();
        return geometry;
    }

    static StreamGeometry Boxes(IEnumerable<ComikeDesk> desks)
    {
        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
            foreach (var r in desks.Select(d => d.Rect))
            {
                g.BeginFigure(new Point(r.X, r.Y), isFilled: true, isClosed: true);
                g.PolyLineTo([new Point(r.X + r.Width, r.Y), new Point(r.X + r.Width, r.Y + r.Height), new Point(r.X, r.Y + r.Height)], isStroked: true, isSmoothJoin: false);
            }
        geometry.Freeze();
        return geometry;
    }

    /// <summary>机の番号（2 桁）。同じ大きさの文字を 1 つの並びにまとめる。</summary>
    void DrawNumbers(DrawingContext dc, IReadOnlyList<ComikeDesk> desks, double deskSize)
    {
        if (!NumberFace.TryGetGlyphTypeface(out var face))
            return;
        var dpi = (float)VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var group in desks.GroupBy(d => NumberSize(d, deskSize)))
        {
            var size = group.Key;
            List<ushort> glyphs = [];
            List<Point> offsets = [];
            foreach (var desk in group)
            {
                var digits = desk.Number.ToString("00", CultureInfo.InvariantCulture).Select(c => face.CharacterToGlyphMap[c]).ToList();
                var width = digits.Sum(g => face.AdvanceWidths[g]) * size;
                var x = desk.Rect.Center.X - width / 2;
                var y = desk.Rect.Center.Y + face.CapsHeight * size / 2;
                foreach (var glyph in digits)
                {
                    glyphs.Add(glyph);
                    offsets.Add(new Point(x, -y)); // 文字のずれは、上がプラス
                    x += face.AdvanceWidths[glyph] * size;
                }
            }
            if (glyphs.Count > 0)
                dc.DrawGlyphRun(NumberBrush, new GlyphRun(face, 0, false, size, dpi, glyphs, new Point(0, 0), new double[glyphs.Count], offsets, null, null, null, null, null));
        }
    }

    static double NumberSize(ComikeDesk desk, double deskSize)
    {
        var size = Math.Round(NumberRatio * deskSize);
        var (shorter, longer) = (Math.Min(desk.Rect.Width, desk.Rect.Height), Math.Max(desk.Rect.Width, desk.Rect.Height));
        return desk.Wall ? Math.Round(Math.Min(size, Math.Min(0.72 * shorter, 0.45 * longer))) : size;
    }

    /// <summary>ブロックの文字・トイレ・お気に入りの印・選んだサークル（画面で読める大きさにするので、大きさを変えるたびに描く）。</summary>
    void DrawMarks()
    {
        using var dc = marks.RenderOpen();
        if (map is null)
            return;
        var px = 1 / zoom; // 画面の 1 ピクセル
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var taken = new List<Rect>(); // 印とブロックの文字（札はなるべくよける）
        var blocks = map.Desks.Where(d => d.IsOn(day)).Select(d => d.Block).ToHashSet();
        foreach (var label in map.Labels.Where(l => blocks.Contains(l.Text)))
        {
            var text = Text(label.Text, Math.Max(Math.Max(label.Size, 0.9 * map.DeskSize), 11 * px), BlockBrush, dpi);
            Center(dc, text, label.Center);
            taken.Add(new Rect(label.Center.X - text.Width / 2, label.Center.Y - text.Height / 2, text.Width, text.Height));
        }
        foreach (var area in Doubts)
            dc.DrawRoundedRectangle(null, new Pen(DoubtBrush, 3 * px), Around(area, 4 * px), 4 * px, 4 * px);
        foreach (var toilet in map.Toilets)
            if (map.DeskSize * zoom >= 5)
                Center(dc, Text("WC", Math.Max(0.8 * map.DeskSize, 9 * px), ToiletBrush, dpi), toilet.Center);

        DrawRoute(dc, px);
        // 印の強さ（◎ → ○ → △ → 追加で買った → 作者別の人）
        static int RankOf(ComikeEntry entry) => entry.Priority switch { null => 0, ComikePriority.Extra => 1, var mark => (int)mark + 1 };
        var labels = new List<(ComikeEntry Entry, MapRect Part)>();
        foreach (var entry in byPlace.Values.Where(e => e.IsMarked).OrderBy(e => RankOf(e)))
        {
            if (PartOf(entry) is not { } part)
                continue;
            if (entry.IsVisited)
                dc.PushOpacity(0.35); // 回ったところは薄く
            taken.Add(Mark(dc, entry, part, px, dpi));
            if (entry.IsVisited)
                dc.Pop();
            if (entry.RouteNumber is { } number)
                taken.Add(Badge(dc, number, part.Center, px, dpi));
            if (route.Count == 0 && !ReferenceEquals(entry, selected) && (entry.Priority == ComikePriority.Must || map.DeskSize * zoom >= 9))
                labels.Add((entry, part));
        }
        if (flags.Start is { } from) taken.Add(Flag(dc, "始", from, px, dpi));
        if (flags.Goal is { } to) taken.Add(Flag(dc, "終", to, px, dpi));
        // 札は、札どうしで重なるものを出さない（本命を先に）
        var tags = new List<Rect>();
        if (selected is not null && PartOf(selected) is { } chosen)
        {
            var ring = Around(chosen, 7 * px);
            dc.DrawRoundedRectangle(null, new Pen(DarkText, 6 * px), ring, 5 * px, 5 * px);
            dc.DrawRoundedRectangle(null, new Pen(Brushes.White, 3 * px), ring, 5 * px, 5 * px);
            Label(dc, $"{selected.Circle.Place}  {selected.Circle.Name}", chosen, 13, px, dpi, tags, [.. taken, ring], selected: true);
        }
        if (map.DeskSize * NumberRatio * zoom < SmallestNumber) // 番号が読める大きさなら、札は要らない
            foreach (var (entry, part) in labels.OrderByDescending(l => RankOf(l.Entry)))
                Label(dc, map.HasArea ? entry.Circle.Place : entry.Circle.Place[1..], part, 12, px, dpi, tags, taken, selected: false);
    }

    /// <summary>回る順の線。次に行く所までを濃く、その先は薄く。</summary>
    void DrawRoute(DrawingContext dc, double px)
    {
        foreach (var (leg, i) in route.Select((l, i) => (l, i)).Reverse())
        {
            if (leg.Path.Count < 2)
                continue;
            var line = new StreamGeometry();
            using (var g = line.Open())
            {
                g.BeginFigure(At(leg.Path[0]), false, false);
                g.PolyLineTo([.. leg.Path.Skip(1).Select(At)], true, true);
            }
            var next = i == (route[0].Path.Count > 1 ? 0 : 1);
            dc.PushOpacity(next ? 1 : 0.55);
            dc.DrawGeometry(null, new Pen(RouteBrush, (next ? 5 : 3) * px) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }, line);
            dc.Pop();
        }
    }

    /// <summary>始める所・終わる所の印。</summary>
    static Rect Flag(DrawingContext dc, string text, MapPoint at, double px, double dpi)
    {
        var box = new Rect(at.X - 11 * px, at.Y - 11 * px, 22 * px, 22 * px);
        dc.DrawRoundedRectangle(RouteBrush, new Pen(Brushes.White, 1.5 * px), box, 5 * px, 5 * px);
        Center(dc, Text(text, 12 * px, Brushes.White, dpi), at);
        return box;
    }

    /// <summary>回る順の番号。</summary>
    static Rect Badge(DrawingContext dc, int number, MapPoint at, double px, double dpi)
    {
        var radius = 10 * px;
        dc.DrawEllipse(number == 1 ? RouteBrush : DarkText, new Pen(Brushes.White, 1.5 * px), At(at), radius, radius);
        Center(dc, Text($"{number}", 11 * px, Brushes.White, dpi), at);
        return new Rect(at.X - radius, at.Y - radius, radius * 2, radius * 2);
    }

    /// <summary>
    /// サークルの机の印：行きたさの色で塗る。全体を見ているとき（机が小さいとき）は、見つけられる大きさの丸にする。塗った範囲を返す。
    /// 机の半分だけのサークルは、下の番号（机の真ん中）が切れて見えるので、机ごと描き直して半分ずつに番号と a・b を書く。
    /// </summary>
    Rect Mark(DrawingContext dc, ComikeEntry entry, MapRect part, double px, double dpi)
    {
        var edge = new Pen(DarkText, 1.5 * px);
        if (Math.Min(part.Width, part.Height) < 9 * px)
        {
            var radius = (entry.Priority == ComikePriority.Must ? 6.5 : 5) * px;
            dc.DrawEllipse(entry.Brush, edge, At(part.Center), radius, radius);
            return new Rect(part.Center.X - radius, part.Center.Y - radius, radius * 2, radius * 2);
        }
        var place = ComikePlace.Parse(entry.Circle.Place)!;
        var desk = map!.DeskOf(place, day)!;
        var box = new Rect(part.X, part.Y, part.Width, part.Height);
        if (place.Side is "a" or "b")
        {
            var other = place.Side == "a" ? "b" : "a";
            if (byPlace.GetValueOrDefault($"{place.Area}{place.Block}{place.Number:00}{other}") is not { IsMarked: true })
            {
                var r = desk.Part(other);
                dc.DrawRectangle(desk.Wall ? WallFill : DeskFill, desk.Wall ? WallPen : DeskPen, new Rect(r.X, r.Y, r.Width, r.Height));
                Number(r, other, NumberBrush);
            }
        }
        dc.DrawRectangle(entry.Brush, edge, box);
        Number(part, place.Side is "ab" ? "" : place.Side, DarkText);
        return box;

        void Number(MapRect at, string side, Brush brush)
        {
            var size = Math.Min(0.6 * Math.Min(at.Width, at.Height), (side.Length > 0 ? 0.4 : 0.5) * Math.Max(at.Width, at.Height));
            if (side.Length > 0)
                size = Math.Min(size, 0.5 * at.Width);
            if (size >= SmallestNumber * px)
                Center(dc, Text(place.Number.ToString("00", CultureInfo.InvariantCulture) + side, size, brush, dpi), at.Center);
        }
    }

    static Rect Around(MapRect r, double space) => new(r.X - space, r.Y - space, r.Width + space * 2, r.Height + space * 2);

    /// <summary>
    /// 印のそばに出す札（場所・名前）。ほかの札（tags）に重なる所・画面の外には出さない。印とブロックの文字（marks）はなるべくよける。
    /// 出せる所がなければ出さない（選んだサークルの札だけは必ず出す）。
    /// </summary>
    void Label(DrawingContext dc, string content, MapRect part, double size, double px, double dpi, List<Rect> tags, IReadOnlyList<Rect> marks, bool selected)
    {
        var text = Text(content, size * px, Brushes.White, dpi);
        text.MaxTextWidth = 260 * px;
        text.MaxLineCount = 1;
        text.Trimming = TextTrimming.CharacterEllipsis;
        var (w, h) = (text.Width + 12 * px, text.Height + 4 * px);
        var gap = 10 * px;
        var window = new Rect(origin.X, origin.Y, ActualWidth / zoom, ActualHeight / zoom);
        Rect[] places =
        [
            new(part.X + part.Width + gap, part.Center.Y - h / 2, w, h),
            new(part.X - gap - w, part.Center.Y - h / 2, w, h),
            new(part.Center.X - w / 2, part.Y - gap - h, w, h),
            new(part.Center.X - w / 2, part.Y + part.Height + gap, w, h),
        ];
        if (selected)
            places = [places[2], places[3], places[0], places[1]]; // 長い札は、机の列の上（通路）へ
        var free = places.Where(p => window.Contains(p) && !tags.Any(t => t.IntersectsWith(p))).OrderBy(p => marks.Count(m => m.IntersectsWith(p))).FirstOrDefault(Rect.Empty);
        if (free.IsEmpty)
        {
            if (!selected)
                return;
            free = places[0];
        }
        dc.DrawRoundedRectangle(LabelGround, new Pen(BuildingFill, px), free, 4 * px, 4 * px);
        dc.DrawText(text, new Point(free.X + 6 * px, free.Y + 2 * px));
        tags.Add(free);
    }

    static FormattedText Text(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.GetCultureInfo("ja-JP"), FlowDirection.LeftToRight, LabelFace, size, brush, dpi);

    static void Center(DrawingContext dc, FormattedText text, MapPoint center) =>
        dc.DrawText(text, new Point(center.X - text.Width / 2, center.Y - text.Height / 2));

    // ───────────── マウスとキー ─────────────

    /// <summary>画面の位置にある机のサークル（机がない・サークルがいなければ null）。</summary>
    internal ComikeEntry? EntryAt(Point screen)
    {
        if (map is null)
            return null;
        var at = ToMap(screen);
        // 全体を見ているときは机が小さいので、近くの印を先に拾う
        if (map.DeskSize * zoom < 9)
        {
            var near = byPlace.Values.Where(e => e.IsMarked).Select(e => (Entry: e, Part: PartOf(e))).Where(m => m.Part is not null)
                .Select(m => (m.Entry, Distance: (ToScreen(m.Part!.Value.Center) - screen).Length)).Where(m => m.Distance <= 9).OrderBy(m => m.Distance).FirstOrDefault();
            if (near.Entry is not null)
                return near.Entry;
        }
        if (map.Desks.FirstOrDefault(d => d.IsOn(day) && d.Rect.Contains(at.X, at.Y)) is not { } desk)
            return null;
        var name = $"{(map.HasArea ? "" : AreaOf(byPlace))}{desk.Block}{desk.Number:00}";
        return byPlace.GetValueOrDefault(name + "ab") ?? byPlace.GetValueOrDefault(name) ?? byPlace.GetValueOrDefault(name + (desk.Part("a").Contains(at.X, at.Y) ? "a" : "b"));
    }

    /// <summary>このホールの地区の文字（「東」など。場所の最初の 1 文字）。</summary>
    static string AreaOf(IReadOnlyDictionary<string, ComikeEntry> byPlace) => byPlace.Keys.FirstOrDefault()?[..1] ?? "";

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        HideTip();
        if (!ZoomsByWheel && (Keyboard.Modifiers & ModifierKeys.Control) == 0)
            return;
        ZoomAt(e.GetPosition(this), e.Delta > 0 ? 1.25 : 0.8);
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        pressed = e.GetPosition(this);
        pressedOrigin = origin;
        dragging = false;
        if (e.ClickCount == 1)
            clicked = null;
        if (e.ClickCount == 2 && (clicked ?? EntryAt(pressed.Value)) is { } entry)
        {
            pressed = null;
            CircleOpened?.Invoke(entry);
        }
        else
            CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var at = e.GetPosition(this);
        if (pressed is { } from && e.LeftButton == MouseButtonState.Pressed)
        {
            if (!dragging && (at - from).Length < 5)
                return;
            dragging = true;
            HideTip();
            Cursor = Cursors.SizeAll;
            fitted = false;
            origin = new Point(pressedOrigin.X - (at.X - from.X) / zoom, pressedOrigin.Y - (at.Y - from.Y) / zoom);
            Place();
            return;
        }
        ShowTip(EntryAt(at), at);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        var isClick = pressed is not null && !dragging;
        pressed = null;
        dragging = false;
        Cursor = Cursors.Hand;
        ReleaseMouseCapture();
        if (isClick && EntryAt(at) is { } entry)
        {
            clicked = entry;
            CircleClicked?.Invoke(entry);
        }
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        pressed = null;
        dragging = false;
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        HideTip();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var step = 80 / zoom;
        switch (e.Key)
        {
            case Key.Add or Key.OemPlus: ZoomBy(1.25); break;
            case Key.Subtract or Key.OemMinus: ZoomBy(0.8); break;
            case Key.D0 or Key.NumPad0: FitAll(); break;
            case Key.Left: Move(-step, 0); break;
            case Key.Right: Move(step, 0); break;
            case Key.Up: Move(0, -step); break;
            case Key.Down: Move(0, step); break;
            default: base.OnKeyDown(e); return;
        }
        e.Handled = true;

        void Move(double x, double y)
        {
            fitted = false;
            origin = new Point(origin.X + x, origin.Y + y);
            Place();
        }
    }

    /// <summary>そのサークルのお品書き（なければ null）。机に乗せたときの説明に出す。</summary>
    internal Func<ComikeEntry, FrameworkElement?>? PicturesOf { get; set; }

    /// <summary>お品書きが変わったので、次に乗せたときに説明を作り直す。</summary>
    internal void ForgetTip() => HideTip();

    /// <summary>机に乗せたときの説明（場所・サークル・作者・ジャンル・お品書き）。</summary>
    void ShowTip(ComikeEntry? entry, Point at)
    {
        if (ReferenceEquals(entry, hovered))
            return;
        hovered = entry;
        if (entry is null)
        {
            tip.IsOpen = false;
            return;
        }
        var circle = entry.Circle;
        var panel = new StackPanel { MaxWidth = 610 }; // 絵を 3 枚まで並べる
        panel.Children.Add(new TextBlock { Text = $"{circle.Place}  {circle.Name}", FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        var sub = string.Join("　", new[] { circle.Author, circle.Genre, entry.Priority is { } p ? $"{Comike.MarkOf(p)} {Comike.NameOf(p)}" : entry.IsKnown ? "作者別に登録" : "", entry.IsVisited ? "回った" : "" }.Where(t => t.Length > 0));
        if (sub.Length > 0)
            panel.Children.Add(new TextBlock { Text = sub, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
        if (PicturesOf?.Invoke(entry) is { } pictures)
            panel.Children.Add(pictures);
        tip.IsOpen = false; // 出し直して、新しい机のそばへ
        tip.Content = panel;
        tip.HorizontalOffset = at.X + 16;
        tip.VerticalOffset = at.Y + 18;
        tip.IsOpen = true;
    }

    void HideTip()
    {
        hovered = null;
        tip.IsOpen = false;
    }

    static Brush Frozen(string color)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
        brush.Freeze();
        return brush;
    }

    static Pen FrozenPen(Brush color, double width)
    {
        var pen = new Pen(color, width);
        pen.Freeze();
        return pen;
    }
}
