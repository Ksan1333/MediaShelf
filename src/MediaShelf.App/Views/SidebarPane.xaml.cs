using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>サイドバー。ホーム・お気に入り・項目の一覧・PC・設定・ビューアの間のメディアの一覧・縦のタブ（ShellView の部品）。</summary>
public partial class SidebarPane : ShellPage
{
    public SidebarPane() => InitializeComponent();

    /// <summary>
    /// ホイール: サイドバー全体を送る（中の一覧とツリーは、自分では送らないのにホイールを受け取ってしまう）。
    /// 中身が多くて自分で送れるツリーの上では、端に着くまではそのツリーを送る。
    /// </summary>
    private void OnSideWheel(object sender, MouseWheelEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, SideScroll); node = ShellView.ParentOf(node))
            if (node is ScrollViewer { ScrollableHeight: > 0 } inner && (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight))
                return;
        SideScroll.ScrollToVerticalOffset(SideScroll.VerticalOffset - e.Delta / 120.0 * 48);
        e.Handled = true;
    }

    /// <summary>見出し（お気に入り・ライブラリ・集める・作る・ツール・PC）を押した: そのまとまりを閉じる・開く。</summary>
    private void OnNavSectionClick(object sender, MouseButtonEventArgs e)
    {
        var section = (sender as FrameworkElement)?.DataContext switch
        {
            CollectionViewGroup { Name: string name } => name,
            SideSection side => side.Name,
            _ => null,
        };
        if (section is not null && DataContext is ShellViewModel shell)
            shell.ToggleNavSection(section);
    }

    private static IReadOnlyList<WorkRow>? RowsForCollection(object sender, DragEventArgs e) =>
        sender is FrameworkElement { DataContext: NavItem { IsCollections: true } } ? ShellView.DraggedRows(e) : null;

    private void OnNavDragOver(object sender, DragEventArgs e)
    {
        e.Effects = RowsForCollection(sender, e) is null ? DragDropEffects.None : DragDropEffects.Move;
        e.Handled = true;
    }

    private void OnNavDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        // 窓を出すのは、ドラッグが終わってから（落とす処理の中で出すと、ドラッグ元が止まる）
        if (RowsForCollection(sender, e) is { Count: > 0 } rows && DataContext is ShellViewModel shell)
            Dispatcher.BeginInvoke(() => shell.CollectRowsCommand.Execute(rows));
    }

    /// <summary>左の一覧の項目の右クリック（v0.71.0）: 項目を選ばない（今のタブを動かさない）。メニューはそのまま開く。</summary>
    private void OnNavRightButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    /// <summary>
    /// 左の一覧の項目を押した（2026-11-11）: メディアの中にいるとき「メディア別」は選ばれて見えるので、選び直しが起きない。押したらメディア別のカードへ戻す。
    /// </summary>
    private void OnNavItemClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: NavItem item } && DataContext is ShellViewModel shell)
            shell.ReturnToSidebarItem(item);
    }

    /// <summary>
    /// サイドバーの一覧を押した: 丸を押した・Ctrl は見ている作品を変えずに選ぶ、Shift は範囲で選ぶ。
    /// ふつうに押すと選択を解除してその作品を開く（一覧の選択のふつうの動き）。
    /// </summary>
    private void OnViewerItemPress(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        if (VolumeAt(e.OriginalSource as DependencyObject, out var onVolumeMark) is { } volume)
        {
            // 2026-12-19: 巻も、作品と同じ選び方（丸・Ctrl・Shift）。ふつうに押したら選択を外して、ボタンがその巻を開く
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
                shell.PickVolumeRange(volume);
            else if (onVolumeMark || Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                shell.ToggleVolumePick(volume);
            else
            {
                if (shell.HasAnyPicks)
                    shell.ClearPicksCommand.Execute(null);
                return;
            }
            e.Handled = true;
            return;
        }
        if (ViewerRowAt(e.OriginalSource as DependencyObject, out var onMark) is not { } row)
            return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers.HasFlag(ModifierKeys.Shift))
            shell.PickRangeCommand.Execute(row);
        else if (onMark || modifiers.HasFlag(ModifierKeys.Control))
            shell.TogglePickCommand.Execute(row);
        else
        {
            if (shell.HasAnyPicks)
                shell.ClearPicksCommand.Execute(null);
            return;
        }
        e.Handled = true;
    }

    /// <summary>サイドバーの一覧の右クリック: その作品（選択に入っていれば選んだ作品すべて）の操作のメニューを出す。見ている作品は変えない。</summary>
    private void OnViewerItemRightClick(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        if (VolumeAt(e.OriginalSource as DependencyObject, out _) is { } volume)
        {
            shell.PickVolumeForMenu(volume); // メニュー（VolumeMenu）はこのあと、そのまま開く
            return;
        }
        if (ViewerRowAt(e.OriginalSource as DependencyObject, out _) is not { } row)
            return;
        e.Handled = true;
        shell.PickForMenu(row);
        ShellHost?.OpenViewedWorkMenu(ViewerItemList, overVideo: false);
    }

    /// <summary>
    /// source が作品の行の下の巻の枝の上か（2026-12-02 ユーザー指摘「サイドバーのアイテムを右クリックすると、巻ではなく親が選択される。
    /// その巻を消したり名前変更したりしたいだけなのに」: 巻の右クリックは巻のメニュー（VolumeMenu）に任せ、親の作品を選ばない）。
    /// </summary>
    internal static bool IsOnVolumeBranch(DependencyObject? source) => VolumeAt(source, out _) is not null;

    /// <summary>source が乗っている巻の枝（選択の丸の上なら onMark）。枝の上でなければ null。</summary>
    internal static BookVolumeItem? VolumeAt(DependencyObject? source, out bool onMark)
    {
        onMark = false;
        BookVolumeItem? found = null;
        for (var node = source; node is not null && node is not ListBoxItem; node = ShellView.ParentOf(node))
        {
            if (node is FrameworkElement { Name: "VolumePickMark" })
                onMark = true;
            if (node is FrameworkElement { DataContext: BookVolumeItem volume })
                found = volume;
        }
        return found;
    }

    /// <summary>サイドバーの一覧で source の行（丸の上なら onMark）。</summary>
    private static WorkRow? ViewerRowAt(DependencyObject? source, out bool onMark)
    {
        onMark = false;
        for (var node = source; node is not null; node = ShellView.ParentOf(node))
        {
            if (node is FrameworkElement { Name: "PickMark" })
                onMark = true;
            if (node is ListBoxItem { DataContext: WorkRow row })
                return row;
        }
        return null;
    }

    // ドラッグは一覧とツリーにまたがるので、ShellView で受ける（ShellView.FolderTree.cs）
    private void OnDiskTreeDragOver(object sender, DragEventArgs e) => ShellHost?.OnDiskTreeDragOver(sender, e);
    private void OnDiskTreeDragLeave(object sender, DragEventArgs e) => ShellHost?.OnDiskTreeDragLeave(sender, e);
    private void OnDiskTreeDrop(object sender, DragEventArgs e) => ShellHost?.OnDiskTreeDrop(sender, e);
}
