using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// ---- 削除したあと、選び直した項目まで一覧をスクロールする ----
// 2026-11-22 ユーザー指摘「削除したときに画面がその高さのままで、削除したファイルに追従しない」:
// 消したあとに同じ位置の項目を選んでも、一覧はそのままの高さだった（選んだ項目が画面の外に出ていることがある）。
// 見えていればそのまま、外にあれば見える位置まで（最小の量だけ）動かす。
public partial class WorkListPane
{
    internal void OnRevealItem(GalleryItem item) =>
        // 一覧の作り直し（行の入れ替え）が終わってから探す
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => RevealItem(item));

    private void RevealItem(GalleryItem item)
    {
        // どの一覧を出しているかは画面の値で見る（IsVisible は窓に入っていないと分からない）
        if (DataContext is not ShellViewModel shell)
            return;
        if (shell.ShowDetailList)
        {
            WorkListView.ScrollIntoView(item);
            return;
        }
        if (shell.IsPostView)
        {
            PostList.ScrollIntoView(item);
            return;
        }
        if (shell.ShowMasonryList)
        {
            if (shell.MasonryItems.IndexOf(item) is >= 0 and var at)
                Descendant<MasonryPanel>(MasonryList)?.BringIndexIntoViewPublic(at);
            return;
        }
        if (!shell.ShowCardList || CardList.ItemsSource is not IReadOnlyList<GalleryRow> rows)
            return;
        var index = -1;
        for (var i = 0; i < rows.Count && index < 0; i++)
            if (rows[i] is CardRow card && card.Items.Contains(item))
                index = i;
        if (index < 0)
            return;
        if (CardList.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement shown)
        {
            shown.BringIntoView(); // できている行（画面の近く）は、はみ出した分だけ動かす
            return;
        }
        if (Descendant<VirtualizingStackPanel>(CardList) is not { } panel)
            return;
        panel.BringIndexIntoViewPublic(index);
        (CardList.ItemContainerGenerator.ContainerFromIndex(index) as FrameworkElement)?.BringIntoView();
    }

    private static T? Descendant<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T found || Descendant<T>(child) is { } deeper && (found = deeper) is not null)
                return found;
        }
        return null;
    }
}
