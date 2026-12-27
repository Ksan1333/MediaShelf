using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>
/// ホイールで、なめらかに速く送る（2026-12-23 ユーザー指摘「テキストのスクロールの効きが悪い」。WPF のままだと、行の細かい文では 1 目盛りで少ししか進まない）。
/// SmoothScroll.IsOn="True" を付けた部品の中の ScrollViewer に効く。Windows の動きを切っていれば、すぐその位置へ移す。
/// </summary>
public static class SmoothScroll
{
    public static readonly DependencyProperty IsOnProperty = DependencyProperty.RegisterAttached(
        "IsOn", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false, OnIsOnChanged));

    private static readonly DependencyProperty MotionProperty = DependencyProperty.RegisterAttached("Motion", typeof(Motion), typeof(SmoothScroll));

    public static bool GetIsOn(DependencyObject element) => (bool)element.GetValue(IsOnProperty);

    public static void SetIsOn(DependencyObject element, bool value) => element.SetValue(IsOnProperty, value);

    /// <summary>1 目盛り（120）で進む長さ。背の高い行の一覧では、およそ 1 行分にする。</summary>
    public static readonly DependencyProperty StepProperty = DependencyProperty.RegisterAttached("Step", typeof(double), typeof(SmoothScroll), new PropertyMetadata(120d));

    public static double GetStep(DependencyObject element) => (double)element.GetValue(StepProperty);

    public static void SetStep(DependencyObject element, double value) => element.SetValue(StepProperty, value);

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        element.PreviewMouseWheel -= OnWheel;
        if (e.NewValue is true)
            element.PreviewMouseWheel += OnWheel;
    }

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || ViewerOf((DependencyObject)sender) is not { ScrollableHeight: > 0 } viewer)
            return;
        e.Handled = true;
        By(viewer, -e.Delta / 120.0 * GetStep((DependencyObject)sender));
    }

    internal static ScrollViewer? ViewerOf(DependencyObject element)
    {
        if (element is ScrollViewer viewer)
            return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            if (ViewerOf(VisualTreeHelper.GetChild(element, i)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>今の行き先から distance だけ送る（続けて回した分は足す）。</summary>
    internal static void By(ScrollViewer viewer, double distance) => To(viewer, (Of(viewer).Target ?? viewer.VerticalOffset) + distance);

    internal static void To(ScrollViewer viewer, double offset)
    {
        var target = Math.Clamp(offset, 0, viewer.ScrollableHeight);
        if (SystemParameters.ClientAreaAnimation && viewer.IsVisible && PresentationSource.FromVisual(viewer) is not null)
        {
            Of(viewer).Go(target);
            return;
        }
        Of(viewer).Stop();
        viewer.ScrollToVerticalOffset(target);
    }

    internal static void Stop(ScrollViewer viewer) => Of(viewer).Stop();

    private static Motion Of(ScrollViewer viewer)
    {
        if (viewer.GetValue(MotionProperty) is Motion known)
            return known;
        var made = new Motion(viewer);
        viewer.SetValue(MotionProperty, made);
        return made;
    }

    private sealed class Motion(ScrollViewer viewer)
    {
        private long _last;
        private double _at;

        public double? Target { get; private set; }

        public void Go(double target)
        {
            if (Target is null)
            {
                (_last, _at) = (Stopwatch.GetTimestamp(), viewer.VerticalOffset);
                CompositionTarget.Rendering += Step;
            }
            Target = target;
        }

        public void Stop()
        {
            if (Target is null)
                return;
            Target = null;
            CompositionTarget.Rendering -= Step;
        }

        private void Step(object? sender, EventArgs e)
        {
            if (Target is not { } target)
                return;
            var elapsed = Stopwatch.GetElapsedTime(_last).TotalSeconds;
            _last = Stopwatch.GetTimestamp();
            _at += (target - _at) * (1 - Math.Exp(-elapsed * 18)); // およそ 0.15 秒で着く
            if (Math.Abs(target - _at) < 0.6)
            {
                viewer.ScrollToVerticalOffset(target);
                Stop();
                return;
            }
            viewer.ScrollToVerticalOffset(_at);
        }
    }
}
