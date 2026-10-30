using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// Image で動く画像（GIF・WebP）を動かす（v0.31.0、v0.33.0 で 1 コマずつ描く形に）。
/// Source のバインド（最初のコマ）はそのままにして、その上に 1 枚の WriteableBitmap を重ね、タイマーでコマを描き替える。
/// 画面から外れると止め、戻ると続きから動かす。Animation が null になると止めて Source に戻す。
/// </summary>
public static class ImageAnimator
{
    public static readonly DependencyProperty AnimationProperty = DependencyProperty.RegisterAttached(
        "Animation", typeof(AnimatedImage), typeof(ImageAnimator), new PropertyMetadata(null, OnAnimationChanged));

    private static readonly DependencyProperty PlayerProperty = DependencyProperty.RegisterAttached(
        "Player", typeof(Player), typeof(ImageAnimator));

    public static AnimatedImage? GetAnimation(Image image) => (AnimatedImage?)image.GetValue(AnimationProperty);

    public static void SetAnimation(Image image, AnimatedImage? value) => image.SetValue(AnimationProperty, value);

    private static void OnAnimationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
            return;
        (image.GetValue(PlayerProperty) as Player)?.Dispose();
        image.ClearValue(PlayerProperty);
        if (e.NewValue is AnimatedImage { FrameCount: > 1 } animation)
            image.SetValue(PlayerProperty, new Player(image, animation));
        else
            image.BeginAnimation(Image.SourceProperty, null);
    }

    private sealed class Player : IDisposable
    {
        private readonly Image _image;
        private readonly AnimatedImage _animation;
        private readonly AnimationCursor _cursor;
        private readonly WriteableBitmap _bitmap;
        private readonly DispatcherTimer _timer;
        private bool _disposed;

        public Player(Image image, AnimatedImage animation)
        {
            _image = image;
            _animation = animation;
            _cursor = animation.CreateCursor();
            _bitmap = new WriteableBitmap(animation.Width, animation.Height, 96, 96, PixelFormats.Pbgra32, null);
            Show();
            // Source のバインドを残したまま、描き替える 1 枚を上に重ねる
            var hold = new ObjectAnimationUsingKeyFrames { Duration = Duration.Forever };
            hold.KeyFrames.Add(new DiscreteObjectKeyFrame(_bitmap, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            image.BeginAnimation(Image.SourceProperty, hold);
            _timer = new DispatcherTimer(DispatcherPriority.Render, image.Dispatcher) { Interval = animation.Delays[0] };
            _timer.Tick += OnTick;
            image.Loaded += OnLoaded;
            image.Unloaded += OnUnloaded;
            if (image.IsLoaded)
                _timer.Start();
        }

        private void OnTick(object? sender, EventArgs e)
        {
            try
            {
                _cursor.Advance();
            }
            catch (InvalidOperationException)
            {
                _timer.Stop(); // 途中のコマが読めない: そこで止める
                return;
            }
            Show();
            _timer.Interval = _animation.Delays[_cursor.Index];
        }

        private void Show() =>
            _bitmap.WritePixels(new Int32Rect(0, 0, _animation.Width, _animation.Height), _cursor.Canvas, _animation.Width * 4, 0);

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            if (!_disposed)
                _timer.Start();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e) => _timer.Stop();

        public void Dispose()
        {
            _disposed = true;
            _timer.Stop();
            _image.Loaded -= OnLoaded;
            _image.Unloaded -= OnUnloaded;
            _image.BeginAnimation(Image.SourceProperty, null);
            _cursor.Dispose();
        }
    }
}
