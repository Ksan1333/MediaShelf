using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ビューアの左の一覧のスクロール（2026-11-13 ユーザー指摘「ビュワーでお気に入り操作すると左側の一覧が一番上に戻っちゃう」）。
/// 見ている作品が変わったときだけ、その作品が見える位置へスクロールする。
/// お気に入りなどで同じ作品の行が作り直された（消して入れ直された）ときは、前の位置に戻す（見ている作品が同じあいだ）。
/// </summary>
public static class ViewerListScroll
{
    public static void Attach(ListBox list)
    {
        string? shown = null;
        list.SelectionChanged += (_, e) =>
        {
            if (list.SelectedItem is not WorkRow row)
            {
                // 行が消えて選択が外れた: 前に見ていた作品を覚えておく（同じ作品の行が戻ったら動かさない）
                if (e.RemovedItems.OfType<WorkRow>().FirstOrDefault() is { } removed)
                    shown = removed.Work.Id;
                return;
            }
            if (row.Work.Id == shown)
                return;
            shown = row.Work.Id;
            list.ScrollIntoView(row);
        };

        INotifyCollectionChanged? source = null;
        double? keep = null;
        void OnItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (keep is not null || Scroller(list) is not { } scroller)
                return;
            keep = scroller.VerticalOffset;
            var viewed = (list.SelectedItem as WorkRow)?.Work.Id ?? shown;
            list.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                if (viewed is not null && viewed == (list.SelectedItem as WorkRow)?.Work.Id && keep is { } offset && Math.Abs(scroller.VerticalOffset - offset) > 0.5)
                    scroller.ScrollToVerticalOffset(offset);
                keep = null;
            });
        }
        void Hook()
        {
            if (source is not null)
                source.CollectionChanged -= OnItemsChanged;
            source = list.ItemsSource as INotifyCollectionChanged;
            if (source is not null)
                source.CollectionChanged += OnItemsChanged;
        }
        Hook();
        DependencyPropertyDescriptorOf(ItemsControl.ItemsSourceProperty).AddValueChanged(list, (_, _) => Hook());
    }

    private static System.ComponentModel.DependencyPropertyDescriptor DependencyPropertyDescriptorOf(DependencyProperty property) =>
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(property, typeof(ItemsControl));

    private static ScrollViewer? Scroller(DependencyObject parent)
    {
        if (parent is ScrollViewer self)
            return self;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            if (Scroller(VisualTreeHelper.GetChild(parent, i)) is { } found)
                return found;
        }
        return null;
    }
}
