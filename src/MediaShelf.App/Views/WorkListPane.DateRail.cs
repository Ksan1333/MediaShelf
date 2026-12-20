using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// ---- 一覧の右端の日付の列（2026-12-16。どの並びで出すかは ShellViewModel.DateRail）----
public partial class WorkListPane
{
    private (IReadOnlyList<GalleryItem> Items, IReadOnlyList<RailMark> Marks) _rail = ([], []);
    private bool _railQueued;

    /// <summary>列を押して移った先。1 段に何日分も並ぶときも、そこから動かすまでは押した日を青くしておく。</summary>
    private (string Key, double Offset)? _railPicked;

    /// <summary>移ったばかりで、近くの行を作っている途中の日。</summary>
    private string? _railSettling;

    /// <summary>前にいちばん上だった項目の番号。</summary>
    private int _railIndex;

    private void PrepareDateRail()
    {
        GalleryRail.Picked += PickRail;
        GalleryRail.PlainRequested += () =>
        {
            if (DataContext is ShellViewModel shell)
                shell.DateRail = false;
        };
        foreach (var list in (ItemsControl[])[CardList, MasonryList, WorkListView, PostList])
        {
            list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
            {
                if (e.VerticalChange != 0 || e.ExtentHeightChange != 0)
                    FollowRail();
            }));
            list.SizeChanged += (_, _) => PlaceRail();
            list.PreviewMouseWheel += (_, _) => (_railPicked, _railSettling) = (null, null); // 続けて回したら、引き戻さない
            list.PreviewKeyDown += (_, _) => (_railPicked, _railSettling) = (null, null);
        }
    }

    /// <summary>並び・表示が変わった: 続けて変わるときは、まとめて 1 回だけ作り直す（画面を描く前）。</summary>
    internal void QueueDateRail()
    {
        if (_railQueued)
            return;
        _railQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, UpdateDateRail);
    }

    internal void UpdateDateRail()
    {
        _railQueued = false;
        if (DataContext is not ShellViewModel shell)
            return;
        _rail = shell.DateRail && shell.IsGalleryPage ? shell.RailOfItems() : ([], []);
        (_railPicked, _railSettling) = (null, null);
        GalleryRail.Show(_rail.Marks);
        PlaceRail();
        FollowRail();
    }

    /// <summary>列を出すか、スクロールバーにするか（狭いときはスクロールバー）。</summary>
    private void PlaceRail()
    {
        var isShown = GalleryRail.Visibility == Visibility.Visible;
        var width = GalleryListColumn.ActualWidth + GalleryRailColumn.ActualWidth;
        var shows = _rail.Marks.Count > 0 && (width <= 0 || width >= RailScroll.MinWidth); // まだ並べていなければ、出しておく
        if (shows == isShown)
            return;
        GalleryRail.Visibility = shows ? Visibility.Visible : Visibility.Collapsed;
        ScrollViewer.SetVerticalScrollBarVisibility(CardList, shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Visible);
        ScrollViewer.SetVerticalScrollBarVisibility(MasonryList, shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Visible);
        ScrollViewer.SetVerticalScrollBarVisibility(WorkListView, shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(PostList, shows ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto);
    }

    /// <summary>今出している一覧。</summary>
    private ItemsControl? ShownList(ShellViewModel shell) =>
        shell.IsPostView ? PostList : shell.ShowDetailList ? WorkListView : shell.ShowMasonryList ? MasonryList : shell.ShowCardList ? CardList : null;

    /// <summary>今いちばん上に見えている日を青くする。</summary>
    private void FollowRail()
    {
        if (_rail.Marks.Count == 0 || DataContext is not ShellViewModel shell || ShownList(shell) is not { } list)
            return;
        var offset = RailScroll.Find<ScrollViewer>(list)?.VerticalOffset ?? 0;
        if (_railPicked is { } picked && (Math.Abs(picked.Offset - offset) < 2 || _railSettling == picked.Key))
        {
            GalleryRail.Current = picked.Key;
            return;
        }
        _railPicked = null;
        var top = offset < 1 ? _rail.Items[0]
            : list is ListView rows ? RailScroll.TopItem(rows) as GalleryItem
            : list == MasonryList ? RailScroll.Find<MasonryPanel>(list)?.TopItem as GalleryItem
            : TopCard();
        if (top is null)
            return;
        // 送るたびに呼ばれるので、前に見つけた所から前後へ探す（先頭からたどると、何万件もある）
        var (count, near) = (_rail.Items.Count, _railIndex);
        for (var step = 0; near - step >= 0 || near + step < count; step++)
            foreach (var index in (ReadOnlySpan<int>)[near + step, near - step])
                if (index >= 0 && index < count && ReferenceEquals(_rail.Items[index], top))
                {
                    _railIndex = index;
                    GalleryRail.Current = RailMark.At(_rail.Marks, index)?.Key;
                    return;
                }
    }

    private GalleryItem? TopCard()
    {
        if (CardList.ItemsSource is not IReadOnlyList<GalleryRow> rows)
            return null;
        for (var i = RailScroll.TopRow(CardList); i >= 0 && i < rows.Count; i++)
            if (rows[i] is CardRow card)
                return card.Items[0];
        return null;
    }

    internal void PickRail(RailMark mark)
    {
        MoveTo(mark);
        _railSettling = mark.Key;
        Settle(mark, 6);
    }

    /// <summary>近くの行を作り終えると、見込みだった高さが変わって少しずれる。手が空いたところで合わせ直し、ずれなくなったら終わる。</summary>
    private void Settle(RailMark mark, int times) => Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
    {
        if (_railSettling != mark.Key)
            return; // 別の日を押した・自分でスクロールした・並びが変わった
        var before = _railPicked?.Offset;
        MoveTo(mark);
        if (times > 1 && _railPicked?.Offset is { } after && Math.Abs(after - before ?? 0) >= 1)
            Settle(mark, times - 1);
        else
            _railSettling = null;
    });

    private void MoveTo(RailMark mark)
    {
        if (DataContext is not ShellViewModel shell || ShownList(shell) is not { } list || RailScroll.Find<ScrollViewer>(list) is not { } scroller)
            return;
        _railPicked = null;
        if (mark.Start == 0)
            scroller.ScrollToTop(); // 作者のページの見出しなど、いちばん上のものも見せる
        else if (list is ListView rows)
            RailScroll.ToItem(rows, mark.Start);
        else if (list == MasonryList)
            RailScroll.Find<MasonryPanel>(list)?.ScrollToItem(mark.Target);
        else if (CardList.ItemsSource is IReadOnlyList<GalleryRow> cards)
        {
            var row = 0;
            while (row < cards.Count && !(cards[row] is CardRow card && card.Items.Contains((GalleryItem)mark.Target)))
                row++;
            if (row == cards.Count)
                return;
            RailScroll.ToRow(CardList, row > 0 && cards[row - 1] is GroupHeaderRow ? row - 1 : row);
        }
        list.UpdateLayout();
        _railPicked = (mark.Key, scroller.VerticalOffset);
        GalleryRail.Current = mark.Key;
    }
}
