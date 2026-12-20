using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.Views;

/// <summary>
/// 写真の地図の絵。ドラッグ・矢印キーで動かし、ホイール・＋－キーで近づく。近い写真は丸と枚数にまとめ、押すと選ぶ。
/// 見えている所のタイルだけを取り、届くまでは荒い絵を引き伸ばして出す。
/// </summary>
public sealed class PhotoMapView : FrameworkElement
{
    private const int MostImages = 400;
    private static readonly Typeface _face = new(new FontFamily("Yu Gothic UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private readonly Dictionary<(int Zoom, int X, int Y), BitmapSource?> _images = [];
    private readonly HashSet<(int Zoom, int X, int Y)> _asked = [];
    private HashSet<(int Zoom, int X, int Y)> _shown = [];
    private IReadOnlyList<MapPoint> _points = [];
    private IReadOnlyList<MapCluster> _clusters = [];
    private MapCluster? _picked, _hovered;
    private (Point At, MapPoint Center)? _drag;
    private bool _moved;

    /// <summary>すべて入る所に合わせておく（自分で動かすまで。画面の大きさが変わったら合わせ直す）。</summary>
    private bool _fit = true;
    private Size _fitted;

    public PhotoMapView()
    {
        (Focusable, ClipToBounds) = (true, true);
        AutomationProperties.SetName(this, "写真の地図");
        IsVisibleChanged += (_, _) => InvalidateVisual();
        _retry.Tick += (_, _) =>
        {
            _retry.Stop();
            InvalidateVisual();
        };
    }

    /// <summary>取れなかったとき、しばらくして描き直す（休んでいる間は、外へは行かない）。</summary>
    private readonly DispatcherTimer _retry = new() { Interval = TimeSpan.FromSeconds(35) };

    /// <summary>タイルの取り先（なければ、地の色と丸だけ）。</summary>
    public MapTiles? Tiles { get; set; }

    public MapPoint Center { get; private set; }

    public int Zoom { get; private set; } = 5;

    /// <summary>見えている範囲が変わった（ドラッグは、離したとき）。</summary>
    public event Action? RangeChanged;

    /// <summary>丸を押した（何もない所を押したら null）。</summary>
    public event Action<MapCluster?>? ClusterPicked;

    /// <summary>地図の絵が取れない（true）・また取れるようになった（false）。</summary>
    public event Action<bool>? TilesMissing;

    internal IReadOnlyList<MapCluster> Clusters => _clusters;

    /// <summary>手元にある絵の数（テスト）。</summary>
    internal int TileCount => _images.Count;

    /// <summary>写真の場所を入れ替える。</summary>
    /// <param name="fit">すべて入る所へ移る（初めて・期間を変えたとき）。</param>
    public void Show(IReadOnlyList<MapPoint> points, bool fit)
    {
        (_points, _picked, _hovered) = (points, null, null);
        _fit |= fit;
        _fitted = default;
        Regroup();
    }

    /// <summary>覚えておいた場所へ移る。</summary>
    public void GoTo(MapPoint center, int zoom)
    {
        _fit = false;
        Move(center, zoom);
    }

    /// <summary>見えている範囲の写真の番号。</summary>
    public IReadOnlyList<int> InRange()
    {
        FitIfNeeded();
        var world = MapMath.WorldSize(Zoom);
        var (w, h) = (ActualWidth / 2 / world, ActualHeight / 2 / world);
        return [.. Enumerable.Range(0, _points.Count).Where(i => Math.Abs(_points[i].X - Center.X) <= w && Math.Abs(_points[i].Y - Center.Y) <= h)];
    }

    /// <summary>at（画面の上の場所）を動かさずに、近づく・離れる。</summary>
    public void ZoomBy(int steps, Point? at = null)
    {
        var zoom = Math.Clamp(Zoom + steps, MapMath.MinZoom, MapMath.MaxZoom);
        if (zoom == Zoom)
            return;
        var pivot = at ?? new Point(ActualWidth / 2, ActualHeight / 2);
        var (dx, dy) = (pivot.X - ActualWidth / 2, pivot.Y - ActualHeight / 2);
        var (before, after) = (MapMath.WorldSize(Zoom), MapMath.WorldSize(zoom));
        GoTo(new(Center.X + dx / before - dx / after, Center.Y + dy / before - dy / after), zoom);
        RangeChanged?.Invoke();
    }

    private void Move(MapPoint center, int zoom)
    {
        Center = new(Math.Clamp(center.X, 0, 1), Math.Clamp(center.Y, 0, 1));
        if (zoom != Zoom)
        {
            Zoom = zoom;
            (_picked, _hovered) = (null, null);
            Regroup();
        }
        InvalidateVisual();
    }

    private void Regroup()
    {
        _clusters = MapMath.Cluster(_points, Zoom);
        InvalidateVisual();
    }

    private void FitIfNeeded()
    {
        if (!_fit || ActualWidth <= 0 || ActualHeight <= 0 || _fitted == RenderSize)
            return;
        _fitted = RenderSize;
        var (center, zoom) = MapMath.Fit(_points, ActualWidth, ActualHeight);
        Move(center, zoom);
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        FitIfNeeded();
        InvalidateVisual();
        RangeChanged?.Invoke();
    }

    protected override Size MeasureOverride(Size available) =>
        new(double.IsInfinity(available.Width) ? 400 : available.Width, double.IsInfinity(available.Height) ? 300 : available.Height);

    // ---- 描く ----

    protected override void OnRender(DrawingContext dc)
    {
        FitIfNeeded();
        var size = new Rect(RenderSize);
        dc.DrawRectangle((Brush)FindResource("Surface2Brush"), null, size); // 絵が届く前の地
        if (size.IsEmpty)
            return;
        DrawTiles(dc);
        if (!Themes.Palette.IsLight)
            dc.DrawRectangle(_shade, null, size); // ダークでは、明るい地図を少し落とす
        foreach (var cluster in _clusters.Reverse()) // 多い丸を上に
            DrawCluster(dc, cluster);
        if (IsKeyboardFocused)
            dc.DrawRectangle(null, new Pen((Brush)FindResource("AccentBrush"), 2), new Rect(1, 1, Math.Max(ActualWidth - 2, 0), Math.Max(ActualHeight - 2, 0)));
    }

    private static readonly SolidColorBrush _shade = Frozen(Color.FromArgb(0x70, 0, 0, 0));

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private Point ToScreen(double x, double y)
    {
        var world = MapMath.WorldSize(Zoom);
        return new((x - Center.X) * world + ActualWidth / 2, (y - Center.Y) * world + ActualHeight / 2);
    }

    private void DrawTiles(DrawingContext dc)
    {
        const int size = MapMath.TileSize;
        var (count, start) = (1 << Zoom, ToScreen(0, 0));
        var (left, top) = (Math.Round(start.X), Math.Round(start.Y));
        var shown = new HashSet<(int, int, int)>();
        for (var x = Math.Max((int)Math.Floor(-left / size), 0); x < count && left + x * (double)size < ActualWidth; x++)
            for (var y = Math.Max((int)Math.Floor(-top / size), 0); y < count && top + y * (double)size < ActualHeight; y++)
            {
                shown.Add((Zoom, x, y));
                var place = new Rect(left + x * (double)size, top + y * (double)size, size, size);
                if (_images.GetValueOrDefault((Zoom, x, y)) is { } image)
                    dc.DrawImage(image, place);
                else
                    DrawCoarse(dc, x, y, place);
            }
        _shown = shown;
        foreach (var tile in shown)
            Ask(tile);
    }

    /// <summary>まだ届いていない所に、手元にある荒い絵を引き伸ばして出す。</summary>
    private void DrawCoarse(DrawingContext dc, int x, int y, Rect place)
    {
        for (var up = 1; up <= 5 && Zoom - up >= 0; up++)
        {
            if (_images.GetValueOrDefault((Zoom - up, x >> up, y >> up)) is not { } image)
                continue;
            var parts = 1 << up;
            var (w, h) = (image.PixelWidth / parts, image.PixelHeight / parts);
            if (w > 0 && h > 0)
                dc.DrawImage(new CroppedBitmap(image, new Int32Rect((x & (parts - 1)) * w, (y & (parts - 1)) * h, w, h)), place);
            return;
        }
    }

    private async void Ask((int Zoom, int X, int Y) tile)
    {
        if (Tiles is not { } tiles || _images.ContainsKey(tile) || !_asked.Add(tile))
            return;
        try
        {
            var bytes = await tiles.GetAsync(tile.Zoom, tile.X, tile.Y, () => _shown.Contains(tile));
            if (tiles.IsResting)
            {
                TilesMissing?.Invoke(true);
                _retry.Start();
            }
            if (bytes is null)
                return;
            if (!tiles.IsResting)
                TilesMissing?.Invoke(false);
            var image = await Task.Run(() => Decode(bytes));
            if (image is null)
                return;
            if (_images.Count >= MostImages)
                foreach (var old in _images.Keys.Where(k => !_shown.Contains(k) && k.Zoom > 5).Take(MostImages / 2).ToList())
                    _images.Remove(old);
            _images[tile] = image;
            if (_shown.Contains(tile))
                InvalidateVisual();
        }
        finally
        {
            _asked.Remove(tile);
        }
    }

    private static BitmapSource? Decode(byte[] bytes)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            (image.CacheOption, image.StreamSource) = (BitmapCacheOption.OnLoad, new MemoryStream(bytes));
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or ArgumentException)
        {
            return null;
        }
    }

    private static double RadiusOf(MapCluster cluster) => cluster.Items.Count switch { 1 => 8, < 10 => 16, < 100 => 19, < 1000 => 23, < 10000 => 27, _ => 31 };

    private void DrawCluster(DrawingContext dc, MapCluster cluster)
    {
        var (at, radius) = (ToScreen(cluster.X, cluster.Y), RadiusOf(cluster));
        if (at.X < -radius || at.Y < -radius || at.X > ActualWidth + radius || at.Y > ActualHeight + radius)
            return;
        var picked = ReferenceEquals(cluster, _picked);
        if (picked || ReferenceEquals(cluster, _hovered))
            dc.DrawEllipse(null, new Pen((Brush)FindResource("AccentBrush"), 3), at, radius + 4, radius + 4);
        dc.DrawEllipse((Brush)FindResource("AccentBrush"), new Pen(Brushes.White, 2), at, radius, radius);
        if (cluster.Items.Count == 1)
            return;
        var text = new FormattedText(cluster.Items.Count.ToString("N0", CultureInfo.CurrentCulture), CultureInfo.CurrentCulture, FlowDirection.LeftToRight, _face, 13, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(text, new Point(at.X - text.Width / 2, at.Y - text.Height / 2));
    }

    // ---- マウスとキー ----

    private MapCluster? ClusterAt(Point at) =>
        _clusters.FirstOrDefault(c => (ToScreen(c.X, c.Y) - at).Length <= Math.Max(RadiusOf(c), 14)); // 多い丸から

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var at = e.GetPosition(this);
        if (e.ClickCount == 2)
        {
            ZoomBy(+2, at);
            e.Handled = true;
            return;
        }
        (_drag, _moved) = ((at, Center), false);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var at = e.GetPosition(this);
        if (_drag is { } drag)
        {
            var way = at - drag.At;
            if (!_moved && Math.Abs(way.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(way.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _moved = true;
            Cursor = Cursors.SizeAll;
            var world = MapMath.WorldSize(Zoom);
            GoTo(new(drag.Center.X - way.X / world, drag.Center.Y - way.Y / world), Zoom);
            return;
        }
        var over = ClusterAt(at);
        if (!ReferenceEquals(over, _hovered))
        {
            (_hovered, Cursor) = (over, over is null ? null : Cursors.Hand);
            InvalidateVisual();
        }
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_hovered is null)
            return;
        (_hovered, Cursor) = (null, null);
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag is null)
            return;
        var moved = _moved;
        ReleaseMouseCapture(); // OnLostMouseCapture で離す
        if (!moved)
            Pick(ClusterAt(e.GetPosition(this)));
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        var moved = _moved;
        (_drag, _moved, Cursor) = (null, false, null);
        if (moved)
        {
            _picked = null;
            RangeChanged?.Invoke();
            InvalidateVisual();
        }
    }

    internal void Pick(MapCluster? cluster)
    {
        if (cluster is null && _picked is null)
            return;
        _picked = cluster;
        InvalidateVisual();
        ClusterPicked?.Invoke(cluster);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        ZoomBy(Math.Sign(e.Delta), e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var step = 120 / MapMath.WorldSize(Zoom);
        (double X, double Y)? way = e.Key switch
        {
            Key.Left => (-step, 0),
            Key.Right => (step, 0),
            Key.Up => (0, -step),
            Key.Down => (0, step),
            _ => null,
        };
        if (way is { } by)
        {
            _picked = null;
            GoTo(new(Center.X + by.X, Center.Y + by.Y), Zoom);
            RangeChanged?.Invoke();
        }
        else if (e.Key is Key.Add or Key.OemPlus)
            ZoomBy(+1);
        else if (e.Key is Key.Subtract or Key.OemMinus)
            ZoomBy(-1);
        else
            return;
        e.Handled = true;
    }

    protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs e) => InvalidateVisual();

    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
}
