using System.Windows;

namespace MediaShelf.App.Views;

/// <summary>まとまりのカードの絵。1 枚なら全面、2 枚なら左右、3 枚なら左に大きく 1 枚と右に 2 枚、4 枚なら 2×2。</summary>
public sealed class BundleArt : CoverMosaic
{
    protected override Size MeasureOverride(Size availableSize)
    {
        foreach (var (_, tile) in Tiles)
            tile.Measure(availableSize);
        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (half, middle) = (finalSize.Width / 2, finalSize.Height / 2);
        for (var i = 0; i < Tiles.Count; i++)
        {
            Tiles[i].Tile.Arrange((Tiles.Count, i) switch
            {
                (1, _) => new Rect(finalSize),
                (2, _) => new Rect(i * half, 0, half, finalSize.Height),
                (3, 0) => new Rect(0, 0, half, finalSize.Height),
                (3, _) => new Rect(half, (i - 1) * middle, half, middle),
                _ => new Rect(i % 2 * half, i / 2 * middle, half, middle),
            });
        }
        return finalSize;
    }
}
