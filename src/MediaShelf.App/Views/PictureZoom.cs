using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>大きく見ている絵を拡大する。お役立ち情報（配置図）は、ホイールで拡大してドラッグで動かす。即売会は、Ctrl+ホイールで拡大するだけ（ホイールは前後の絵）。</summary>
internal sealed class PictureZoom
{
    /// <summary>画面に合わせた大きさの、何倍まで大きくするか。</summary>
    private const double Largest = 8;

    private readonly MatrixTransform _view = new();
    private Point? _grabbed;
    private bool _dragged;
    private bool _onPicture;

    /// <summary>Ctrl+ホイールで拡大するだけ（つかんで動かさない。Ctrl のないホイールは、受けずに流す）。</summary>
    public PictureZoom(FrameworkElement area, FrameworkElement picture)
    {
        picture.RenderTransform = _view;
        area.MouseWheel += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
                return;
            Zoom(Math.Pow(1.2, e.Delta / 120.0), e.GetPosition(picture));
            e.Handled = true;
        };
    }

    /// <param name="area">ホイールとドラッグを受ける所（絵より広い）。</param>
    /// <param name="pressed">動かさずに押したとき。渡すのは、押したのが絵の上か。</param>
    public PictureZoom(FrameworkElement area, FrameworkElement picture, Action<bool> pressed)
    {
        picture.RenderTransform = _view;
        area.MouseWheel += (_, e) =>
        {
            Zoom(Math.Pow(1.2, e.Delta / 120.0), e.GetPosition(picture));
            e.Handled = true;
        };
        area.MouseLeftButtonDown += (_, e) =>
        {
            (_grabbed, _dragged, _onPicture) = (e.GetPosition(area), false, ReferenceEquals(e.OriginalSource, picture));
            area.CaptureMouse();
        };
        area.MouseMove += (_, e) =>
        {
            if (_grabbed is not { } from || e.LeftButton != MouseButtonState.Pressed)
                return;
            var move = e.GetPosition(area) - from;
            if (!_dragged && move.Length < 5)
                return;
            (_grabbed, _dragged) = (from + move, true);
            var matrix = _view.Matrix;
            matrix.Translate(move.X, move.Y);
            _view.Matrix = matrix;
        };
        area.MouseLeftButtonUp += (_, _) =>
        {
            var click = _grabbed is not null && !_dragged;
            _grabbed = null;
            area.ReleaseMouseCapture();
            if (click)
                pressed(_onPicture);
        };
    }

    /// <summary>今の倍率（1 で、画面に合わせた大きさ）。</summary>
    public double Scale => _view.Matrix.M11;

    /// <summary>画面に合わせた大きさに戻す。</summary>
    public void Reset() => _view.Matrix = Matrix.Identity;

    /// <summary>at（絵の中の場所）が動かないように、by 倍する。画面に合わせた大きさより小さくはしない。</summary>
    internal void Zoom(double by, Point at)
    {
        var matrix = _view.Matrix;
        var scale = Math.Clamp(matrix.M11 * by, 1, Largest) / matrix.M11;
        at = matrix.Transform(at);
        matrix.ScaleAt(scale, scale, at.X, at.Y);
        _view.Matrix = matrix.M11 <= 1.001 ? Matrix.Identity : matrix;
    }
}
