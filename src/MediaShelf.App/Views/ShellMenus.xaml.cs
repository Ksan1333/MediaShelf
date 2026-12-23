using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>ShellView の資源：右クリックのメニュー。</summary>
public partial class ShellMenus : ResourceDictionary
{
    public ShellMenus() => InitializeComponent();

    /// <summary>このメニューを使う画面。</summary>
    internal ShellView? Host { get; set; }

    private ShellViewModel? Shell => Host?.DataContext as ShellViewModel;

    /// <summary>
    /// カードのメニューを開いたときの相手（閉じたときに忘れる相手）。閉じるまでに一覧が作り直されるとメニューの DataContext が変わるので、
    /// 閉じたときの DataContext ではなく開いたときの相手で忘れる（2026-12-01 ユーザー指摘: 前に右クリックしたカードの作品が残り、
    /// あとで作品の右クリックの「入れる先」を選ぶと、選んだ作品ではなくその作品が移った）。
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ContextMenu, object> _openedCards = new();

    /// <summary>背景のメニューを開いた: 作品の一覧ではないギャラリー（生成結果など）では、その画面の並べ替えなどを足す。</summary>
    private void OnGalleryMenuOpened(object sender, RoutedEventArgs e) => GalleryMenus.ShowPageItems((ContextMenu)sender, Shell);

    /// <summary>「新規作成 › 作者を登録…」。どの画面からでも使える。</summary>
    private void OnRegisterAuthor(object sender, RoutedEventArgs e) => Host?.RegisterAuthor();

    /// <summary>フォルダー・作者・タグのカードのメニュー（CardMenu）を開いた: カードの中の作品を相手に決める（2026-11-13）。</summary>
    private void OnCardMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu { DataContext: { } card } menu && Shell is { } shell)
        {
            _openedCards.AddOrUpdate(menu, card);
            shell.PrepareCardMenu(card);
            AddExplorerItems(menu, shell);
        }
    }

    /// <summary>エクスプローラーの右クリックと同じ項目を足す（ExplorerMenu。2026-12-17）。短いファイルのメニューは並べて、長いメニューは 1 段中に。</summary>
    private static void AddExplorerItems(ContextMenu menu, ShellViewModel shell)
    {
        if (!ExplorerMenu.IsOn)
            return;
        var viewed = ReferenceEquals(menu.DataContext, shell); // ビューア・動画の上
        var isFile = viewed ? shell.IsLooseAction : menu.DataContext is GalleryItem { IsDiskFile: true };
        _ = ExplorerMenu.AttachAsync(menu, shell.MenuPaths(viewed), nested: !isFile,
            name => shell.StatusText = $"「{name}」を実行できませんでした");
    }

    /// <summary>作品の右クリックのメニューを開いた: カードのメニューの相手が残っていても使わない（相手は選んでいる作品）。</summary>
    private void OnWorkMenuOpened(object sender, RoutedEventArgs e)
    {
        if (Shell is { } shell)
        {
            shell.ForgetCardMenu();
            if (sender is ContextMenu menu)
                AddExplorerItems(menu, shell);
        }
    }

    /// <summary>閉じた: 項目の実行（閉じたあとに動く）が済んでから、相手を忘れる。</summary>
    private void OnCardMenuClosed(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu && _openedCards.TryGetValue(menu, out var card) && Shell is { } shell)
        {
            _openedCards.Remove(menu);
            menu.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () => shell.EndCardMenu(card));
        }
    }

    /// <summary>「入れる先」のメニューを開いたとき: 中のフォルダーを裏で読む（v0.79.0）。</summary>
    private void DestinationSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is MenuItem item)
            ShellViewModel.OpenDestinationSubmenu(item);
    }
}
