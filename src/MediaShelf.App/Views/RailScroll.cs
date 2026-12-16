using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace MediaShelf.App.Views;

/// <summary>日付の列のための、行ごとに作る一覧（VirtualizingStackPanel）の、いちばん上の行と、その行への移動。</summary>
internal static class RailScroll
{
    /// <summary>日付の列を出す、一覧の幅の下限（これより狭ければ、ふつうのスクロールバー）。</summary>
    public const double MinWidth = 560;

    /// <summary>いちばん上に見えている行の番号（半分より多く見えているもの。なければ -1）。</summary>
    public static int TopRow(ItemsControl list)
    {
        if (Find<VirtualizingStackPanel>(list) is not { } panel)
            return -1;
        var (best, top) = (-1, double.MaxValue);
        foreach (FrameworkElement row in panel.Children)
        {
            if (row.Visibility != Visibility.Visible || list.ItemContainerGenerator.IndexFromContainer(row) is not (>= 0 and var index))
                continue;
            var y = row.TranslatePoint(new Point(0, row.ActualHeight / 2), panel).Y;
            if (y > 0 && y < top)
                (best, top) = (index, y);
        }
        return best;
    }

    /// <summary>その行を、いちばん上に出す（まだ作っていない行の高さは見込みなので、作ってから合わせ直す）。</summary>
    public static void ToRow(ItemsControl list, int index)
    {
        if (Find<ScrollViewer>(list) is not { } scroller || Find<VirtualizingStackPanel>(list) is not { } panel)
            return;
        if (index <= 0)
        {
            scroller.ScrollToTop();
            return;
        }
        for (var i = 0; i < 4; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(index) is not FrameworkElement row)
            {
                panel.BringIndexIntoViewPublic(index);
                list.UpdateLayout();
                continue;
            }
            var y = row.TranslatePoint(default, panel).Y;
            if (Math.Abs(y) < 1)
                return;
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset + y);
            list.UpdateLayout();
        }
    }

    /// <summary>リスト（見出しで分けたときは、行が入れ子になる）の、いちばん上に見えている項目。</summary>
    public static object? TopItem(ListView list)
    {
        if (Find<VirtualizingStackPanel>(list) is not { } panel)
            return null;
        var (best, top) = ((object?)null, double.MaxValue);
        Look(panel);
        return best;

        void Look(DependencyObject parent)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is not ListViewItem row)
                {
                    Look(child);
                    continue;
                }
                var y = row.TranslatePoint(new Point(0, row.ActualHeight / 2), panel).Y;
                if (row.Visibility == Visibility.Visible && y > 0 && y < top)
                    (best, top) = (row.Content, y);
            }
        }
    }

    /// <summary>リストのその項目を、いちばん上に出す（見出しの始めの項目なら、見出しから）。</summary>
    public static void ToItem(ListView list, int index)
    {
        if (Find<ScrollViewer>(list) is not { } scroller || Find<VirtualizingStackPanel>(list) is not { } panel || index >= list.Items.Count)
            return;
        if (!list.IsGrouping && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item)
        {
            scroller.ScrollToVerticalOffset(index); // 位置を行の数で数えている
            list.UpdateLayout();
            return;
        }
        for (var i = 0; i < 4; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(list.Items[index]) is not FrameworkElement row || !row.IsDescendantOf(panel))
            {
                list.ScrollIntoView(list.Items[index]);
                list.UpdateLayout();
                continue;
            }
            FrameworkElement top = row;
            for (DependencyObject? at = row; at is not null && at != panel; at = VisualTreeHelper.GetParent(at))
                if (at is GroupItem { Content: CollectionViewGroup group } head && ReferenceEquals(group.Items[0], list.Items[index]))
                    top = head;
            var y = top.TranslatePoint(default, panel).Y;
            if (Math.Abs(y) < 1)
                return;
            scroller.ScrollToVerticalOffset(scroller.VerticalOffset + y);
            list.UpdateLayout();
        }
    }

    public static T? Find<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if ((child as T ?? Find<T>(child)) is { } found)
                return found;
        }
        return null;
    }
}
