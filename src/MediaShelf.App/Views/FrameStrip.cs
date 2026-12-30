using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>編集の下の帯。コマを並べ、前後を切るつまみと、見せているコマの線を出す。動画では、コマの代わりに 1/1000 秒の目盛りで動かす。</summary>
public sealed class FrameStrip : FrameworkElement
{
    /// <summary>つまみの幅、つかめる幅（つまみの外側・内側に足す分）、上下に空ける所（線がはみ出す分）。</summary>
    private const double Grip = 13, Reach = 9, Edge = 5;

    private static readonly FrameworkPropertyMetadataOptions Draws = FrameworkPropertyMetadataOptions.AffectsRender;

    public static readonly DependencyProperty TilesProperty = DependencyProperty.Register(nameof(Tiles), typeof(IReadOnlyList<ImageSource>), typeof(FrameStrip), new FrameworkPropertyMetadata(null, Draws));
    public static readonly DependencyProperty CountProperty = DependencyProperty.Register(nameof(Count), typeof(int), typeof(FrameStrip), new FrameworkPropertyMetadata(0, Draws));
    public static readonly DependencyProperty LeastProperty = DependencyProperty.Register(nameof(Least), typeof(int), typeof(FrameStrip), new PropertyMetadata(2));
    public static readonly DependencyProperty FirstProperty = DependencyProperty.Register(nameof(First), typeof(int), typeof(FrameStrip), new FrameworkPropertyMetadata(0, Draws | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty LastProperty = DependencyProperty.Register(nameof(Last), typeof(int), typeof(FrameStrip), new FrameworkPropertyMetadata(0, Draws | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty AtProperty = DependencyProperty.Register(nameof(At), typeof(int), typeof(FrameStrip), new FrameworkPropertyMetadata(0, Draws));

    private static readonly Brush Shade = Frozen(new SolidColorBrush(Color.FromArgb(0xA6, 0, 0, 0)));

    /// <summary>つかんでいる所。Away は、つかんだ点とつまみの境目のずれ。</summary>
    private (StripGrip Grip, double Away)? _drag;

    /// <summary>つかんで動かし終えた。</summary>
    public event EventHandler? Dragged;

    /// <summary>帯の中を押した・なぞった（コマの番号）。</summary>
    public event EventHandler<int>? Sought;

    public IReadOnlyList<ImageSource>? Tiles { get => (IReadOnlyList<ImageSource>?)GetValue(TilesProperty); set => SetValue(TilesProperty, value); }

    /// <summary>コマの数。</summary>
    public int Count { get => (int)GetValue(CountProperty); set => SetValue(CountProperty, value); }

    /// <summary>少なくとも残すコマの数。</summary>
    public int Least { get => (int)GetValue(LeastProperty); set => SetValue(LeastProperty, value); }

    /// <summary>使う最初・最後のコマ。</summary>
    public int First { get => (int)GetValue(FirstProperty); set => SetValue(FirstProperty, value); }

    public int Last { get => (int)GetValue(LastProperty); set => SetValue(LastProperty, value); }

    /// <summary>見せているコマ。</summary>
    public int At { get => (int)GetValue(AtProperty); set => SetValue(AtProperty, value); }

    private static T Frozen<T>(T one) where T : Freezable
    {
        one.Freeze();
        return one;
    }

    /// <summary>コマを並べる所。両はしに、つまみの分を空ける。</summary>
    private Rect Band => new(Grip, Edge, Math.Max(1, ActualWidth - (Grip * 2)), Math.Max(1, ActualHeight - (Edge * 2)));

    /// <summary>コマの境目（0〜Count）の横の場所。</summary>
    internal double XOf(double boundary) => Band.X + (Band.Width * boundary / Math.Max(1, Count));

    private double BoundaryAt(double x) => (x - Band.X) / Band.Width * Count;

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize));
        if (Count == 0)
            return;
        var band = Band;
        drawing.PushClip(new RectangleGeometry(band, 4, 4));
        if (Tiles is { Count: > 0 } tiles)
        {
            var width = Math.Max(8, band.Height * tiles[0].Width / tiles[0].Height);
            for (var x = 0d; x < band.Width; x += width)
                drawing.DrawImage(tiles[Math.Clamp((int)((x + (width / 2)) / band.Width * tiles.Count), 0, tiles.Count - 1)], new Rect(band.X + x, band.Y, width, band.Height));
        }
        var (left, right) = (XOf(First), XOf(Last + 1));
        drawing.DrawRectangle(Shade, null, new Rect(band.X, band.Y, left - band.X, band.Height));
        drawing.DrawRectangle(Shade, null, new Rect(right, band.Y, band.Right - right, band.Height));
        drawing.Pop();

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.DodgerBlue;
        drawing.DrawRectangle(accent, null, new Rect(left, band.Y - 2, right - left, 3));
        drawing.DrawRectangle(accent, null, new Rect(left, band.Bottom - 1, right - left, 3));
        foreach (var x in new[] { left - Grip, right })
        {
            drawing.DrawRoundedRectangle(accent, null, new Rect(x, band.Y - 2, Grip, band.Height + 4), 4, 4);
            drawing.DrawRectangle(Brushes.White, null, new Rect(x + (Grip / 2) - 1, band.Y + (band.Height / 2) - 9, 2, 18));
        }
        drawing.DrawRoundedRectangle(Brushes.White, null, new Rect(XOf(At + 0.5) - 1.5, 0, 3, ActualHeight), 1.5, 1.5);
    }

    /// <summary>その点でつかむ所。つまみは枠の外側に付くので、短く切っても 2 つは重ならない。</summary>
    internal StripGrip GripAt(double x)
    {
        var (left, right) = (XOf(First), XOf(Last + 1));
        var inside = Math.Min(Reach, (right - left) / 4);
        return x >= left - Grip - Reach && x <= left + inside ? StripGrip.First : x >= right - inside && x <= right + Grip + Reach ? StripGrip.Last : StripGrip.Seek;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Count == 0)
            return;
        var x = e.GetPosition(this).X;
        var grip = GripAt(x);
        _drag = (grip, grip == StripGrip.Seek ? 0 : x - XOf(grip == StripGrip.First ? First : Last + 1));
        CaptureMouse();
        DragTo(x);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var x = e.GetPosition(this).X;
        if (_drag is null)
            Cursor = GripAt(x) == StripGrip.Seek ? Cursors.Arrow : Cursors.SizeWE;
        else
            DragTo(x);
    }

    private void DragTo(double x)
    {
        if (_drag is not { } drag)
            return;
        var boundary = BoundaryAt(x - drag.Away);
        if (drag.Grip == StripGrip.Seek)
        {
            Sought?.Invoke(this, Math.Clamp((int)Math.Floor(boundary), 0, Count - 1));
            return;
        }
        var (property, now, next) = drag.Grip == StripGrip.First
            ? (FirstProperty, First, Math.Clamp((int)Math.Round(boundary), 0, Math.Max(0, Last + 1 - Least)))
            : (LastProperty, Last, Math.Clamp((int)Math.Round(boundary) - 1, Math.Min(First + Least - 1, Count - 1), Count - 1));
        if (next != now)
            SetCurrentValue(property, next);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag is not { } drag)
            return;
        _drag = null;
        if (drag.Grip != StripGrip.Seek)
            Dragged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>帯のつかんだ所。</summary>
public enum StripGrip { Seek, First, Last }
