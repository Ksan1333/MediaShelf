using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>
/// 動く画像（GIF・WebP）を Image で動かす（v0.31.0、v0.34.0 で作り直し）。動かす専用の Image（Source をバインドしない）に付け、
/// 1 枚の WriteableBitmap を Source にして、画面を描くたびに経過時間に合ったコマへ描き替える（v0.35.0。FramePacer）。
/// 画面から外れると止め、戻ると続きから動かす。
/// Animation が null になると止めて Source を空にする（下に置いた最初のコマの Image が見える）。
/// v0.33.0 までは Source にアニメーションを重ねていたが、WPF はアニメーションを始めるときに値（WriteableBitmap）を
/// 凍結した複製に置き換えるので、描き替えても画面は最初のコマのままだった（2026-10-30 ユーザー指摘）。
/// </summary>
public static class ImageAnimator
{
    public static readonly DependencyProperty AnimationProperty = DependencyProperty.RegisterAttached(
        "Animation", typeof(AnimatedImage), typeof(ImageAnimator), new PropertyMetadata(null, OnAnimationChanged));

    private static readonly DependencyProperty PlayerProperty = DependencyProperty.RegisterAttached(
        "Player", typeof(Player), typeof(ImageAnimator));

    public static AnimatedImage? GetAnimation(Image image) => (AnimatedImage?)image.GetValue(AnimationProperty);

    public static void SetAnimation(Image image, AnimatedImage? value) => image.SetValue(AnimationProperty, value);

    /// <summary>次のコマへ進める（テスト用）。</summary>
    public static void Step(Image image) => (image.GetValue(PlayerProperty) as Player)?.Advance(1);

    private static void OnAnimationChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Image image)
            return;
        (image.GetValue(PlayerProperty) as Player)?.Dispose();
        image.ClearValue(PlayerProperty);
        if (e.NewValue is AnimatedImage { FrameCount: > 1 } animation)
            image.SetValue(PlayerProperty, new Player(image, animation));
        else
            image.ClearValue(Image.SourceProperty);
    }

    private sealed class Player : IDisposable
    {
        private readonly Image _image;
        private readonly AnimatedImage _animation;
        private readonly AnimationCursor _cursor;
        private readonly WriteableBitmap _bitmap;
        private readonly FramePacer _pacer;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private bool _running;
        private bool _disposed;

        public Player(Image image, AnimatedImage animation)
        {
            _image = image;
            _animation = animation;
            _cursor = animation.CreateCursor();
            _bitmap = new WriteableBitmap(animation.Width, animation.Height, 96, 96, PixelFormats.Pbgra32, null);
            Show();
            image.Source = _bitmap;
            _pacer = new FramePacer(animation.Delays);
            image.Loaded += OnLoaded;
            image.Unloaded += OnUnloaded;
            if (image.IsLoaded)
                Start();
        }

        /// <summary>steps コマ進めて描く。</summary>
        public void Advance(int steps)
        {
            if (_disposed || steps <= 0)
                return;
            try
            {
                for (var i = 0; i < steps; i++)
                    _cursor.Advance();
            }
            catch (InvalidOperationException)
            {
                Stop(); // 途中のコマが読めない: そこで止める
                _disposed = true;
                return;
            }
            Show();
        }

        /// <summary>画面を描くたび（約 60 回 / 秒）: 経過時間に合ったコマへ進める。</summary>
        private void OnRendering(object? sender, EventArgs e) => Advance(_pacer.Advance(_clock.Elapsed));

        private void Start()
        {
            if (_running || _disposed)
                return;
            _running = true;
            CompositionTarget.Rendering += OnRendering;
        }

        private void Stop()
        {
            if (!_running)
                return;
            _running = false;
            CompositionTarget.Rendering -= OnRendering;
            _pacer.Pause();
        }

        private void Show() =>
            _bitmap.WritePixels(new Int32Rect(0, 0, _animation.Width, _animation.Height), _cursor.Canvas, _animation.Width * 4, 0);

        private void OnLoaded(object sender, RoutedEventArgs e) => Start();

        private void OnUnloaded(object sender, RoutedEventArgs e) => Stop();

        public void Dispose()
        {
            Stop();
            _disposed = true;
            _image.Loaded -= OnLoaded;
            _image.Unloaded -= OnUnloaded;
            _cursor.Dispose();
        }
    }
}
