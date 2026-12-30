using System.Windows;
using System.Windows.Media;
using MediaShelf.Playback;

namespace MediaShelf.App.Views;

/// <summary>
/// シークバーの帯。下地・メモリに読み込めている所（薄い色。ここへはすぐ移れる）・再生した所（強調色）を重ねて描く。
/// 位置の計算は、つまみ（幅 <see cref="ThumbWidth"/>）の真ん中と同じにする。
/// </summary>
public sealed class SeekLine : FrameworkElement
{
    /// <summary>つまみの押せる幅（Theme.xaml の SliderKnob）。帯の両はしは、その半分だけ余る。</summary>
    public const double ThumbWidth = 22;

    /// <summary>はしからこの秒数までの読み残しは、はしまで読めているように描く（最初と最後のコマは、0 秒・長さちょうどにはない）。</summary>
    private const double Edge = 1;

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), 0.0);
    public static readonly DependencyProperty RangesProperty = Register<IReadOnlyList<LoadedRange>?>(nameof(Ranges), null);
    public static readonly DependencyProperty LineHeightProperty = Register(nameof(LineHeight), 6.0);
    public static readonly DependencyProperty RestBrushProperty = Register<Brush?>(nameof(RestBrush), null);
    public static readonly DependencyProperty LoadedBrushProperty = Register<Brush?>(nameof(LoadedBrush), null);
    public static readonly DependencyProperty PlayedBrushProperty = Register<Brush?>(nameof(PlayedBrush), null);

    /// <summary>スライダーに付ける、読み込めている所（SeekSlider の帯が描く）。</summary>
    public static readonly DependencyProperty LoadedProperty = DependencyProperty.RegisterAttached(
        "Loaded", typeof(IReadOnlyList<LoadedRange>), typeof(SeekLine), new PropertyMetadata(null));

    public static IReadOnlyList<LoadedRange>? GetLoaded(DependencyObject element) => (IReadOnlyList<LoadedRange>?)element.GetValue(LoadedProperty);

    public static void SetLoaded(DependencyObject element, IReadOnlyList<LoadedRange>? value) => element.SetValue(LoadedProperty, value);

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public IReadOnlyList<LoadedRange>? Ranges { get => (IReadOnlyList<LoadedRange>?)GetValue(RangesProperty); set => SetValue(RangesProperty, value); }
    public double LineHeight { get => (double)GetValue(LineHeightProperty); set => SetValue(LineHeightProperty, value); }
    public Brush? RestBrush { get => (Brush?)GetValue(RestBrushProperty); set => SetValue(RestBrushProperty, value); }
    public Brush? LoadedBrush { get => (Brush?)GetValue(LoadedBrushProperty); set => SetValue(LoadedBrushProperty, value); }
    public Brush? PlayedBrush { get => (Brush?)GetValue(PlayedBrushProperty); set => SetValue(PlayedBrushProperty, value); }

    private static DependencyProperty Register<T>(string name, T initial) =>
        DependencyProperty.Register(name, typeof(T), typeof(SeekLine), new FrameworkPropertyMetadata(initial, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>読み込めている所の、帯の上での左はしと右はし（幅 width）。重なる・つながる所は 1 つにまとめる。</summary>
    public static IReadOnlyList<(double Left, double Right)> Spans(IReadOnlyList<LoadedRange>? ranges, double maximum, double width)
    {
        var spans = new List<(double Left, double Right)>();
        if (ranges is null || maximum <= Edge || width <= ThumbWidth)
            return spans;
        foreach (var (start, end) in ranges)
        {
            var left = start <= Edge ? 0 : At(start, maximum, width);
            var right = end >= maximum - Edge ? width : At(end, maximum, width);
            if (right <= left)
                continue;
            if (spans.Count > 0 && left <= spans[^1].Right + 1)
                spans[^1] = (spans[^1].Left, Math.Max(spans[^1].Right, right));
            else
                spans.Add((left, right));
        }
        return spans;
    }

    private static double At(double value, double maximum, double width) =>
        maximum <= 0 ? 0 : (ThumbWidth / 2) + ((width - ThumbWidth) * Math.Clamp(value / maximum, 0, 1));

    protected override void OnRender(DrawingContext drawing)
    {
        var (width, height) = (ActualWidth, Math.Min(LineHeight, ActualHeight));
        if (width <= 0 || height <= 0)
            return;
        var top = (ActualHeight - height) / 2;
        drawing.PushClip(new RectangleGeometry(new Rect(0, top, width, height), height / 2, height / 2));
        Fill(RestBrush, 0, width);
        foreach (var (left, right) in Spans(Ranges, Maximum, width))
            Fill(LoadedBrush, left, right);
        Fill(PlayedBrush, 0, At(Value, Maximum, width));
        drawing.Pop();

        void Fill(Brush? brush, double left, double right)
        {
            if (brush is not null && right > left)
                drawing.DrawRectangle(brush, null, new Rect(left, top, right - left, height));
        }
    }
}
