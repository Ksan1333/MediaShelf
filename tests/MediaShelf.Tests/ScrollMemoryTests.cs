using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.Views;

namespace MediaShelf.Tests;

/// <summary>
/// 左のツリーのスクロールの位置（2026-11-13 ユーザー希望「サイドバーをスクロールしていたらそのスクロール位置も保持してほしい」）:
/// 同じ Key のツリーは、片方でスクロールした位置で、もう片方も出る（タグ別の一覧 → タグの作品の画面）。
/// </summary>
public sealed class ScrollMemoryTests
{
    [Fact]
    public void TreesWithTheSameKey_ShareTheScrollPosition()
    {
        var (first, second) = StaRunner.Run(() =>
        {
            var key = "test-" + Guid.NewGuid().ToString("N");
            var items = Enumerable.Range(1, 200).Select(i => $"タグ {i}").ToList();
            var a = new TreeView { ItemsSource = items };
            var b = new TreeView { ItemsSource = items, Visibility = Visibility.Collapsed };
            ScrollMemory.SetKey(a, key);
            ScrollMemory.SetKey(b, key);
            var panel = new Grid();
            panel.Children.Add(a);
            panel.Children.Add(b);
            var window = new Window { Content = panel, Left = -10000, Top = -10000, Width = 200, Height = 300, ShowActivated = false, ShowInTaskbar = false };
            window.Show();
            try
            {
                a.UpdateLayout();
                Pump(); // 出たときの処理を済ませる（実際の操作でも、スクロールできるのはそのあと）
                Scroller(a).ScrollToVerticalOffset(400);
                a.UpdateLayout();
                Pump();
                var shown = Scroller(a).VerticalOffset;
                // 画面を移る: a を隠して b を出す
                a.Visibility = Visibility.Collapsed;
                b.Visibility = Visibility.Visible;
                b.UpdateLayout();
                Pump();
                return (shown, Scroller(b).VerticalOffset);
            }
            finally
            {
                window.Close();
            }
        });
        Assert.True(first > 100, $"a がスクロールしていない（{first}）");
        Assert.Equal(first, second);
    }

    private static ScrollViewer Scroller(DependencyObject parent)
    {
        if (parent is ScrollViewer self)
            return self;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            if (Find(VisualTreeHelper.GetChild(parent, i)) is { } found)
                return found;
        }
        throw new InvalidOperationException("ScrollViewer がない");

        static ScrollViewer? Find(DependencyObject node)
        {
            if (node is ScrollViewer scroller)
                return scroller;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            {
                if (Find(VisualTreeHelper.GetChild(node, i)) is { } found)
                    return found;
            }
            return null;
        }
    }

    /// <summary>後回しにした処理（覚えた位置へ戻す）を終わらせる。</summary>
    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => frame.Continue = false);
        Dispatcher.PushFrame(frame);
    }
}
