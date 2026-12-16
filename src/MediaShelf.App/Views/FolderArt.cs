using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// 黄色いフォルダーから、中の絵が 3 枚までのぞくカードの絵（2026-12-16 ユーザー希望「画面の並べ方はこれ参考にして」）。
/// 開く前に中身の見当がつく。絵がない・まだ届いていない間は、ただのフォルダー。絵を並べるところは <see cref="CoverMosaic"/> と同じ（軽い部品・ぼかし）。
/// </summary>
public sealed class FolderArt : CoverMosaic
{
    private static readonly Brush Back = Frozen(new LinearGradientBrush(Color.FromRgb(0xE3, 0x9B, 0x22), Color.FromRgb(0xCF, 0x86, 0x14), 90));
    private static readonly Brush Front = Frozen(new LinearGradientBrush(Color.FromRgb(0xFF, 0xD2, 0x5E), Color.FromRgb(0xF6, 0xB2, 0x2F), 90));
    private static readonly Pen Edge = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xF0, 0xC4)), 1));

    /// <summary>絵の手前に来る、フォルダーの前の面。</summary>
    private readonly DrawingVisual _front = new();
    private Size _drawn;

    public FolderArt()
    {
        AddVisualChild(_front);
    }

    private static T Frozen<T>(T item) where T : Freezable
    {
        item.Freeze();
        return item;
    }

    protected override int MaxTiles => 3;

    protected override int VisualChildrenCount => base.VisualChildrenCount + 1;

    protected override Visual GetVisualChild(int index) => index < base.VisualChildrenCount ? base.GetVisualChild(index) : _front;

    /// <summary>絵のない作品（音声・まだ届いていないもの）は、のぞかせない。</summary>
    protected override void ShowPlaceholder(WorkRow row, Border tile) => tile.Visibility = Visibility.Collapsed;

    protected override void ShowImage(WorkRow row, Border tile, ImageSource image)
    {
        if (image is System.Windows.Media.Imaging.BitmapSource { PixelWidth: Services.ThumbnailService.IconSize, PixelHeight: Services.ThumbnailService.IconSize })
        {
            ShowPlaceholder(row, tile); // 中身の絵ではなく、種類のアイコン
            return;
        }
        base.ShowImage(row, tile, image);
        tile.CornerRadius = new CornerRadius(3);
        tile.Margin = default;
        if (tile.Visibility == Visibility.Visible)
            return;
        tile.Visibility = Visibility.Visible;
        InvalidateMeasure();
    }

    /// <summary>フォルダーの体（横 1.28 : 縦 1。カードの真ん中）。</summary>
    internal static Rect BodyIn(Size size)
    {
        var height = Math.Min(size.Height * 0.84, size.Width * 0.84 / 1.28);
        var width = height * 1.28;
        return new Rect((size.Width - width) / 2, (size.Height - height) / 2, width, height);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var (_, tile) in Tiles)
            tile.Measure(availableSize);
        return default;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var body = BodyIn(finalSize);
        var shown = Tiles.Where(t => t.Tile.Visibility == Visibility.Visible).ToList();
        // 1 枚なら真ん中に広く、2・3 枚なら少しずつ重ねる
        var width = body.Width * (shown.Count == 1 ? 0.8 : shown.Count == 2 ? 0.5 : 0.4);
        var left = body.Width * 0.08;
        var step = shown.Count > 1 ? (body.Width - left * 2 - width) / (shown.Count - 1) : 0;
        if (shown.Count == 1)
            left = (body.Width - width) / 2;
        for (var i = 0; i < shown.Count; i++)
            shown[i].Tile.Arrange(new Rect(body.X + left + step * i, body.Y + body.Height * (i % 2 == 0 ? 0.13 : 0.09), width, body.Height * 0.6));
        if (_drawn != finalSize)
        {
            _drawn = finalSize;
            using var drawing = _front.RenderOpen();
            var radius = body.Height * 0.08;
            drawing.DrawRoundedRectangle(Front, Edge, new Rect(body.X, body.Y + body.Height * 0.56, body.Width, body.Height * 0.44), radius, radius);
        }
        return finalSize;
    }

    protected override void OnRender(DrawingContext drawing)
    {
        var body = BodyIn(RenderSize);
        if (body.Width <= 0)
            return;
        var radius = body.Height * 0.08;
        // 左上の耳と、後ろの面
        drawing.DrawRoundedRectangle(Back, null, new Rect(body.X, body.Y, body.Width * 0.4, body.Height * 0.3), radius, radius);
        drawing.DrawRoundedRectangle(Back, null, new Rect(body.X, body.Y + body.Height * 0.1, body.Width, body.Height * 0.8), radius, radius);
    }
}
