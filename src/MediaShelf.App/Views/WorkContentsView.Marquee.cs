using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// ---- 左の一覧を押す・引く・囲む（2026-12-23） ----
// 作品の一覧（WorkListPane.Marquee.cs）と同じ決まり: 選んである行・名前の字・サムネイルから引くとファイルのドラッグ（見る場所へ落とす）、
// ほかの所から引くと四角で囲んで選ぶ。
public partial class WorkContentsView
{
    private const double ScrollEdge = 24;

    private sealed class Press(ScrollViewer viewer, Point start, ContentNode? node, bool drags, HashSet<ContentNode> before)
    {
        public ScrollViewer Viewer { get; } = viewer;

        public Point Start { get; } = start;

        public ContentNode? Node { get; } = node;

        /// <summary>ここから引くと、囲むのではなくファイルのドラッグ。</summary>
        public bool Drags { get; } = drags;

        public HashSet<ContentNode> Before { get; } = before;

        public Point At { get; set; } = start;

        public bool IsArea { get; set; }

        /// <summary>押したときから、一覧がどれだけ下へ進んだか。</summary>
        public double Scrolled { get; set; }

        /// <summary>1 度見えた項目の場所（押したときの枠の中の位置。一覧は、見えている分しか部品を持たない）。</summary>
        public Dictionary<ContentNode, Rect> Places { get; } = [];
    }

    private readonly DispatcherTimer _marqueeScroll = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
    private Press? _marquee;

    /// <summary>押した所の項目と、そこから引くとファイルのドラッグになるか。</summary>
    private (ContentNode? Node, bool Drags, bool IsButton, bool IsChevron) NodeAt(DependencyObject? source)
    {
        var (drags, chevron) = (false, false);
        for (var at = source; at is not null && !ReferenceEquals(at, List); at = ShellView.ParentOf(at))
        {
            if (at is ButtonBase or ScrollBar or Thumb)
                return (null, false, true, false);
            if (at is not FrameworkElement part)
                continue;
            drags |= part.Name is "Label" or "Thumb";
            chevron |= part.Name == "Chevron";
            if (part.Name is "Row" or "Thumb" or "Heading" && part.DataContext is ContentNode node)
                return (node, drags || node.IsSelected, false, chevron);
        }
        return (null, false, false, false);
    }

    private void OnListPress(object sender, MouseButtonEventArgs e)
    {
        if (PressAt(e.OriginalSource as DependencyObject, e.GetPosition, e.ClickCount, Keyboard.Modifiers))
        {
            List.Focus();
            e.Handled = true;
        }
    }

    /// <summary>左の一覧を押した。この一覧で受けたら true。</summary>
    internal bool PressAt(DependencyObject? source, Func<IInputElement, Point> position, int clicks, ModifierKeys modifiers)
    {
        EndMarquee();
        if (Contents is not { } contents || SmoothScroll.ViewerOf(List) is not { } viewer)
            return false;
        var (node, drags, isButton, isChevron) = NodeAt(source);
        if (isButton)
            return false;
        if (node is { IsFolder: true } && isChevron)
        {
            node.IsExpanded = !node.IsExpanded;
            return true;
        }
        if (clicks == 2 && node is { IsHeading: false } && modifiers == ModifierKeys.None)
        {
            contents.ActivateCommand.Execute(node);
            return true;
        }
        SmoothScroll.Stop(viewer);
        _marquee = new Press(viewer, position(viewer), node, drags, [.. contents.Selected]);
        return true;
    }

    private void OnListMove(object sender, MouseEventArgs e)
    {
        if (_marquee is not { } press)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndMarquee();
            return;
        }
        if (!MoveTo(e.GetPosition(press.Viewer), Keyboard.Modifiers))
            return;
        e.Handled = true;
        if (_marquee is null)
            return;
        if (press is { Drags: true, Node: { } node })
        {
            EndMarquee();
            DragNodes(node);
        }
        else if (!ReferenceEquals(Mouse.Captured, List))
        {
            Mouse.Capture(List); // 一覧の外へ出ても続ける
        }
    }

    private void DragNodes(ContentNode node)
    {
        if (Contents is not { } contents)
            return;
        contents.PickForMenu(node); // 選んでいないものから引いたら、それだけを選ぶ
        try
        {
            DragDrop.DoDragDrop(List, new DataObject(DragFormat, contents.Selected), DragDropEffects.Copy);
        }
        finally
        {
            DropHints.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>at（一覧の枠の中の位置）まで動かした。引き始めている（囲んでいるか、ファイルのドラッグ）なら true。</summary>
    internal bool MoveTo(Point at, ModifierKeys modifiers)
    {
        if (_marquee is not { } press)
            return false;
        press.At = at;
        if (!press.IsArea)
        {
            if (Math.Abs(at.X - press.Start.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(at.Y - press.Start.Y) < SystemParameters.MinimumVerticalDragDistance)
                return false;
            if (press.Drags)
                return true;
            press.IsArea = true;
            _marqueeScroll.Start();
        }
        UpdateArea(press, modifiers);
        return true;
    }

    private void UpdateArea(Press press, ModifierKeys modifiers)
    {
        var seen = Parts(List).Where(b => b.ActualHeight > 0)
            .Select(b => (Node: (ContentNode)b.DataContext, Place: b.TransformToAncestor(press.Viewer).TransformBounds(new Rect(b.RenderSize)))).ToList();
        foreach (var (node, place) in seen)
        {
            if (!press.Places.TryGetValue(node, out var known))
                continue;
            press.Scrolled = known.Y - place.Y;
            break;
        }
        foreach (var (node, place) in seen)
            press.Places[node] = Rect.Offset(place, 0, press.Scrolled);

        var area = new Rect(press.Start, new Point(press.At.X, press.At.Y + press.Scrolled));
        Contents?.PickArea(press.Places.Where(p => p.Value.IntersectsWith(area)).Select(p => p.Key).ToHashSet(),
            (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0 ? press.Before : []);

        var shown = Rect.Offset(area, 0, -press.Scrolled);
        shown.Intersect(new Rect(0, 0, press.Viewer.ActualWidth, press.Viewer.ActualHeight));
        MarqueeBox.Visibility = shown.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        if (shown.IsEmpty)
            return;
        Canvas.SetLeft(MarqueeBox, shown.X);
        Canvas.SetTop(MarqueeBox, shown.Y);
        (MarqueeBox.Width, MarqueeBox.Height) = (shown.Width, shown.Height);
    }

    /// <summary>上下の端まで引いている間、その向きにスクロールする（端から離れるほど速く）。</summary>
    private void ScrollMarquee()
    {
        if (_marquee is not { IsArea: true } press)
        {
            _marqueeScroll.Stop();
            return;
        }
        var past = press.At.Y < ScrollEdge ? press.At.Y - ScrollEdge : Math.Max(0, press.At.Y - (press.Viewer.ViewportHeight - ScrollEdge));
        if (past == 0)
            return;
        press.Viewer.ScrollToVerticalOffset(press.Viewer.VerticalOffset + Math.Clamp(past * 0.6, -90, 90));
        press.Viewer.UpdateLayout();
        UpdateArea(press, Keyboard.Modifiers);
    }

    private void OnListRelease(object sender, MouseButtonEventArgs e) => e.Handled = Release(Keyboard.Modifiers);

    /// <summary>離した。引いていなければ、押したことにする。</summary>
    internal bool Release(ModifierKeys modifiers)
    {
        if (_marquee is not { } press || Contents is not { } contents)
            return false;
        EndMarquee();
        if (press.IsArea)
            return true;
        if (press.Node is not { } node)
        {
            if (modifiers == ModifierKeys.None)
                contents.ClearSelection();
            return true;
        }
        if (node.IsHeading)
        {
            contents.PickGroup(node, keep: (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) != 0);
            return true;
        }
        contents.Pick(node, modifiers.HasFlag(ModifierKeys.Control), modifiers.HasFlag(ModifierKeys.Shift));
        if (modifiers == ModifierKeys.None)
            _ = contents.SelectAsync(node);
        return true;
    }

    private void OnListLost(object sender, MouseEventArgs e)
    {
        if (_marquee is { IsArea: true } && !ReferenceEquals(Mouse.Captured, List) && ReferenceEquals(e.OriginalSource, List))
            EndMarquee(); // ほかの窓に切り替えた
    }

    private void EndMarquee()
    {
        if (_marquee is null)
            return;
        _marquee = null;
        _marqueeScroll.Stop();
        MarqueeBox.Visibility = Visibility.Collapsed;
        if (ReferenceEquals(Mouse.Captured, List))
            List.ReleaseMouseCapture();
    }
}
