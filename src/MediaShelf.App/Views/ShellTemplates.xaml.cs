using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>ShellView の資源：カード・行・ツリーの見た目。中にメニュー（ShellMenus）も入れている。</summary>
public partial class ShellTemplates : ResourceDictionary
{
    public ShellTemplates() => InitializeComponent();

    /// <summary>この見た目を使う画面。</summary>
    internal ShellView? Host
    {
        get => _host;
        set
        {
            _host = value;
            MergedDictionaries.OfType<ShellMenus>().Single().Host = value;
        }
    }

    private ShellView? _host;

    private ShellViewModel? Shell => Host?.DataContext as ShellViewModel;

    /// <summary>2026-11-22 動画カードのスクラブ: サムネイルの上のマウスの横位置を知らせる。</summary>
    internal void OnCardScrubMove(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WorkRow row, ActualWidth: > 0 } thumb && Shell is { } shell
            && e.LeftButton == MouseButtonState.Released)
            shell.ScrubCard(row, e.GetPosition(thumb).X / thumb.ActualWidth);
    }

    internal void OnCardScrubLeave(object sender, MouseEventArgs e)
    {
        if (Shell is { } shell)
            shell.EndScrub();
    }

    /// <summary>フォルダー画面・タグ別の左のツリーで行を選んだ: そこを開く（2026-11-13）。</summary>
    private void OnSideTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // 押した・キーで動かしたときだけ開く（画面を移ったときに、今のタグの行を選び直したのでは開かない）
        if (e.NewValue is SideTreeNode node && Shell is { } shell && sender is TreeView tree && IsUserSelection(tree))
        {
            shell.OpenSideNode(node);
            if (node.Place is not null)
                tree.Dispatcher.BeginInvoke(() => node.IsSelected = false); // 同じ場所を、もう一度押しても開けるように
        }
    }

    /// <summary>
    /// このツリーの中を押しているか、このツリーにいてキーで動かしているか。2026-12-15: 前は場所を見ていなかったので、一覧のスクロールバーなど
    /// ほかの所を押している間に裏の作業でツリーが作り直されると、WPF が選び直した先頭の行を開いて、絞り込みが「すべて」に戻ることがあった。
    /// </summary>
    private static bool IsUserSelection(TreeView tree) =>
        (tree.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed)
        || (tree.IsKeyboardFocusWithin
            && new[] { Key.Up, Key.Down, Key.Left, Key.Right, Key.Home, Key.End, Key.PageUp, Key.PageDown }.Any(Keyboard.IsKeyDown));

    /// <summary>「ピン留め」の行と、「PC」の中のフォルダーの行のメニュー（フォルダー画面にいる間のフォルダーは、一覧のカードと同じメニュー）。</summary>
    internal static ContextMenu PlaceMenu(ShellViewModel shell, SideTreeNode pin, FrameworkElement at)
    {
        var menu = new ContextMenu { PlacementTarget = at, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint, Style = PlainMenus.AppStyle(at) };
        GalleryMenus.Add(menu, "開く", () => shell.OpenPin(pin, newTab: false));
        GalleryMenus.Add(menu, "新しいタブで開く", () => shell.OpenPin(pin, newTab: true));
        menu.Items.Add(new Separator());
        if (pin.FolderPath is { } path)
        {
            if (pin.Kind == SideNodeKind.Folder)
            {
                GalleryMenus.Add(menu, "切り取り", () => shell.CopyFolderToClipboard(path, cut: true));
                GalleryMenus.Add(menu, "コピー", () => shell.CopyFolderToClipboard(path, cut: false));
            }
            GalleryMenus.Add(menu, "パスをコピー", () => shell.CopyPaths([path]));
            GalleryMenus.Add(menu, "このフォルダーに貼り付け", () => _ = shell.PasteIntoAsync(path));
            menu.Items.Add(new Separator());
            GalleryMenus.Add(menu, "エクスプローラーで開く", () => shell.OpenPathInExplorer(path, pin.Header));
        }
        GalleryMenus.Add(menu, shell.IsPinRow(pin) || shell.IsPinned(pin.FolderPath) ? ShellViewModel.UnpinText : ShellViewModel.PinText, () => shell.RemovePin(pin));
        return menu;
    }

    /// <summary>左のツリーの作者・タグの行の右クリック: カードと同じメニュー（2026-11-13 ユーザー希望「作者別とタグ別でも出るようにしてよ」）。</summary>
    private void OnSideTreeItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (!e.Handled && sender is TreeViewItem { DataContext: SideTreeNode pin } row && Shell is { } owner && (owner.IsPinRow(pin) || pin.FolderPath is not null) && owner.CardForTreeNode(pin) is null)
        {
            e.Handled = true;
            PlaceMenu(owner, pin, row).IsOpen = true;
            return;
        }
        if (e.Handled || sender is not TreeViewItem { DataContext: SideTreeNode node } item || Shell is not { } shell
            || shell.CardForTreeNode(node) is not { } card || Host!.TryFindResource("CardMenu") is not ContextMenu menu)
            return;
        e.Handled = true; // 入れ子の行（外側の行）では開かない
        item.Tag = shell; // CardMenu は PlacementTarget.Tag（ShellViewModel）の操作を使う
        menu.PlacementTarget = item;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.DataContext = card;
        menu.IsOpen = true;
    }
}
