using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Views;

// 整理の画面の小さいビューア（v0.29.0）: 受信箱・要確認・整理で作品に少しの間マウスを乗せると、作品の上に出す。
// マウスを小さいビューアへ移しても閉じない（シークバー・ページめくりを使える）。作品からも小さいビューアからも離れたら閉じる。
// 映像は mpv の別のウィンドウなので WPF のマウスの出入りでは分からない。カーソルの位置で確かめる。
public partial class ShellView
{
    private readonly DispatcherTimer _hoverOpenTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(450) };
    private readonly DispatcherTimer _hoverWatch = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(150) };
    private FrameworkElement? _hoverAnchor;
    private FrameworkElement? _pendingAnchor;
    private WorkSummary? _pendingWork;
    private int _hoverMisses;

    private void InitHoverPreview()
    {
        _hoverOpenTimer.Tick += (_, _) => OpenHoverPreview();
        _hoverWatch.Tick += (_, _) => WatchHoverPreview();
    }

    private void OnHoverMove(object sender, MouseEventArgs e)
    {
        if (DataContext is not ShellViewModel { IsHoverPreviewPage: true } shell || shell.IsMediaListVisible
            || e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed)
        {
            CancelPendingHover();
            return;
        }
        var (work, anchor) = FindHoverWork(e.OriginalSource as DependencyObject);
        if (work is null || anchor is null)
        {
            CancelPendingHover();
            return;
        }
        if (shell.HoverPreview?.Work.Id == work.Id && ReferenceEquals(anchor, _hoverAnchor))
        {
            CancelPendingHover();
            return;
        }
        if (_pendingWork?.Id == work.Id && ReferenceEquals(anchor, _pendingAnchor))
            return;
        (_pendingWork, _pendingAnchor) = (work, anchor);
        _hoverOpenTimer.Stop();
        _hoverOpenTimer.Start();
    }

    private void OnHoverLeave(object sender, MouseEventArgs e) => CancelPendingHover();

    /// <summary>2026-11-22 動画カードのスクラブ: サムネイルの上のマウスの横位置を知らせる。</summary>
    private void OnCardScrubMove(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WorkRow row, ActualWidth: > 0 } thumb && DataContext is ShellViewModel shell
            && e.LeftButton == MouseButtonState.Released)
            shell.ScrubCard(row, e.GetPosition(thumb).X / thumb.ActualWidth);
    }

    private void OnCardScrubLeave(object sender, MouseEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            shell.EndScrub();
    }

    private void CancelPendingHover()
    {
        _hoverOpenTimer.Stop();
        (_pendingWork, _pendingAnchor) = (null, null);
    }

    /// <summary>一覧の単クリック（v0.30.0）: すぐに、クリックした作品の上に小さいビューアを出す。</summary>
    private void OnClickPreview(WorkRow row)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        var (work, anchor) = FindHoverWork(Mouse.DirectlyOver as DependencyObject);
        if (work?.Id != row.Work.Id || anchor is null)
            return;
        CancelPendingHover();
        if (shell.HoverPreview?.Work.Id == work.Id)
            return;
        _hoverAnchor = anchor;
        HoverPopup.IsOpen = false;
        HoverPopup.PlacementTarget = anchor;
        _ = shell.ShowHoverPreviewAsync(work, clicked: true);
    }

    private void OpenHoverPreview()
    {
        _hoverOpenTimer.Stop();
        if (_pendingWork is not { } work || _pendingAnchor is not { } anchor || DataContext is not ShellViewModel shell || !IsCursorOver(anchor))
            return;
        CancelPendingHover();
        _hoverAnchor = anchor;
        HoverPopup.IsOpen = false;
        HoverPopup.PlacementTarget = anchor;
        _ = shell.ShowHoverPreviewAsync(work);
    }

    /// <summary>小さいビューアの中身が変わった: 作品の上で開き直す（映像のウィンドウも作り直す）。</summary>
    private void OnHoverPreviewChanged(ShellViewModel shell)
    {
        if (shell.IsQuickLook || _quickLook is { IsOpen: true })
        {
            HoverPopup.IsOpen = false;
            _hoverWatch.Stop();
            ShowQuickLook(shell);
            return;
        }
        HoverPopup.IsOpen = false;
        if (shell.HoverPreview is null)
        {
            _hoverWatch.Stop();
            return;
        }
        HoverPopup.IsOpen = true;
        _hoverMisses = 0;
        _hoverWatch.Start();
    }

    // ---- クイックルック（2026-12-16。Space）: 同じ中身を、画面の真ん中に大きく出す ----

    private System.Windows.Controls.Primitives.Popup? _quickLook;

    private void ShowQuickLook(ShellViewModel shell)
    {
        if (shell.HoverPreview is not { } preview || !shell.IsQuickLook)
        {
            if (_quickLook is { IsOpen: true })
                _quickLook.IsOpen = false;
            return;
        }
        if (!IsLoaded)
            return; // 窓に載せていない画面（テスト・見本の絵）では出さない
        if (_quickLook is null)
        {
            _quickLook = new System.Windows.Controls.Primitives.Popup
            {
                Child = new HoverPreviewView(), PlacementTarget = this, Placement = System.Windows.Controls.Primitives.PlacementMode.Center,
                AllowsTransparency = false, StaysOpen = false, Focusable = false,
            };
            _quickLook.Closed += (_, _) =>
            {
                // ほかのところを押して閉じた（作品を替えるために閉じたときは、もう次の中身が入っている）
                if (!_reopening && DataContext is ShellViewModel { IsQuickLook: true } current)
                    current.HideHoverPreview();
            };
        }
        var view = (HoverPreviewView)_quickLook.Child;
        // 映像のウィンドウは作品ごとに作り直すので、動画の前後では開き直す。画像どうしなら開いたまま替える
        if (_quickLook.IsOpen && (preview.IsVideo || view.DataContext is HoverPreviewViewModel { IsVideo: true }))
        {
            _reopening = true;
            _quickLook.IsOpen = false;
            _reopening = false;
        }
        view.ShowLarge(ActualWidth, ActualHeight);
        view.DataContext = preview;
        _quickLook.IsOpen = true;
    }

    private bool _reopening;

    private void WatchHoverPreview()
    {
        if (DataContext is not ShellViewModel { HoverPreview: { } preview } shell)
        {
            _hoverWatch.Stop();
            return;
        }
        if (!shell.CanKeepHoverPreview || shell.IsMediaListVisible)
        {
            shell.HideHoverPreview(); // ビューア・動画だけで開いた
            return;
        }
        var overPopup = HoverPopup.Child is FrameworkElement popup && IsCursorOver(popup);
        // 一覧の行は使い回されるので、まだ同じ作品の行かも確かめる
        var overAnchor = _hoverAnchor is { IsVisible: true } anchor && WorkOf(anchor.DataContext)?.Id == preview.Work.Id && IsCursorOver(anchor);
        _hoverMisses = overPopup || overAnchor ? 0 : _hoverMisses + 1;
        if (_hoverMisses >= 3)
            shell.HideHoverPreview();
    }

    private static WorkSummary? WorkOf(object? item) => item switch
    {
        WorkRow row => row.Work,
        _ => null,
    };

    /// <summary>マウスの下の作品と、その作品の行・カードのいちばん外側の要素（小さいビューアをその上に出す）。</summary>
    private static (WorkSummary? Work, FrameworkElement? Anchor) FindHoverWork(DependencyObject? from)
    {
        object? item = null;
        FrameworkElement? anchor = null;
        for (var at = from; at is not null; at = at is Visual or Visual3D ? VisualTreeHelper.GetParent(at) : LogicalTreeHelper.GetParent(at))
        {
            if (at is not FrameworkElement element)
                continue;
            if (item is null)
            {
                if (element.DataContext is HoverPreviewViewModel)
                    return (null, null);
                if (WorkOf(element.DataContext) is not null)
                    (item, anchor) = (element.DataContext, element);
            }
            else if (ReferenceEquals(element.DataContext, item))
            {
                anchor = element;
            }
            else
            {
                break;
            }
        }
        return (WorkOf(item), anchor);
    }

    private static bool IsCursorOver(FrameworkElement element)
    {
        if (PresentationSource.FromVisual(element) is null || element.ActualWidth <= 0 || !GetCursorPos(out var cursor))
            return false;
        var a = element.PointToScreen(new Point(0, 0));
        var b = element.PointToScreen(new Point(element.ActualWidth, element.ActualHeight));
        return cursor.X >= Math.Min(a.X, b.X) && cursor.X <= Math.Max(a.X, b.X) && cursor.Y >= Math.Min(a.Y, b.Y) && cursor.Y <= Math.Max(a.Y, b.Y);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorPoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out CursorPoint point);
}
