using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>
/// ShellView の中の 1 つの画面（設定・重複・ホームなど）の土台（2026-12-17。ShellView.xaml を部品ごとに分けた）。DataContext は ShellViewModel。
/// どの画面でも使うメニューのボタンの処理を持つ。
/// </summary>
public class ShellPage : UserControl
{
    /// <summary>この画面が入っている ShellView（まだ入っていなければ null）。</summary>
    protected ShellView? ShellHost => FindAncestor<ShellView>(this);

    /// <summary>押すとメニューを出すボタン。メニューの相手は、ボタンのメニューの今の DataContext のまま。</summary>
    protected void OnOpenButtonMenu(object sender, RoutedEventArgs e) => OpenMenu(sender);

    /// <summary>絞り込みなどのボタン: 左クリックでボタンの下にメニューを開く。相手は画面の ViewModel。</summary>
    protected void OnDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu })
            menu.DataContext = DataContext;
        OpenMenu(sender);
    }

    /// <summary>行の「…」: その行の右クリックのメニューを、ボタンの下に出す。</summary>
    protected void OnRowMenuClick(object sender, RoutedEventArgs e)
    {
        for (DependencyObject? at = sender as Button; at is not null; at = VisualTreeHelper.GetParent(at))
            if (at is FrameworkElement { ContextMenu: { } menu })
            {
                menu.PlacementTarget = (UIElement)sender;
                menu.Placement = PlacementMode.Bottom;
                menu.DataContext = (sender as FrameworkElement)?.DataContext;
                menu.IsOpen = true;
                return;
            }
    }

    /// <summary>
    /// タグ別・作者別の一覧の幅に合わせて、カードの幅を決める。一覧は右に 16 はみ出させてあり（最後のカードの右の余白の分）、
    /// 最後のカードの右端が検索欄などの右端とそろう。
    /// </summary>
    protected void OnBlockListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell && e.WidthChanged)
            shell.SetBlockCardLayout(e.NewSize.Width - ShellViewModel.CardGap - 0.5);
    }

    /// <summary>
    /// 送った先を一瞬薄くして戻す（2026-11-14 ユーザー指摘: 画面に収まっていると、ツリーを押しても何も起きないように見えた）。
    /// </summary>
    protected static void Flash(UIElement element)
    {
        var blink = new System.Windows.Media.Animation.DoubleAnimation(0.35, 1.0, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new System.Windows.Media.Animation.QuadraticEase(),
        };
        element.BeginAnimation(OpacityProperty, blink);
    }

    private static void OpenMenu(object sender)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    internal static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
    {
        for (; node is not null; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is T found)
                return found;
        return null;
    }
}
