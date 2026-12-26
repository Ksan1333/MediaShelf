using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>つかんだ所（角は 2 つの組）。</summary>
[Flags]
public enum CropGrip { None = 0, Left = 1, Top = 2, Right = 4, Bottom = 8, All = 15 }

/// <summary>編集する絵と、その上の切り抜きの枠。角・辺をつかんで大きさを、中をつかんで場所を変える。</summary>
public sealed class CropFrame : FrameworkElement
{
    private const double Room = 26, Reach = 16, Knob = 7;

    /// <summary>これより細くしない（絵の幅・高さに対して）。</summary>
    private const double Least = 0.02;

    public static readonly DependencyProperty PictureProperty = DependencyProperty.Register(nameof(Picture), typeof(ImageSource), typeof(CropFrame),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty CropProperty = DependencyProperty.Register(nameof(Crop), typeof(CropArea), typeof(CropFrame),
        new FrameworkPropertyMetadata(CropArea.All, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    /// <summary>枠の比（点の数で、横 ÷ 縦）。自由なら 0。</summary>
    public static readonly DependencyProperty AspectProperty = DependencyProperty.Register(nameof(Aspect), typeof(double), typeof(CropFrame));

    private static readonly Brush Shade = Frozen(new SolidColorBrush(Color.FromArgb(0xA6, 0, 0, 0)));
    private static readonly Pen Edge = Frozen(new Pen(Brushes.White, 1.5));
    private static readonly Pen Thirds = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x66, 255, 255, 255)), 1));

    private (CropGrip Grip, Point At, CropArea From)? _drag;

    public CropFrame()
    {
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        ClipToBounds = true;
    }

    /// <summary>つかんで動かし終えた。</summary>
    public event EventHandler? Dragged;

    public ImageSource? Picture { get => (ImageSource?)GetValue(PictureProperty); set => SetValue(PictureProperty, value); }

    public CropArea Crop { get => (CropArea)GetValue(CropProperty); set => SetValue(CropProperty, value); }

    public double Aspect { get => (double)GetValue(AspectProperty); set => SetValue(AspectProperty, value); }

    private static T Frozen<T>(T one) where T : Freezable
    {
        one.Freeze();
        return one;
    }

    /// <summary>絵を描く所（まわりに、つまみの分の余白を空ける）。</summary>
    internal Rect PictureRect
    {
        get
        {
            if (Picture is not { Width: > 0, Height: > 0 } picture)
                return Rect.Empty;
            var (w, h) = (Math.Max(1, ActualWidth - (Room * 2)), Math.Max(1, ActualHeight - (Room * 2)));
            var scale = Math.Min(w / picture.Width, h / picture.Height);
            var size = new Size(picture.Width * scale, picture.Height * scale);
            return new(new Point((ActualWidth - size.Width) / 2, (ActualHeight - size.Height) / 2), size);
        }
    }

    private Rect CropRect(Rect place) => new(place.X + (Crop.X * place.Width), place.Y + (Crop.Y * place.Height), Crop.Width * place.Width, Crop.Height * place.Height);

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // どこでもマウスを受ける
        var place = PictureRect;
        if (place.IsEmpty)
            return;
        drawing.DrawImage(Picture, place);
        var frame = CropRect(place);
        if (Crop != CropArea.All)
            drawing.DrawGeometry(Shade, null, new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(place), new RectangleGeometry(frame)));
        if (_drag is not null || Crop != CropArea.All)
            for (var i = 1; i < 3; i++)
            {
                var (x, y) = (frame.X + (frame.Width * i / 3), frame.Y + (frame.Height * i / 3));
                drawing.DrawLine(Thirds, new(x, frame.Top), new(x, frame.Bottom));
                drawing.DrawLine(Thirds, new(frame.Left, y), new(frame.Right, y));
            }
        drawing.DrawRectangle(null, Edge, frame);
        foreach (var corner in new[] { frame.TopLeft, frame.TopRight, frame.BottomLeft, frame.BottomRight })
            drawing.DrawEllipse(Brushes.White, null, corner, Knob, Knob);
    }

    /// <summary>その点でつかめる所。</summary>
    internal CropGrip GripAt(Point at)
    {
        var place = PictureRect;
        if (place.IsEmpty)
            return CropGrip.None;
        var frame = CropRect(place);
        if (!Rect.Inflate(frame, Reach, Reach).Contains(at))
            return CropGrip.None;
        // 小さい枠でも中をつかめるように、辺の幅は枠の 4 分の 1 まで
        var (rx, ry) = (Math.Min(Reach, frame.Width / 4), Math.Min(Reach, frame.Height / 4));
        var grip = CropGrip.None;
        if (at.X < frame.Left + rx)
            grip |= CropGrip.Left;
        else if (at.X > frame.Right - rx)
            grip |= CropGrip.Right;
        if (at.Y < frame.Top + ry)
            grip |= CropGrip.Top;
        else if (at.Y > frame.Bottom - ry)
            grip |= CropGrip.Bottom;
        return grip == CropGrip.None ? CropGrip.All : grip;
    }

    private static Cursor CursorOf(CropGrip grip) => grip switch
    {
        CropGrip.None => Cursors.Arrow,
        CropGrip.All => Cursors.SizeAll,
        CropGrip.Left or CropGrip.Right => Cursors.SizeWE,
        CropGrip.Top or CropGrip.Bottom => Cursors.SizeNS,
        CropGrip.Left | CropGrip.Top or CropGrip.Right | CropGrip.Bottom => Cursors.SizeNWSE,
        _ => Cursors.SizeNESW,
    };

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var at = e.GetPosition(this);
        if (GripAt(at) is var grip && grip == CropGrip.None)
            return;
        _drag = (grip, at, Crop);
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var at = e.GetPosition(this);
        if (_drag is not { } drag)
        {
            Cursor = CursorOf(GripAt(at));
            return;
        }
        var place = PictureRect;
        if (place.IsEmpty)
            return;
        SetCurrentValue(CropProperty, Drag(drag.From, drag.Grip, (at.X - drag.At.X) / place.Width, (at.Y - drag.At.Y) / place.Height, Aspect * place.Height / place.Width));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (_drag is null)
            return;
        _drag = null;
        InvalidateVisual();
        Dragged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>つかんだ所を (dx, dy) 動かした枠。どれも絵の幅・高さを 1 とした値。絵の外へは出ない。</summary>
    /// <param name="aspect">枠の横 ÷ 縦（同じく 1 とした値での比）。0 なら自由。</param>
    internal static CropArea Drag(CropArea start, CropGrip grip, double dx, double dy, double aspect)
    {
        if (grip == CropGrip.All)
            return start with { X = Math.Clamp(start.X + dx, 0, 1 - start.Width), Y = Math.Clamp(start.Y + dy, 0, 1 - start.Height) };
        var (left, top, right, bottom) = (start.X, start.Y, start.X + start.Width, start.Y + start.Height);
        if (grip.HasFlag(CropGrip.Left))
            left = Math.Clamp(left + dx, 0, right - Least);
        if (grip.HasFlag(CropGrip.Right))
            right = Math.Clamp(right + dx, left + Least, 1);
        if (grip.HasFlag(CropGrip.Top))
            top = Math.Clamp(top + dy, 0, bottom - Least);
        if (grip.HasFlag(CropGrip.Bottom))
            bottom = Math.Clamp(bottom + dy, top + Least, 1);
        if (aspect <= 0)
            return new(left, top, right - left, bottom - top);

        var sides = (grip & (CropGrip.Left | CropGrip.Right)) != 0;
        var ends = (grip & (CropGrip.Top | CropGrip.Bottom)) != 0;
        // 動かさない側（辺をつかんだときの、もう片方の向きは真ん中）
        var x = !sides ? start.X + (start.Width / 2) : grip.HasFlag(CropGrip.Left) ? right : left;
        var y = !ends ? start.Y + (start.Height / 2) : grip.HasFlag(CropGrip.Top) ? bottom : top;
        var roomX = !sides ? 2 * Math.Min(x, 1 - x) : grip.HasFlag(CropGrip.Left) ? x : 1 - x;
        var roomY = !ends ? 2 * Math.Min(y, 1 - y) : grip.HasFlag(CropGrip.Top) ? y : 1 - y;
        var width = sides && ends ? Math.Max(right - left, (bottom - top) * aspect) : sides ? right - left : (bottom - top) * aspect;
        width = Math.Min(Math.Max(width, Math.Max(Least, Least * aspect)), Math.Min(roomX, roomY * aspect));
        var height = width / aspect;
        return new(!sides ? x - (width / 2) : grip.HasFlag(CropGrip.Left) ? x - width : x, !ends ? y - (height / 2) : grip.HasFlag(CropGrip.Top) ? y - height : y, width, height);
    }
}
