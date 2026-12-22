using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace MediaShelf.App.Collect;

/// <summary>
/// サイトのブラウザを入れる枠。ブラウザは別の窓なので、WPF の部品を上に重ねても、必ずブラウザが前に描かれる
/// （動画を重ねると再生バーの所だけページが見える、など）。重ねる側は、この枠の 2 つの添付プロパティで場所を空けさせる。
/// どちらも、サイトの画面を置く場所（ShellView の CollectHost など）に付ければ、中のブラウザ全部に効く。
/// </summary>
internal sealed class BrowserFrame : Decorator
{
    /// <summary>画面の全体に何かを重ねている（動画・ビューア・音声のシート・幕）。ブラウザを隠す。</summary>
    public static readonly DependencyProperty IsCoveredProperty = DependencyProperty.RegisterAttached("IsCovered", typeof(bool), typeof(BrowserFrame),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits, (d, _) => (d as BrowserFrame)?.UpdateVisibility()));

    /// <summary>一部に重ねているもの（進み具合のパネルなど）。その場所だけ、ブラウザに穴を開けて見せる。</summary>
    public static readonly DependencyProperty CoversProperty = DependencyProperty.RegisterAttached("Covers", typeof(IReadOnlyList<FrameworkElement>), typeof(BrowserFrame),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits, (d, _) => (d as BrowserFrame)?.UpdateHoles()));

    public static void SetIsCovered(DependencyObject element, bool value) => element.SetValue(IsCoveredProperty, value);

    public static bool GetIsCovered(DependencyObject element) => (bool)element.GetValue(IsCoveredProperty);

    public static void SetCovers(DependencyObject element, IReadOnlyList<FrameworkElement>? value) => element.SetValue(CoversProperty, value);

    public static IReadOnlyList<FrameworkElement>? GetCovers(DependencyObject element) => (IReadOnlyList<FrameworkElement>?)element.GetValue(CoversProperty);

    /// <summary>画面の外で動かしているときの、いちばん小さい大きさ（狭いと、一覧の作りが変わるサイトがある）。</summary>
    private static readonly Size AsideSize = new(1280, 900);

    /// <summary>窓の左の外。</summary>
    private const double AsideAt = -20000;

    /// <summary>穴の角の丸さ（重ねるカードの CornerRadius と同じ）。</summary>
    private const double HoleRadius = 14;

    private readonly WebView2 _view;
    private List<Int32Rect> _holes = [];
    private nint _holed;

    public BrowserFrame(WebView2 view)
    {
        Child = _view = view;
        UpdateVisibility();
        Loaded += (_, _) =>
        {
            LayoutUpdated -= OnLayoutUpdated;
            LayoutUpdated += OnLayoutUpdated;
        };
        Unloaded += (_, _) => LayoutUpdated -= OnLayoutUpdated;
    }

    /// <summary>
    /// 画面の外へずらして、動かし続ける（作品の一覧を自分で並べて出している間）。隠すとページが止まり、作品を読めなくなるサイトがあるので、隠さない。
    /// </summary>
    public bool IsAside
    {
        get;
        set
        {
            if (field == value)
                return;
            field = value;
            KeyboardNavigation.SetTabNavigation(this, value ? KeyboardNavigationMode.None : KeyboardNavigationMode.Continue); // 見えないページへ Tab で入らない
            InvalidateArrange();
        }
    }

    private void UpdateVisibility() => Visibility = GetIsCovered(this) ? Visibility.Hidden : Visibility.Visible;

    protected override Size MeasureOverride(Size constraint)
    {
        Child?.Measure(constraint);
        return default;
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        Child?.Arrange(IsAside
            ? new Rect(AsideAt, 0, Math.Max(AsideSize.Width, arrangeSize.Width), Math.Max(AsideSize.Height, arrangeSize.Height))
            : new Rect(arrangeSize));
        return arrangeSize;
    }

    // ---- 重ねたものの穴 ----

    private void OnLayoutUpdated(object? sender, EventArgs e) => UpdateHoles();

    /// <summary>今開けている穴（ブラウザの左上から。物理ピクセル）。</summary>
    internal IReadOnlyList<Int32Rect> Holes => _holes;

    /// <summary>
    /// 重ねた部品の場所だけ、ブラウザの窓を切り抜く。ブラウザの大きさは変えない（高さを縮めていたときは、パネルの行が増減するたびに、
    /// 画面の高さで作るサイトが伸び縮みしていた。2026-12-22 ユーザー指摘）。
    /// </summary>
    private void UpdateHoles()
    {
        var handle = _view.Handle;
        if (handle == 0)
            return;
        var holes = FindHoles();
        if (handle == _holed ? holes.SequenceEqual(_holes) : holes.Count == 0)
            return;
        (_holes, _holed) = (holes, handle);
        if (holes.Count == 0)
        {
            _ = SetWindowRgn(handle, 0, true);
            return;
        }
        var corner = (int)Math.Round(HoleRadius * 2 * VisualTreeHelper.GetDpi(this).DpiScaleX);
        var region = CreateRectRgn(0, 0, short.MaxValue, short.MaxValue); // 窓の大きさが変わっても、作り直さなくてよいように広く取る
        foreach (var hole in holes)
        {
            var part = CreateRoundRectRgn(hole.X, hole.Y, hole.X + hole.Width + 1, hole.Y + hole.Height + 1, corner, corner);
            _ = CombineRgn(region, region, part, RgnDiff);
            _ = DeleteObject(part);
        }
        if (SetWindowRgn(handle, region, true) == 0) // うまくいけば、region は Windows のものになる
            _ = DeleteObject(region);
    }

    private List<Int32Rect> FindHoles()
    {
        if (IsAside || !IsVisible || GetCovers(this) is not { } covers || PresentationSource.FromVisual(this) is not { } source)
            return [];
        var dpi = VisualTreeHelper.GetDpi(this);
        var holes = new List<Int32Rect>();
        foreach (var part in covers)
        {
            if (!part.IsVisible || PresentationSource.FromVisual(part) != source)
                continue;
            var place = part.TransformToVisual(this).TransformBounds(new Rect(part.RenderSize));
            if (!place.IntersectsWith(new Rect(RenderSize)))
                continue;
            var (left, top) = ((int)Math.Round(place.X * dpi.DpiScaleX), (int)Math.Round(place.Y * dpi.DpiScaleY));
            holes.Add(new Int32Rect(left, top, (int)Math.Round(place.Right * dpi.DpiScaleX) - left, (int)Math.Round(place.Bottom * dpi.DpiScaleY) - top));
        }
        return holes;
    }

    private const int RgnDiff = 4;

    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint window, nint region, bool redraw);

    [DllImport("gdi32.dll")] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);

    [DllImport("gdi32.dll")] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint to, nint first, nint second, int mode);

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
}
