using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>2 枚の絵を重ね、線の左に前・右に後を出す（「試しに変換」の見比べ）。線は、押した所か ← → で動く。</summary>
public sealed class SplitImage : FrameworkElement
{
    private static readonly Pen Line = Frozen();

    public static readonly DependencyProperty BeforeProperty = Register(nameof(Before), typeof(ImageSource), null);
    public static readonly DependencyProperty AfterProperty = Register(nameof(After), typeof(ImageSource), null);
    public static readonly DependencyProperty SplitProperty = Register(nameof(Split), typeof(double), 0.5);
    public static readonly DependencyProperty ActualSizeProperty = Register(nameof(ActualSize), typeof(bool), false);

    public SplitImage()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = Cursors.SizeWE;
    }

    public ImageSource? Before
    {
        get => (ImageSource?)GetValue(BeforeProperty);
        set => SetValue(BeforeProperty, value);
    }

    public ImageSource? After
    {
        get => (ImageSource?)GetValue(AfterProperty);
        set => SetValue(AfterProperty, value);
    }

    /// <summary>線の位置（0〜1）。</summary>
    public double Split
    {
        get => (double)GetValue(SplitProperty);
        set => SetValue(SplitProperty, value);
    }

    /// <summary>縮めずに、真ん中だけを出す。</summary>
    public bool ActualSize
    {
        get => (bool)GetValue(ActualSizeProperty);
        set => SetValue(ActualSizeProperty, value);
    }

    private static DependencyProperty Register(string name, Type type, object? value) =>
        DependencyProperty.Register(name, type, typeof(SplitImage), new FrameworkPropertyMetadata(value, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Pen Frozen()
    {
        var pen = new Pen(Brushes.White, 2);
        pen.Freeze();
        return pen;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        drawing.DrawRectangle(Brushes.Transparent, null, new Rect(RenderSize)); // 絵のない所でも押せるように
        var x = Math.Round(ActualWidth * Split);
        Draw(Before, new Rect(0, 0, x, ActualHeight));
        Draw(After, new Rect(x, 0, Math.Max(0, ActualWidth - x), ActualHeight));
        if (Before is not null)
            drawing.DrawLine(Line, new Point(x, 0), new Point(x, ActualHeight));

        void Draw(ImageSource? picture, Rect part)
        {
            if (picture is null || part.Width <= 0)
                return;
            var scale = ActualSize ? 1 / VisualTreeHelper.GetDpi(this).DpiScaleX : Math.Min(ActualWidth / picture.Width, ActualHeight / picture.Height);
            var (w, h) = (picture.Width * scale, picture.Height * scale);
            drawing.PushClip(new RectangleGeometry(part));
            drawing.DrawImage(picture, new Rect((ActualWidth - w) / 2, (ActualHeight - h) / 2, w, h));
            drawing.Pop();
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        CaptureMouse();
        Follow(e);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (IsMouseCaptured)
            Follow(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) => ReleaseMouseCapture();

    private void Follow(MouseEventArgs e)
    {
        if (ActualWidth > 0)
            Split = Math.Clamp(e.GetPosition(this).X / ActualWidth, 0, 1);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right))
            return;
        Split = Math.Clamp(Split + (e.Key == Key.Left ? -0.05 : 0.05), 0, 1);
        e.Handled = true;
    }
}
