using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MediaShelf.App.Create;

/// <summary>生成の画面の点の 1 つ。押すと <paramref name="Editor"/> を小さな窓で開く。</summary>
/// <param name="Layer">流れの順（材料 → 決め方 → 生成結果）。</param>
/// <param name="Value">今の値（丸の下に短く出す）。</param>
internal sealed record FlowNode(string Id, string Title, string Glyph, int Layer, Func<string> Value, FrameworkElement Editor)
{
    /// <summary>線でつなぐ先。</summary>
    public string[] To { get; init; } = [];
    public Func<bool> IsShown { get; init; } = () => true;
    /// <summary>使っているか（LoRA なし・仕上げなしなどは薄くする）。</summary>
    public Func<bool> IsOn { get; init; } = () => true;
    /// <summary>決めないと生成できないか（しるしを付ける）。</summary>
    public Func<bool> NeedsCare { get; init; } = () => false;
}

/// <summary>点のボタンに出すもの。</summary>
internal sealed class FlowTile(FlowNode node, bool isGoal) : INotifyPropertyChanged
{
    private string _title = node.Title, _value = "";
    private bool _isOn = true, _needsCare;
    private ImageSource? _picture;

    public FlowNode Node { get; } = node;
    public bool IsGoal { get; } = isGoal;
    public string Glyph { get; } = node.Glyph;
    public string Title { get => _title; set => Set(ref _title, value); }
    public string Value { get => _value; set => Set(ref _value, value); }
    public bool IsOn { get => _isOn; set => Set(ref _isOn, value); }
    public bool NeedsCare { get => _needsCare; set => Set(ref _needsCare, value); }
    public bool HasPicture => _picture is not null;
    public ImageSource? Picture
    {
        get => _picture;
        set
        {
            Set(ref _picture, value);
            PropertyChanged?.Invoke(this, new(nameof(HasPicture)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new(name));
    }
}

/// <summary>
/// 浮かんでいる点を、流れる粒の線で「生成結果」までつなぐ盤（2027-01-02 ユーザー「フヨフヨ浮かんでるようなドットがつながって、それが生成結果につながるみたいなノード形式？」）。
/// 置き場所は <see cref="FlowLayout"/>。点はふつうのボタンなので、Tab と Enter でも使える。動きは Windows の「アニメーション効果」を切っていれば止める。
/// </summary>
public sealed class FlowBoard : Panel
{
    private readonly Threads _threads;
    private readonly DispatcherTimer _timer;
    private readonly long _from = Environment.TickCount64;
    private readonly List<Button> _buttons = [];
    private IReadOnlyDictionary<string, Point> _centers = new Dictionary<string, Point>();
    private IReadOnlyList<(string From, string To)> _links = [];
    private double _seconds;

    public FlowBoard()
    {
        _threads = new Threads(this) { IsHitTestVisible = false };
        Children.Add(_threads);
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(40) };
        _timer.Tick += (_, _) =>
        {
            if (Window.GetWindow(this) is { IsActive: true }) // ほかのアプリを使っている間は、動かさない
                Pose((Environment.TickCount64 - _from) / 1000.0);
        };
        IsVisibleChanged += (_, _) => ShowMotion();
        Unloaded += (_, _) => _timer.Stop();
        Loaded += (_, _) => ShowMotion();
    }

    /// <summary>点が押された。</summary>
    internal event Action<FlowNode>? Opened;

    internal IReadOnlyList<Button> Buttons => _buttons;

    internal IReadOnlyDictionary<string, Point> Centers => _centers;

    internal bool IsWide { get; private set; } = true;

    private bool _isPaused;

    /// <summary>小さな窓を開いている間は止める。</summary>
    internal bool IsPaused
    {
        get => _isPaused;
        set
        {
            _isPaused = value;
            ShowMotion();
        }
    }

    private double? _progress;

    /// <summary>生成の進み具合（0〜1。生成していなければ null）。「生成結果」のまわりの輪と、線の粒の速さに出す。</summary>
    internal double? Progress
    {
        get => _progress;
        set
        {
            _progress = value;
            _threads.InvalidateVisual();
        }
    }

    /// <summary>盤より低い所に置かれても、これより低くはしない（送る欄の高さ）。</summary>
    internal double Room { get; set; }

    internal FlowTile TileOf(string id) => Tiles.First(t => t.Node.Id == id);

    private IEnumerable<FlowTile> Tiles => _buttons.Select(b => (FlowTile)b.DataContext);

    internal Button ButtonOf(string id) => _buttons.First(b => ((FlowTile)b.DataContext).Node.Id == id);

    /// <summary>点を入れ替える。いちばん大きい Layer の 1 つが「生成結果」。</summary>
    internal void Show(IReadOnlyList<FlowNode> nodes)
    {
        foreach (var old in _buttons)
            Children.Remove(old);
        _buttons.Clear();
        var last = nodes.Max(n => n.Layer);
        foreach (var node in nodes)
        {
            var goal = node.Layer == last;
            var button = new Button
            {
                DataContext = new FlowTile(node, goal), RenderTransform = new TranslateTransform(),
                Style = (Style)FindResource(goal ? "FlowGoal" : "FlowNode"),
            };
            button.Click += (_, _) => Opened?.Invoke(node);
            _buttons.Add(button);
            Children.Add(button);
        }
        Refresh();
    }

    /// <summary>今の値・出すか・しるしを読み直す。</summary>
    internal void Refresh()
    {
        foreach (var button in _buttons)
        {
            var tile = (FlowTile)button.DataContext;
            var node = tile.Node;
            if (!tile.IsGoal)
                tile.Value = node.Value();
            (tile.IsOn, tile.NeedsCare) = (node.IsOn(), node.NeedsCare());
            AutomationProperties.SetName(button, $"{tile.Title}：{tile.Value}");
            var shown = node.IsShown() ? Visibility.Visible : Visibility.Collapsed;
            if (button.Visibility != shown)
            {
                button.Visibility = shown;
                InvalidateMeasure();
            }
        }
        _threads.InvalidateVisual();
    }

    private void ShowMotion() => _timer.IsEnabled = IsVisible && !_isPaused && SystemParameters.ClientAreaAnimation;

    /// <summary>その時刻の、点のゆれと粒の場所にする（見本の絵・テストは、決まった時刻で描く）。</summary>
    internal void Pose(double seconds)
    {
        _seconds = seconds;
        foreach (var button in _buttons)
            if (button.RenderTransform is TranslateTransform move)
                (move.X, move.Y) = (Drift(button).X, Drift(button).Y);
        _threads.InvalidateVisual();
    }

    private Vector Drift(Button button)
    {
        var phase = _buttons.IndexOf(button) * 1.7;
        return new Vector(Math.Sin(_seconds * 0.55 + phase) * 4, Math.Cos(_seconds * 0.42 + phase * 1.3) * 5);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var button in _buttons)
            button.Measure(((FlowTile)button.DataContext).IsGoal ? FlowLayout.Goal : FlowLayout.Spot);
        var width = double.IsInfinity(availableSize.Width) ? 1000 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? Room : availableSize.Height;
        var plan = FlowLayout.Place([.. _buttons.Where(b => b.Visibility == Visibility.Visible).Select(b => (FlowTile)b.DataContext).Select(t => new FlowSpot(t.Node.Id, t.Node.Layer))], width, height);
        (_centers, IsWide, _links) = (plan.Centers, plan.IsWide, LinksOf(plan));
        var size = new Size(width, plan.Height);
        _threads.Measure(size);
        return size;
    }

    /// <summary>
    /// 線でつなぐ組。段を分けた（狭い）ときは、離れた点を斜めにつなぐと文字の上を通るので、次の段のいちばん近い点へ流す。
    /// </summary>
    private IReadOnlyList<(string From, string To)> LinksOf(FlowPlan plan)
    {
        if (!plan.IsSplit)
            return [.. Tiles.Where(t => plan.Centers.ContainsKey(t.Node.Id)).SelectMany(t => t.Node.To.Where(plan.Centers.ContainsKey).Select(to => (t.Node.Id, to)))];
        double Across(string id) => plan.IsWide ? plan.Centers[id].Y : plan.Centers[id].X;
        return [.. plan.Groups.Zip(plan.Groups.Skip(1)).SelectMany(p => p.First.Select(from => (from, p.Second.MinBy(to => Math.Abs(Across(to) - Across(from)))!)))];
    }

    internal IReadOnlyList<(string From, string To)> Links => _links;

    protected override Size ArrangeOverride(Size finalSize)
    {
        _threads.Arrange(new Rect(finalSize));
        foreach (var button in _buttons)
        {
            var tile = (FlowTile)button.DataContext;
            var size = tile.IsGoal ? FlowLayout.Goal : FlowLayout.Spot;
            button.Arrange(_centers.TryGetValue(tile.Node.Id, out var at) ? new Rect(at.X - size.Width / 2, at.Y - size.Height / 2, size.Width, size.Height) : default);
        }
        _threads.InvalidateVisual();
        return finalSize;
    }

    /// <summary>点と点を結ぶ粒の線と、「生成結果」のまわりの進み具合の輪。</summary>
    private sealed class Threads(FlowBoard board) : FrameworkElement
    {
        /// <summary>丸の中心は、場所の上の端からこれだけ下（CreateParts.xaml の丸の大きさと合わせる）。</summary>
        private const double SpotRadius = 32, GoalRadius = 88, Gap = 15;

        private Point CircleOf(Button button)
        {
            var tile = (FlowTile)button.DataContext;
            var at = board._centers[tile.Node.Id];
            return new Point(at.X, tile.IsGoal ? at.Y - FlowLayout.Goal.Height / 2 + GoalRadius + 6 : at.Y - FlowLayout.Spot.Height / 2 + SpotRadius + 4) + board.Drift(button);
        }

        protected override void OnRender(DrawingContext dc)
        {
            var shown = board._buttons.Where(b => b.Visibility == Visibility.Visible && board._centers.ContainsKey(((FlowTile)b.DataContext).Node.Id)).ToDictionary(b => ((FlowTile)b.DataContext).Node.Id);
            var (accent, quiet, faint) = ((Brush)FindResource("AccentBrush"), (Brush)FindResource("MutedBrush"), (Brush)FindResource("BorderBrush"));
            var runs = board._progress is not null;
            foreach (var (from, to) in board._links)
            {
                if (!shown.TryGetValue(from, out var start) || !shown.TryGetValue(to, out var end))
                    continue;
                var tile = (FlowTile)start.DataContext;
                Thread(dc, CircleOf(start), SpotRadius, CircleOf(end), ((FlowTile)end.DataContext).IsGoal ? GoalRadius : SpotRadius,
                    tile.NeedsCare || !tile.IsOn ? faint : runs ? accent : quiet, runs ? 0.9 : 0.22);
            }
            if (shown.Values.FirstOrDefault(b => ((FlowTile)b.DataContext).IsGoal) is { } goal && board._progress is { } progress)
                Ring(dc, CircleOf(goal), GoalRadius + 5, Math.Clamp(progress, 0, 1), accent, faint);
        }

        private void Thread(DrawingContext dc, Point from, double fromRadius, Point to, double toRadius, Brush brush, double speed)
        {
            var (c1, c2) = board.IsWide ? (new Point((from.X + to.X) / 2, from.Y), new Point((from.X + to.X) / 2, to.Y)) : (new Point(from.X, (from.Y + to.Y) / 2), new Point(to.X, (from.Y + to.Y) / 2));
            var length = ((c1 - from).Length + (c2 - c1).Length + (to - c2).Length + (to - from).Length) / 2;
            var count = Math.Max(3, (int)(length / Gap));
            var phase = board._seconds * speed * 60 / length * count % 1;
            for (var i = 0; i < count; i++)
            {
                var u = (i + phase) / count;
                var v = 1 - u;
                var at = new Point(v * v * v * from.X + 3 * v * v * u * c1.X + 3 * v * u * u * c2.X + u * u * u * to.X, v * v * v * from.Y + 3 * v * v * u * c1.Y + 3 * v * u * u * c2.Y + u * u * u * to.Y);
                if ((at - from).Length < fromRadius + 6 || (at - to).Length < toRadius + 9)
                    continue;
                var r = 1.3 + 1.3 * Math.Sin(Math.PI * u);
                dc.DrawEllipse(brush, null, at, r, r);
            }
        }

        private static void Ring(DrawingContext dc, Point center, double radius, double part, Brush brush, Brush rest)
        {
            dc.DrawEllipse(null, new Pen(rest, 4), center, radius, radius);
            if (part <= 0)
                return;
            var pen = new Pen(brush, 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
            if (part >= 0.999)
            {
                dc.DrawEllipse(null, pen, center, radius, radius);
                return;
            }
            var angle = part * Math.PI * 2;
            var arc = new StreamGeometry();
            using (var path = arc.Open())
            {
                path.BeginFigure(new Point(center.X, center.Y - radius), false, false);
                path.ArcTo(new Point(center.X + Math.Sin(angle) * radius, center.Y - Math.Cos(angle) * radius), new Size(radius, radius), 0, part > 0.5, SweepDirection.Clockwise, true, false);
            }
            dc.DrawGeometry(null, pen, arc);
        }
    }
}
