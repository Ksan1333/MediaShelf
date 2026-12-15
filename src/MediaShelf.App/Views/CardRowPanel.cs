using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// カード表示の 1 行（<see cref="CardRow"/>）。カードを左から並べる。
/// 2026-12-15: 前は入れ子の ItemsControl で、スクロールで行が使い回されるたびに中のカードの部品を全部作り直していた
/// （大きい画面で 1 画面分に約 0.2 秒）。同じ場所のカードは部品を残し、出す作品だけを差し替える。
/// </summary>
public sealed class CardRowPanel : Panel
{
    public static readonly DependencyProperty ItemsProperty = DependencyProperty.Register(nameof(Items), typeof(IReadOnlyList<GalleryItem>), typeof(CardRowPanel),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure, (d, e) => ((CardRowPanel)d).Show((IReadOnlyList<GalleryItem>?)e.NewValue ?? [])));

    public IReadOnlyList<GalleryItem>? Items { get => (IReadOnlyList<GalleryItem>?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }

    private void Show(IReadOnlyList<GalleryItem> items)
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (i == InternalChildren.Count)
            {
                InternalChildren.Add(new ContentPresenter { Content = items[i] });
                continue;
            }
            var card = (ContentPresenter)InternalChildren[i];
            card.Content = items[i]; // 型ごとのテンプレートが同じなら、部品はそのままで中身だけ変わる
            card.Visibility = Visibility.Visible;
        }
        for (var i = items.Count; i < InternalChildren.Count; i++)
            InternalChildren[i].Visibility = Visibility.Collapsed; // グループの最後の短い行。次に長い行になったとき、また使う
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var (width, height) = (0.0, 0.0);
        foreach (UIElement card in InternalChildren)
        {
            card.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            width += card.DesiredSize.Width;
            height = Math.Max(height, card.DesiredSize.Height);
        }
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var x = 0.0;
        foreach (UIElement card in InternalChildren)
        {
            card.Arrange(new Rect(x, 0, card.DesiredSize.Width, Math.Max(finalSize.Height, card.DesiredSize.Height)));
            x += card.DesiredSize.Width;
        }
        return finalSize;
    }
}
