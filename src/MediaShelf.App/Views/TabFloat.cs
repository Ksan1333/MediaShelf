using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MediaShelf.App.Views;

/// <summary>
/// 帯の外へ引き出したタブの札（2026-12-16 ユーザー希望「タブ分離がもさつくので直して。理想は、タブの角丸長方形だけがフヨフヨする感じ」）。
/// 前は引き出した瞬間に窓を丸ごと作って窓ごと動かしていた。今はタブの絵を貼った小さな透明の窓だけをマウスについて動かし、窓は離したときに作る。
/// マウスの動きに少し遅れて傾き、止めるとゆれながら落ち着く（<see cref="Sway"/>）。Windows の「アニメーション効果」を切っているときはゆらさない。
/// </summary>
internal sealed class TabFloat : Window
{
    /// <summary>札のまわりの空き（傾いた角と影がはみ出さないように）。</summary>
    private const double Room = 30;

    private readonly Point _grab;
    private readonly TranslateTransform _move = new();
    private readonly RotateTransform _tilt = new();
    private readonly bool _sways = SystemParameters.ClientAreaAnimation;

    private Sway _sway;
    private Point? _cursor;
    private TimeSpan _last;
    private double _time;
    private IntPtr _handle;

    /// <param name="tab">帯のタブ（この場で絵に写す）。</param>
    /// <param name="grab">つかんだ場所の、タブの左上からの位置。</param>
    public TabFloat(FrameworkElement tab, Point grab)
    {
        _grab = grab;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        (Left, Top) = (-10000, -10000); // 位置を決める前に、左上に一瞬出ないように
        (Width, Height) = (tab.ActualWidth + Room * 2, tab.ActualHeight + Room * 2);
        Content = new Border
        {
            Margin = new Thickness(Room),
            CornerRadius = new CornerRadius(9),
            Background = Brush("Surface3Brush", Color.FromRgb(0x3A, 0x3A, 0x3E)),
            BorderBrush = Brush("AccentBrush", Color.FromRgb(0x0A, 0x84, 0xFF)),
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 5, Direction = 270, Opacity = 0.5 },
            Child = new Image { Source = Picture(tab), Stretch = Stretch.Fill, Margin = new Thickness(-1) },
            RenderTransformOrigin = new Point(grab.X / Math.Max(1, tab.ActualWidth), grab.Y / Math.Max(1, tab.ActualHeight)),
            RenderTransform = new TransformGroup { Children = { _tilt, _move } },
            CacheMode = null,
        };
    }

    /// <summary>札を出し、マウスについて動かし始める。tick は描くたび（帯に重なったかを見る）。</summary>
    public void Start(Action tick)
    {
        Show();
        Follow();
        CompositionTarget.Rendering += OnRendering;
        Closed += (_, _) => CompositionTarget.Rendering -= OnRendering;
        void OnRendering(object? sender, EventArgs e)
        {
            var now = e is RenderingEventArgs r ? r.RenderingTime : TimeSpan.Zero;
            if (now == _last)
                return; // 同じこまで 2 回来る
            var seconds = _last == default ? 0 : Math.Min(0.05, (now - _last).TotalSeconds);
            _last = now;
            _time += seconds;
            var before = _cursor;
            Follow();
            if (_sways && _cursor is { } at)
            {
                _sway = _sway.Next(before is { } from ? at - from : default, seconds);
                _move.X = _sway.X;
                _move.Y = _sway.Y + Math.Sin(_time * 4.2) * 1.8; // 止まっていても、ゆっくり上下する
                _tilt.Angle = _sway.Angle + Math.Sin(_time * 3.1) * 0.8;
            }
            tick();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        _handle = new WindowInteropHelper(this).Handle;
        // マウスを素通しし、前に出ても今の窓を裏にしない（Alt+Tab にも出さない）
        SetWindowLong(_handle, GwlExStyle, GetWindowLong(_handle, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate);
    }

    /// <summary>つかんだ場所がマウスの下に来るように置く。</summary>
    private void Follow()
    {
        if (_handle == IntPtr.Zero || !GetCursorPos(out var cursor))
            return;
        var scale = VisualTreeHelper.GetDpi(this);
        _cursor = new Point(cursor.X / scale.DpiScaleX, cursor.Y / scale.DpiScaleY);
        SetWindowPos(_handle, IntPtr.Zero, cursor.X - (int)Math.Round((_grab.X + Room) * scale.DpiScaleX), cursor.Y - (int)Math.Round((_grab.Y + Room) * scale.DpiScaleY),
            0, 0, SwpNoSize | SwpNoZOrder | SwpNoActivate);
    }

    /// <summary>離したあと: すっと薄くなって消える（新しい窓が描けるまでのつなぎにもなる）。</summary>
    public void FadeOut()
    {
        var fade = new DoubleAnimation(0, new Duration(TimeSpan.FromMilliseconds(_sways ? 130 : 1)));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>タブの今の見た目を絵に写す（動いている途中のずれは入れない）。</summary>
    private static BitmapSource Picture(FrameworkElement tab)
    {
        var scale = VisualTreeHelper.GetDpi(tab);
        var bitmap = new RenderTargetBitmap(Math.Max(1, (int)Math.Ceiling(tab.ActualWidth * scale.DpiScaleX)), Math.Max(1, (int)Math.Ceiling(tab.ActualHeight * scale.DpiScaleY)),
            scale.PixelsPerInchX, scale.PixelsPerInchY, PixelFormats.Pbgra32);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new VisualBrush(tab) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }, null, new Rect(0, 0, tab.ActualWidth, tab.ActualHeight));
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static Brush Brush(string key, Color fallback)
    {
        if (Application.Current?.TryFindResource(key) is Brush found)
            return found;
        var brush = new SolidColorBrush(fallback);
        brush.Freeze();
        return brush;
    }

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x1;
    private const uint SwpNoZOrder = 0x4;
    private const uint SwpNoActivate = 0x10;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
}

/// <summary>
/// 札のゆれ（ばね）。マウスが動いた分の一部だけ遅れ、ばねで戻りながら少し行き過ぎる。札そのものはマウスから離れない（ずれは <see cref="Limit"/> まで）。
/// </summary>
/// <param name="X">マウスの下の場所からの、今のずれ。</param>
internal readonly record struct Sway(double X, double Y, double SpeedX, double SpeedY)
{
    /// <summary>ずれの上限（これより遅れると、もたついて見える）。</summary>
    internal const double Limit = 12;

    /// <summary>動いた分のうち、遅れる割合。</summary>
    private const double Drag = 0.22;

    /// <summary>ばねの速さ（1 秒あたりの角度）と、止まりやすさ（1 で行き過ぎない）。</summary>
    private const double Frequency = 15;
    private const double Damping = 0.34;

    /// <summary>横のずれに合わせた傾き（度）。</summary>
    public double Angle => -X / Limit * 5;

    public Sway Next(Vector moved, double seconds)
    {
        var (x, y, speedX, speedY) = (Clamp(X - moved.X * Drag), Clamp(Y - moved.Y * Drag), SpeedX, SpeedY);
        // こまが抜けても発散しないように、細かく刻む
        const double step = 1.0 / 240;
        for (var left = seconds; left > 0; left -= step)
        {
            var dt = Math.Min(step, left);
            speedX += (-Frequency * Frequency * x - 2 * Damping * Frequency * speedX) * dt;
            speedY += (-Frequency * Frequency * y - 2 * Damping * Frequency * speedY) * dt;
            x = Clamp(x + speedX * dt);
            y = Clamp(y + speedY * dt);
        }
        return new Sway(x, y, speedX, speedY);
    }

    private static double Clamp(double value) => Math.Clamp(value, -Limit, Limit);
}
