using System.Windows;
using System.Windows.Media;
using MediaShelf.Recovery.Cloning;

namespace MediaShelf.App.Views;

/// <summary>ディスクの複製の地図（左がディスクの先頭。枠ごとに、写した・読めない・まだ を色で出す）。</summary>
public sealed class CloneMapBar : FrameworkElement
{
    public static readonly DependencyProperty CellsProperty = DependencyProperty.Register(nameof(Cells), typeof(IReadOnlyList<CloneState>), typeof(CloneMapBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<CloneState>? Cells
    {
        get => (IReadOnlyList<CloneState>?)GetValue(CellsProperty);
        set => SetValue(CellsProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        if (Cells is not { Count: > 0 } cells)
            return;
        var width = ActualWidth / cells.Count;
        for (var i = 0; i < cells.Count; i++)
        {
            var left = Math.Round(i * width);
            drawingContext.DrawRectangle(Themes.Palette.Brush(cells[i] switch
            {
                CloneState.Done => "Success",
                CloneState.Skipped or CloneState.Narrowed => "Warning",
                CloneState.Bad => "Danger",
                _ => "Surface3",
            }), null, new Rect(left, 0, Math.Max(1, Math.Round((i + 1) * width) - left - 1), ActualHeight));
        }
    }
}
