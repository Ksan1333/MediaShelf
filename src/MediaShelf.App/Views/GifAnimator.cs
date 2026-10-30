using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// Image に動く GIF・WebP（v0.32.0）のコマを付けて動かす（v0.31.0）。Source のバインドはそのまま（最初のコマ）で、その上にコマ送りのアニメーションを重ねる。
/// コマが null になると止めて Source に戻す。
/// </summary>
public static class GifAnimator
{
    public static readonly DependencyProperty FramesProperty = DependencyProperty.RegisterAttached(
        "Frames", typeof(IReadOnlyList<AnimationFrame>), typeof(GifAnimator), new PropertyMetadata(null, OnFramesChanged));

    public static IReadOnlyList<AnimationFrame>? GetFrames(Image image) => (IReadOnlyList<AnimationFrame>?)image.GetValue(FramesProperty);

    public static void SetFrames(Image image, IReadOnlyList<AnimationFrame>? value) => image.SetValue(FramesProperty, value);

    private static void OnFramesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
            return;
        if (e.NewValue is not IReadOnlyList<AnimationFrame> { Count: > 1 } frames)
        {
            image.BeginAnimation(Image.SourceProperty, null);
            return;
        }
        var animation = new ObjectAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        var at = TimeSpan.Zero;
        foreach (var frame in frames)
        {
            animation.KeyFrames.Add(new DiscreteObjectKeyFrame(frame.Image, KeyTime.FromTimeSpan(at)));
            at += frame.Delay;
        }
        animation.Duration = at;
        animation.Freeze();
        image.BeginAnimation(Image.SourceProperty, animation);
    }
}
