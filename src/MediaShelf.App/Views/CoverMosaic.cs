using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// グループのカードの 2×2 の表紙（v0.72.0 の見た目のまま、v1.4.2 で軽くした。2026-11-07 ユーザー「画面の要素の表示が遅い」）。
/// 前は ItemsControl ＋ UniformGrid ＋ 1 枚ごとのテンプレート（束ね・トリガー付き）で、グループのカード 40 枚を並べると
/// 160 枚分のテンプレートを作っていた（並べ直しの半分ほど）。ここでは 1 枚を Border 1 つ（サムネイルか種類の印）にして、コードで直接作る。
/// サムネイルは今までどおり Thumbnail を読んだときに読み込みを頼み、届いたら描き直す。ぼかしはマウスを乗せると外す（RevealOnHover）。
/// </summary>
public class CoverMosaic : FrameworkElement, Themes.IRepaint
{
    public static readonly DependencyProperty CoversProperty = DependencyProperty.Register(
        nameof(Covers), typeof(IReadOnlyList<WorkRow>), typeof(CoverMosaic),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure, (d, _) => ((CoverMosaic)d).Rebuild()));

    public static readonly DependencyProperty RevealOnHoverProperty = DependencyProperty.Register(
        nameof(RevealOnHover), typeof(bool), typeof(CoverMosaic), new PropertyMetadata(false, (d, _) => ((CoverMosaic)d).RefreshAll()));

    public IReadOnlyList<WorkRow>? Covers
    {
        get => (IReadOnlyList<WorkRow>?)GetValue(CoversProperty);
        set => SetValue(CoversProperty, value);
    }

    public bool RevealOnHover
    {
        get => (bool)GetValue(RevealOnHoverProperty);
        set => SetValue(RevealOnHoverProperty, value);
    }

    private readonly VisualCollection _children;
    private readonly List<(WorkRow Row, Border Tile)> _tiles = [];
    private bool _listening;

    public CoverMosaic()
    {
        _children = new VisualCollection(this);
        // サムネイルをきれいに縮める（絵のブラシに付けても効かないので、この部品に付ける。2026-12-15）
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
        // 作品の行は長く残るので、画面に出ている間だけ変更を聞く（外したカードが残り続けないように）
        Loaded += (_, _) => Listen(true);
        Unloaded += (_, _) => Listen(false);
    }

    /// <summary>テスト用: 今の 1 枚ずつの見た目。</summary>
    public IReadOnlyList<Border> TileParts => [.. _tiles.Select(t => t.Tile)];

    /// <summary>並べた絵（作品とその 1 枚）。</summary>
    protected IReadOnlyList<(WorkRow Row, Border Tile)> Tiles => _tiles;

    /// <summary>並べる数（<see cref="FolderArt"/> は 3 枚）。</summary>
    protected virtual int MaxTiles => 4;

    protected override int VisualChildrenCount => _children.Count;

    protected override Visual GetVisualChild(int index) => _children[index];

    private void Rebuild()
    {
        Listen(false);
        _children.Clear();
        _tiles.Clear();
        foreach (var row in (Covers ?? []).Take(MaxTiles))
        {
            var tile = new Border { CornerRadius = new CornerRadius(6), Margin = new Thickness(2), ClipToBounds = true };
            _tiles.Add((row, tile));
            _children.Add(tile);
            Refresh(row, tile);
        }
        if (IsLoaded)
            Listen(true);
    }

    private void Listen(bool on)
    {
        if (on == _listening)
            return;
        _listening = on;
        foreach (var (row, _) in _tiles)
        {
            if (on)
                row.PropertyChanged += OnRowChanged;
            else
                row.PropertyChanged -= OnRowChanged;
        }
        if (on)
            RefreshAll(); // 聞いていない間に届いたサムネイル
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(WorkRow.Thumbnail) or nameof(WorkRow.HasThumbnail) or nameof(WorkRow.IsBlurred) or nameof(WorkRow.BlurRadius)
            && _tiles.FirstOrDefault(t => ReferenceEquals(t.Row, sender)) is { Tile: not null } found)
            Refresh(found.Row, found.Tile);
    }

    protected override void OnMouseEnter(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseEnter(e);
        RefreshAll();
    }

    protected override void OnMouseLeave(System.Windows.Input.MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        RefreshAll();
    }

    void Themes.IRepaint.Repaint() => RefreshAll();

    private void RefreshAll()
    {
        foreach (var (row, tile) in _tiles)
            Refresh(row, tile);
    }

    /// <summary>1 枚: 写真のサムネイルがあれば敷き詰め（ぼかす作品はぼかす）、なければ種類の色と印（前のテンプレートと同じ）。</summary>
    private void Refresh(WorkRow row, Border tile)
    {
        if (row.Thumbnail is { } image && !row.IsIconThumbnail)
            ShowImage(row, tile, image);
        else
            ShowPlaceholder(row, tile);
    }

    protected virtual void ShowImage(WorkRow row, Border tile, ImageSource image)
    {
            if (tile.Background is not ImageBrush brush || brush.ImageSource != image)
                tile.Background = new ImageBrush(image) { Stretch = Stretch.UniformToFill };
            tile.Child = null;
            var blur = row.IsBlurred && !(IsMouseOver && RevealOnHover);
            if (!blur)
                tile.Effect = null;
            else if (tile.Effect is BlurEffect effect)
                effect.Radius = row.BlurRadius;
            else
                tile.Effect = new BlurEffect { Radius = row.BlurRadius, KernelType = KernelType.Gaussian };
    }

    protected virtual void ShowPlaceholder(WorkRow row, Border tile)
    {
        tile.Effect = null;
        tile.Background = (Brush)KindVisuals.Placeholder.Convert(row.Kind, typeof(Brush), null!, null!);
        if (tile.Child is not TextBlock)
        {
            tile.Child = new TextBlock
            {
                FontFamily = TryFindResource("IconFont") as FontFamily ?? new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 18,
                Opacity = 0.85,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)KindVisuals.Brush.Convert(row.Kind, typeof(Brush), null!, null!),
                Text = KindVisuals.GlyphOf(row.Kind),
            };
        }
    }

    // UniformGrid Columns=2 Rows=2 と同じ並べ方（左上から横へ）
    protected override Size MeasureOverride(Size availableSize)
    {
        var cell = new Size(Half(availableSize.Width), Half(availableSize.Height));
        var largest = new Size();
        foreach (var (_, tile) in _tiles)
        {
            tile.Measure(cell);
            largest = new Size(Math.Max(largest.Width, tile.DesiredSize.Width), Math.Max(largest.Height, tile.DesiredSize.Height));
        }
        return new Size(largest.Width * 2, largest.Height * 2);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (width, height) = (finalSize.Width / 2, finalSize.Height / 2);
        for (var i = 0; i < _tiles.Count; i++)
            _tiles[i].Tile.Arrange(new Rect(i % 2 * width, i / 2 * height, width, height));
        return finalSize;
    }

    private static double Half(double length) => double.IsInfinity(length) ? length : length / 2;
}
