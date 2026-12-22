using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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

    /// <summary>下の端に重ねているもの（進み具合のパネルなど）の高さ。その分だけブラウザを短くする。</summary>
    public static readonly DependencyProperty BottomRoomProperty = DependencyProperty.RegisterAttached("BottomRoom", typeof(double), typeof(BrowserFrame),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.Inherits, (d, _) => (d as BrowserFrame)?.InvalidateArrange()));

    public static void SetIsCovered(DependencyObject element, bool value) => element.SetValue(IsCoveredProperty, value);

    public static bool GetIsCovered(DependencyObject element) => (bool)element.GetValue(IsCoveredProperty);

    public static void SetBottomRoom(DependencyObject element, double value) => element.SetValue(BottomRoomProperty, value);

    public static double GetBottomRoom(DependencyObject element) => (double)element.GetValue(BottomRoomProperty);

    /// <summary>
    /// 下に空ける高さ。部品が出ている間は縮めない（ブラウザの高さが変わるたびに、画面の高さで作るサイトが伸び縮みするため）。
    /// 縮めるのは、部品が消えた（room が 0）ときと、裏の作業の列を開く・閉じるとき。last は前に空けた高さと、そのときの列の開き方。
    /// </summary>
    public static double HeldRoom(double room, bool jobsOpen, (double Room, bool JobsOpen) last) =>
        room > 0 && jobsOpen == last.JobsOpen ? Math.Max(room, last.Room) : room;

    /// <summary>画面の外で動かしているときの、いちばん小さい大きさ（狭いと、一覧の作りが変わるサイトがある）。</summary>
    private static readonly Size AsideSize = new(1280, 900);

    /// <summary>窓の左の外。</summary>
    private const double AsideAt = -20000;

    /// <summary>これより低くはしない（下の端を空けるとき）。</summary>
    private const double MinHeightLeft = 120;

    public BrowserFrame(WebView2 view)
    {
        Child = view;
        UpdateVisibility();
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
            : new Rect(0, 0, arrangeSize.Width, Math.Max(Math.Min(MinHeightLeft, arrangeSize.Height), arrangeSize.Height - GetBottomRoom(this))));
        return arrangeSize;
    }
}
