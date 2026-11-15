using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// スライダーの押し方（2026-11-08 ユーザー指摘「シークバーが押しづらい」）: 帯のどこを押してもその位置へ移り、そのまま離すまでドラッグできる。
/// WPF の IsMoveToPointEnabled は押した位置へ移るだけで、つまみを掴み直さないとドラッグできない。
/// ScrubTarget を渡すと、ドラッグの間だけ再生の位置の知らせを止めてもらう（つまみが今の再生位置へ引き戻されない）。
/// </summary>
public static class SliderPress
{
    public static readonly DependencyProperty IsEnabledProperty = DependencyProperty.RegisterAttached(
        "IsEnabled", typeof(bool), typeof(SliderPress), new PropertyMetadata(false, OnIsEnabledChanged));

    public static readonly DependencyProperty ScrubTargetProperty = DependencyProperty.RegisterAttached(
        "ScrubTarget", typeof(IScrubTarget), typeof(SliderPress), new PropertyMetadata(null));

    public static bool GetIsEnabled(DependencyObject element) => (bool)element.GetValue(IsEnabledProperty);

    public static void SetIsEnabled(DependencyObject element, bool value) => element.SetValue(IsEnabledProperty, value);

    public static IScrubTarget? GetScrubTarget(DependencyObject element) => (IScrubTarget?)element.GetValue(ScrubTargetProperty);

    public static void SetScrubTarget(DependencyObject element, IScrubTarget? value) => element.SetValue(ScrubTargetProperty, value);

    private static void OnIsEnabledChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not Slider slider)
            return;
        // 2026-11-15 ユーザー指摘「シークバーはまだはずれる。つまみがついてこなくなる」: Slider は IsMoveToPointEnabled のとき、帯（つまみ以外）を押すと
        // 自分の OnPreviewMouseLeftButtonDown でその位置へ移って Handled にする。ふつうの += ではこちらが呼ばれず、つまみを押したときしかドラッグできなかった。
        // 処理済みの知らせも受ける（handledEventsToo）。
        slider.RemoveHandler(UIElement.PreviewMouseLeftButtonDownEvent, DownHandler);
        slider.RemoveHandler(UIElement.PreviewMouseMoveEvent, MoveHandler);
        slider.RemoveHandler(UIElement.PreviewMouseLeftButtonUpEvent, UpHandler);
        slider.LostMouseCapture -= OnLost;
        if (e.NewValue is not true)
            return;
        slider.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent, DownHandler, handledEventsToo: true);
        slider.AddHandler(UIElement.PreviewMouseMoveEvent, MoveHandler, handledEventsToo: true);
        slider.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent, UpHandler, handledEventsToo: true);
        slider.LostMouseCapture += OnLost;
    }

    // 2026-11-15 ユーザー指摘「動画ビュワーのシークバーをクリックするとクリックが外れちゃうので、クリックしたままスライドするとシークできたりしてほしい」:
    // 押したあと、マウスのつかみ（キャプチャ）がほかのウィンドウ（映像を描く mpv のウィンドウなど）に外されると、ドラッグが止まっていた。
    // 押している間は、つかみが外れても、ボタンとカーソルの位置を直接見て離すまで追いかける（WPF のマウスの知らせに頼らない）。

    private static readonly MouseButtonEventHandler DownHandler = OnDown;
    private static readonly MouseEventHandler MoveHandler = OnMove;
    private static readonly MouseButtonEventHandler UpHandler = OnUp;

    /// <summary>テスト用: 今ドラッグしているか。</summary>
    public static bool IsDragging(Slider slider) => ReferenceEquals(_dragging, slider);

    /// <summary>ドラッグ中のスライダー（同時に 1 つだけ）と、カーソルを見るタイマー。</summary>
    private static Slider? _dragging;

    private static readonly System.Windows.Threading.DispatcherTimer Watch = CreateWatch();

    private static System.Windows.Threading.DispatcherTimer CreateWatch()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) => WatchDrag();
        return timer;
    }

    private static void OnDown(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        if (_dragging is not null)
            EndDrag();
        _dragging = slider;
        var captured = slider.CaptureMouse(); // つかめなくても、下のタイマーで追いかける
        Log(slider, $"押した つかみ={captured}");
        GetScrubTarget(slider)?.BeginScrub();
        MoveTo(slider, e.GetPosition(TrackOf(slider) ?? (IInputElement)slider));
        Watch.Start();
        e.Handled = true;
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        var slider = (Slider)sender;
        if (ReferenceEquals(slider, _dragging) && e.LeftButton == MouseButtonState.Pressed && TrackOf(slider) is { } track)
            MoveTo(slider, e.GetPosition(track));
    }

    private static void OnUp(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        if (!ReferenceEquals(slider, _dragging))
            return;
        if (TrackOf(slider) is { } track)
            MoveTo(slider, e.GetPosition(track));
        EndDrag("離した");
        e.Handled = true;
    }

    /// <summary>つかみが外れた: ボタンを離していればドラッグを終える。押したままなら、タイマーで追いかけ続ける。</summary>
    private static void OnLost(object sender, MouseEventArgs e)
    {
        if (!ReferenceEquals(sender, _dragging))
            return;
        var down = IsLeftButtonDown();
        Log((Slider)sender, $"つかみが外れた ボタン={(down ? "押したまま" : "離した")} 今のつかみ={Mouse.Captured?.GetType().Name ?? "なし"}");
        if (!down)
            EndDrag("つかみが外れてボタンも離していた");
    }

    /// <summary>押している間、カーソルの位置へつまみを動かす。離したら終える。</summary>
    private static void WatchDrag()
    {
        if (_dragging is not { } slider || !slider.IsVisible || PresentationSource.FromVisual(slider) is null)
        {
            EndDrag("見えなくなった");
            return;
        }
        // 2026-11-15 ユーザー指摘「どっちもなおってない」: つかんだままでも WPF のマウスの移動が届かないことがあるらしい。つかみに関係なく、いつもカーソルを追う
        if (TrackOf(slider) is { } track && GetCursorPos(out var cursor))
            MoveTo(slider, track.PointFromScreen(new Point(cursor.X, cursor.Y)));
        if (!IsLeftButtonDown())
            EndDrag("ボタンを離した（タイマー）");
    }

    private static void EndDrag(string reason = "別のスライダーを押した")
    {
        Watch.Stop();
        if (_dragging is not { } slider)
            return;
        Log(slider, "ドラッグ終わり: " + reason);
        _dragging = null;
        if (slider.IsMouseCaptured)
            slider.ReleaseMouseCapture();
        GetScrubTarget(slider)?.EndScrub();
    }

    /// <summary>調べるための記録（crash.log）。シークバーのドラッグが途中で止まる原因を、実機の記録から探す。</summary>
    private static void Log(Slider slider, string text) =>
        Collect.CrashLog.Write($"スライダー（{System.Windows.Automation.AutomationProperties.GetName(slider)}）: {text}");

    private static Track? TrackOf(Slider slider) => slider.Template?.FindName("PART_Track", slider) as Track;

    private static void MoveTo(Slider slider, Point pointOnTrack)
    {
        if (TrackOf(slider) is { } track && track.ValueFromPoint(pointOnTrack) is var value && value != slider.Value)
            slider.Value = value;
    }

    private static bool IsLeftButtonDown()
    {
        // 左右を入れ替えた設定では、物理の右ボタンが「左クリック」
        var button = GetSystemMetrics(SM_SWAPBUTTON) != 0 ? VK_RBUTTON : VK_LBUTTON;
        return (GetAsyncKeyState(button) & 0x8000) != 0;
    }

    private const int VK_LBUTTON = 0x01;
    private const int VK_RBUTTON = 0x02;
    private const int SM_SWAPBUTTON = 23;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetCursorPos(out CursorPoint point);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
