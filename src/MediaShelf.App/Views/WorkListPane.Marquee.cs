using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// ---- ドラッグで囲んで選ぶ（2026-12-17） ----
// エクスプローラーと同じく、何もない所（カードの間・余白・詳細の行の、名前の字から外れた所）から引くと四角が出て、かかったものを選ぶ。
// 一覧は見えている分しか部品を持たないので、1 度見えた項目の場所を覚えておき、上下の端でスクロールしながら囲んでも漏れないようにする。
public partial class WorkListPane
{
    /// <summary>上下の端からこの幅に入ると、スクロールする。</summary>
    private const double ScrollEdge = 28;

    private sealed class Marquee(ItemsControl list, ScrollViewer viewer, Point start, bool onRow, IReadOnlyCollection<GalleryItem> before)
    {
        public ItemsControl List { get; } = list;

        public ScrollViewer Viewer { get; } = viewer;

        /// <summary>押した所（一覧の枠の中の位置）。</summary>
        public Point Start { get; } = start;

        /// <summary>行の上から始めた（動かさずに離したら、ふつうに行を選んだことにする）。</summary>
        public bool OnRow { get; } = onRow;

        /// <summary>押す前に選んでいたもの。</summary>
        public IReadOnlyCollection<GalleryItem> Before { get; } = before;

        public Point At { get; set; } = start;

        public bool IsDragging { get; set; }

        /// <summary>押したときから、一覧がどれだけ下へ進んだか。</summary>
        public double Scrolled { get; set; }

        /// <summary>1 度見えた項目の場所（押したときの枠の中の位置で表す）。</summary>
        public Dictionary<GalleryItem, Rect> Places { get; } = [];
    }

    private readonly DispatcherTimer _marqueeScroll = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private Marquee? _marquee;

    /// <summary>囲み始めるところか、囲んでいる。</summary>
    internal bool IsMarqueeArmed => _marquee is not null;

    private void PrepareMarquee() => _marqueeScroll.Tick += (_, _) => ScrollMarquee();

    private void OnMarqueePress(object sender, MouseButtonEventArgs e) => ArmMarquee(e.OriginalSource as DependencyObject, e.GetPosition, e.ClickCount);

    /// <summary>押した所から囲めるなら、用意する。</summary>
    internal bool ArmMarquee(DependencyObject? source, Func<IInputElement, Point> position, int clicks = 1)
    {
        EndMarquee(cancel: false);
        if (clicks != 1 || source is null || DataContext is not ShellViewModel shell || ShownList(shell) is not { } list || Descendant<ScrollViewer>(list) is not { } viewer)
            return false;
        // 一覧の中か、一覧の左右の余白（Gallery そのもの）から
        if (!ReferenceEquals(source, Gallery) && !ShellView.IsWithin(source, list))
            return false;
        var at = position(viewer);
        if (at.Y < 0 || at.Y > viewer.ActualHeight || at.X > viewer.ViewportWidth + viewer.Padding.Left + viewer.Padding.Right && !ReferenceEquals(source, Gallery))
            return false;
        var onRow = false;
        for (var node = source; node is not null && !ReferenceEquals(node, list); node = ParentOf(node))
        {
            if (node is ButtonBase or Thumb or ScrollBar or TextBoxBase or GridViewColumnHeader || node is FrameworkElement { Name: "Card" })
                return false;
            if (node is ListViewItem { DataContext: GalleryItem item })
            {
                // 選んである行はファイルのドラッグ。選んでいない行は、名前の字の上だけファイルのドラッグ（エクスプローラーと同じ）。
                // 投稿の行はファイルのドラッグを使わないので、どこからでも囲める
                if (list == WorkListView && (item.IsSelected || source is TextBlock text && text.Text == item.DisplayName))
                    return false;
                onRow = true;
                break;
            }
            if (node is UIElement { InputBindings.Count: > 0 })
                return false; // 押すと開け閉めする見出しなど
        }
        _marquee = new Marquee(list, viewer, at, onRow, [.. shell.Items.Where(i => i.IsSelected)]);
        return true;
    }

    private static DependencyObject? ParentOf(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);

    private void OnMarqueeMove(object sender, MouseEventArgs e)
    {
        if (_marquee is not { } marquee)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndMarquee(cancel: false);
            return;
        }
        e.Handled = MoveMarquee(e.GetPosition(marquee.Viewer), Keyboard.Modifiers);
        if (e.Handled && !ReferenceEquals(Mouse.Captured, Gallery))
            Mouse.Capture(Gallery); // 窓の外へ出ても続ける
    }

    /// <summary>at（一覧の枠の中の位置）まで動かした。囲んでいれば true。</summary>
    internal bool MoveMarquee(Point at, ModifierKeys modifiers)
    {
        if (_marquee is not { } marquee || DataContext is not ShellViewModel shell)
            return false;
        marquee.At = at;
        if (!marquee.IsDragging)
        {
            if (Math.Abs(at.X - marquee.Start.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(at.Y - marquee.Start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return false;
            marquee.IsDragging = true;
            shell.HideHoverPreview();
            shell.BeginAreaSelection(marquee.Before);
            _marqueeScroll.Start();
        }
        UpdateMarquee(shell, marquee, modifiers);
        return true;
    }

    private void UpdateMarquee(ShellViewModel shell, Marquee marquee, ModifierKeys modifiers)
    {
        // 見えている項目の場所。前に見た項目の今の場所との差が、スクロールした長さ（一覧によって、スクロールの単位が画素と行とで違うため）
        var seen = new List<(GalleryItem Item, Rect Place)>();
        Collect(marquee.List, marquee.Viewer, seen);
        foreach (var (item, place) in seen)
        {
            if (!marquee.Places.TryGetValue(item, out var known))
                continue;
            marquee.Scrolled = known.Y - place.Y;
            break;
        }
        foreach (var (item, place) in seen)
            marquee.Places[item] = Rect.Offset(place, 0, marquee.Scrolled);

        var area = new Rect(marquee.Start, new Point(marquee.At.X, marquee.At.Y + marquee.Scrolled));
        shell.SelectArea(marquee.Places.Where(p => p.Value.IntersectsWith(area)).Select(p => p.Key).ToHashSet(), modifiers);

        // 四角は、一覧の枠の中だけに描く
        var shown = Rect.Offset(area, 0, -marquee.Scrolled);
        shown.Intersect(new Rect(0, 0, marquee.Viewer.ActualWidth, marquee.Viewer.ActualHeight));
        MarqueeBox.Visibility = shown.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (shown.IsEmpty)
            return;
        var origin = marquee.Viewer.TranslatePoint(shown.TopLeft, (UIElement)MarqueeBox.Parent);
        Canvas.SetLeft(MarqueeBox, origin.X);
        Canvas.SetTop(MarqueeBox, origin.Y);
        (MarqueeBox.Width, MarqueeBox.Height) = (shown.Width, shown.Height);
    }

    /// <summary>部品のできている項目（カード・行）と、枠の中の場所。</summary>
    private static void Collect(DependencyObject parent, ScrollViewer viewer, List<(GalleryItem, Rect)> found)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            if (VisualTreeHelper.GetChild(parent, i) is not UIElement { Visibility: Visibility.Visible } child)
                continue;
            if (child is FrameworkElement { DataContext: GalleryItem item, ActualHeight: > 0 } element && (element is ListViewItem || element.Name == "Card"))
                found.Add((item, element.TransformToAncestor(viewer).TransformBounds(new Rect(element.RenderSize))));
            else
                Collect(child, viewer, found);
        }
    }

    /// <summary>上下の端まで引いている間、その向きにスクロールする（端から離れるほど速く）。</summary>
    internal void ScrollMarquee()
    {
        if (_marquee is not { IsDragging: true } marquee || DataContext is not ShellViewModel shell)
        {
            _marqueeScroll.Stop();
            return;
        }
        var past = marquee.At.Y < ScrollEdge ? marquee.At.Y - ScrollEdge : marquee.At.Y > marquee.Viewer.ViewportHeight - ScrollEdge ? marquee.At.Y - marquee.Viewer.ViewportHeight + ScrollEdge : 0;
        if (past == 0)
            return;
        var byItem = marquee.Viewer.CanContentScroll && ReferenceEquals(marquee.List, WorkListView); // 詳細の一覧は行の単位
        var step = byItem ? Math.Sign(past) : Math.Clamp(past * 0.6, -90, 90);
        // 1 度に枠の高さより多くは進まない（見えない項目を飛ばさないように）
        marquee.Viewer.ScrollToVerticalOffset(marquee.Viewer.VerticalOffset + step);
        marquee.Viewer.UpdateLayout();
        UpdateMarquee(shell, marquee, Keyboard.Modifiers);
    }

    private void OnMarqueeRelease(object sender, MouseButtonEventArgs e)
    {
        if (_marquee is not { } marquee)
            return;
        e.Handled = marquee.IsDragging;
        if (!marquee.IsDragging && !marquee.OnRow && Keyboard.Modifiers == ModifierKeys.None)
            (DataContext as ShellViewModel)?.ClearSelection(); // 何もない所を押しただけ: エクスプローラーと同じく、選択を外す
        EndMarquee(cancel: false);
    }

    private void OnMarqueeLost(object sender, MouseEventArgs e)
    {
        if (_marquee is { IsDragging: true } && !ReferenceEquals(Mouse.Captured, Gallery) && ReferenceEquals(e.OriginalSource, Gallery))
            EndMarquee(cancel: false); // ほかの窓に切り替えた
    }

    /// <summary>囲むのを終える。囲んでいたら true。</summary>
    internal bool EndMarquee(bool cancel)
    {
        if (_marquee is not { } marquee)
            return false;
        _marquee = null;
        _marqueeScroll.Stop();
        MarqueeBox.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(Mouse.Captured, Gallery))
            Gallery.ReleaseMouseCapture();
        if (!marquee.IsDragging || DataContext is not ShellViewModel shell)
            return false;
        if (cancel)
            shell.CancelAreaSelection();
        else
            shell.EndAreaSelection();
        return true;
    }
}
