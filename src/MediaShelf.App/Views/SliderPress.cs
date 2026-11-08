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
        slider.PreviewMouseLeftButtonDown -= OnDown;
        slider.PreviewMouseMove -= OnMove;
        slider.PreviewMouseLeftButtonUp -= OnUp;
        slider.LostMouseCapture -= OnLost;
        if (e.NewValue is not true)
            return;
        slider.PreviewMouseLeftButtonDown += OnDown;
        slider.PreviewMouseMove += OnMove;
        slider.PreviewMouseLeftButtonUp += OnUp;
        slider.LostMouseCapture += OnLost;
    }

    private static void OnDown(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        if (!slider.CaptureMouse())
            return;
        GetScrubTarget(slider)?.BeginScrub();
        MoveTo(slider, e);
        e.Handled = true;
    }

    private static void OnMove(object sender, MouseEventArgs e)
    {
        var slider = (Slider)sender;
        if (slider.IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
            MoveTo(slider, e);
    }

    private static void OnUp(object sender, MouseButtonEventArgs e)
    {
        var slider = (Slider)sender;
        if (!slider.IsMouseCaptured)
            return;
        MoveTo(slider, e);
        slider.ReleaseMouseCapture(); // OnLost でドラッグを終える
        e.Handled = true;
    }

    private static void OnLost(object sender, MouseEventArgs e) => GetScrubTarget((Slider)sender)?.EndScrub();

    private static void MoveTo(Slider slider, MouseEventArgs e)
    {
        if (slider.Template?.FindName("PART_Track", slider) is Track track)
            slider.Value = track.ValueFromPoint(e.GetPosition(track));
    }
}
