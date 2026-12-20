using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace MediaShelf.App.Views;

/// <summary>
/// 左のツリーのスクロールの位置を覚える（2026-11-13 ユーザー希望「サイドバーをスクロールしていたらそのスクロール位置も保持してほしい」）。
/// 同じ Key のツリーは同じ位置を使う: タグ別の一覧とタグの作品の画面は別のツリーなので、画面を移ると一番上に戻っていた。
/// 出たとき（見えるようになったとき・項目を作り直したとき）に覚えた位置へ戻す。アプリを閉じるまで覚える。
/// </summary>
public static class ScrollMemory
{
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached(
        "Key", typeof(string), typeof(ScrollMemory), new PropertyMetadata(null, OnKeyChanged));

    public static string? GetKey(DependencyObject element) => (string?)element.GetValue(KeyProperty);

    public static void SetKey(DependencyObject element, string? value) => element.SetValue(KeyProperty, value);

    private static readonly Dictionary<string, double> Offsets = new(StringComparer.Ordinal);

    /// <summary>戻している途中のツリー（そのあいだの ScrollChanged では覚え直さない。出た直後の位置 0 で上書きしない）。</summary>
    private static readonly HashSet<FrameworkElement> Restoring = [];

    private static void OnKeyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
            return;
        element.Loaded -= OnShown;
        element.IsVisibleChanged -= OnVisibleChanged;
        element.RemoveHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnScrollChanged);
        if (e.NewValue is not string)
            return;
        element.Loaded += OnShown;
        element.IsVisibleChanged += OnVisibleChanged;
        element.AddHandler(ScrollViewer.ScrollChangedEvent, (ScrollChangedEventHandler)OnScrollChanged);
    }

    private static void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is FrameworkElement element)
            Restore(element);
    }

    private static void OnShown(object sender, EventArgs e)
    {
        if (sender is FrameworkElement element)
            Restore(element);
    }

    /// <summary>覚えた位置へ戻す（項目が並び終わってから）。</summary>
    private static void Restore(FrameworkElement element)
    {
        if (GetKey(element) is not { } key || !Offsets.ContainsKey(key))
            return;
        Restoring.Add(element);
        element.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            // 最初から隠れていたツリーは、出たあとの並べ替えでスクロールの部品ができる。できてから戻す
            if (FindScroller(element) is { } scroller && Offsets.TryGetValue(key, out var offset) && Math.Abs(scroller.VerticalOffset - offset) > 0.5)
                scroller.ScrollToVerticalOffset(offset);
            element.Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => Restoring.Remove(element));
        });
    }

    private static void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (sender is not FrameworkElement element || GetKey(element) is not { } key || e.OriginalSource is not ScrollViewer scroller
            || !element.IsVisible || Restoring.Contains(element))
            return;
        // 位置が動いたときだけ覚える（出たばかりのツリーが中身を並べただけの通知は、位置 0 のままなので覚えない）
        if (e.VerticalChange != 0 && scroller.ExtentHeight > 0)
            Offsets[key] = scroller.VerticalOffset;
    }

    internal static ScrollViewer? ScrollerIn(DependencyObject list) => FindScroller(list);

    private static ScrollViewer? FindScroller(DependencyObject parent)
    {
        if (parent is ScrollViewer self)
            return self;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            if (FindScroller(VisualTreeHelper.GetChild(parent, i)) is { } found)
                return found;
        }
        return null;
    }
}
