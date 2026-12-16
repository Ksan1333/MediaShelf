using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// ---- カード表示・段組みのキー操作（2026-12-15） ----
// 前はカードをマウスでしか選べなかった（詳細の一覧は ListView なので、はじめから矢印と Enter が使える）。エクスプローラーと同じく、
// 矢印・Home / End・PageUp / PageDown で選び、Shift を押しながらなら範囲で選び、Enter で開く。
public partial class ShellView
{
    /// <summary>キーで最後に選んだ項目と、↑↓ を続けている間の列（<see cref="GalleryMove.InRows"/>）。</summary>
    private GalleryItem? _keyItem;

    private int _keyColumn = -1;

    /// <summary>今の画面の検索欄（Ctrl+F で移る先。v0.60.0 から一覧とタグ、2026-12-15 から作者別・ホームも）。なければ null。</summary>
    internal TextBox? SearchBoxOf(ShellViewModel shell) =>
        shell.ShowSearchBox ? GallerySearchBox
        : shell.IsTagsPage ? TagSearchBox
        : shell.IsSettingsPage ? SettingsSearchBox
        : shell.IsAuthorCardsPage ? AuthorSearchBox
        : shell.IsArtistsPage ? (ArtistsHost.Content as Collect.ArtistsPage)?.SearchBox
        : shell.IsComikePage ? (ComikeHost.Content as Collect.ComikePage)?.SearchBox
        : shell.IsCreatePage ? CreateSearchBox
        : shell.ShowArrivalParts ? _collect?.ArrivalSearch
        : null;

    /// <summary>一覧のキーなら、動かして true。</summary>
    internal bool OnGalleryKey(ShellViewModel shell, Key key, ModifierKeys modifiers, bool isRepeat)
    {
        if (!shell.IsGalleryPage || !(shell.ShowCardList || shell.ShowMasonryList) || shell.Items.Count == 0)
            return false;
        if (key == Key.Enter)
        {
            // 範囲で選んでいるときは、最後に選んだ（動かしている側の）もの
            if (modifiers != ModifierKeys.None || !IsForGallery(Keyboard.FocusedElement, enter: true)
                || (shell.SelectionEnd is { IsSelected: true } end ? end : shell.SelectedItem) is not { } item)
                return false;
            if (!isRepeat && shell.OpenItemCommand.CanExecute(item))
                shell.OpenItemCommand.Execute(item);
            return true;
        }
        if (key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Home or Key.End or Key.PageUp or Key.PageDown)
            || modifiers is not (ModifierKeys.None or ModifierKeys.Shift) || !IsForGallery(Keyboard.FocusedElement, enter: false))
            return false;
        MoveInGallery(shell, key, extend: modifiers == ModifierKeys.Shift);
        if (!Gallery.IsKeyboardFocusWithin)
            Gallery.Focus();
        return true;
    }

    /// <summary>
    /// フォーカスが、自分で矢印や Enter を使う部品（入力欄・左の一覧・ツリー・メニューなど）になければ、一覧に効かせる。
    /// 操作のボタンを押したあとは、矢印は一覧へ、Enter はそのボタンへ。
    /// </summary>
    internal bool IsForGallery(IInputElement? focused, bool enter) =>
        focused is null or Window || ReferenceEquals(focused, this) || ReferenceEquals(focused, Gallery)
        || !enter && focused is ButtonBase and not RadioButton && IsWithin((DependencyObject)focused, MainContent);

    /// <summary>選ぶ項目を動かして、見えるところまでスクロールする。</summary>
    internal void MoveInGallery(ShellViewModel shell, Key key, bool extend)
    {
        var from = shell.SelectionEnd ?? shell.SelectedItem;
        if (!ReferenceEquals(from, _keyItem))
            _keyColumn = -1;
        if (TargetOf(shell, from, key) is not { } target)
            return;
        if (!shell.IsQuickLook) // 大きく見ているときは、選んだものに替わる（FollowQuickLook）
            shell.HideHoverPreview(); // 前の作品の小さいビューアを残さない
        (extend ? shell.SelectRangeCommand : shell.SelectCommand).Execute(target);
        _keyItem = target;
        RevealItem(target);
        ShowTopAbove(shell, target);
    }

    /// <summary>いちばん上の段へ来たら、その上の見出しと余白も見えるように、一覧の先頭まで戻す。</summary>
    private void ShowTopAbove(ShellViewModel shell, GalleryItem target)
    {
        if (shell.ShowMasonryList)
        {
            if (Descendant<MasonryPanel>(MasonryList) is { } panel && panel.Neighbor(-1, Key.Home) is >= 0 and var first
                && panel.PlaceOf(shell.MasonryItems.IndexOf(target)).Y <= panel.PlaceOf(first).Y)
                panel.SetVerticalOffset(0);
        }
        else if (shell.Rows?.OfType<CardRow>().FirstOrDefault() is { } top && top.Items.Contains(target))
        {
            Descendant<ScrollViewer>(CardList)?.ScrollToTop();
        }
    }

    private GalleryItem? TargetOf(ShellViewModel shell, GalleryItem? from, Key key)
    {
        if (shell.ShowMasonryList)
        {
            if (Descendant<MasonryPanel>(MasonryList) is not { } panel)
                return null;
            var to = panel.Neighbor(from is null ? -1 : shell.MasonryItems.IndexOf(from), key);
            return to < 0 ? null : shell.MasonryItems[to] as GalleryItem;
        }
        if (shell.Rows is not { } rows)
            return null;
        return GalleryMove.InRows(rows, from, key, CardRowsPerPage(), ref _keyColumn) ?? FirstShownCard(rows);
    }

    /// <summary>画面に入るカードの行の数（1 行は重ねて、どこまで見たか分かるようにする）。</summary>
    private int CardRowsPerPage() =>
        Descendant<ScrollViewer>(CardList) is { ViewportHeight: > 0 and var view } && Descendant<CardRowPanel>(CardList) is { ActualHeight: > 0 and var row }
            ? Math.Max(1, (int)(view / row) - 1) : 1;

    /// <summary>まだ何も選んでいないとき: 見えている最初のカード。</summary>
    private GalleryItem? FirstShownCard(IReadOnlyList<GalleryRow> rows)
    {
        if (Descendant<ScrollViewer>(CardList) is { } scroller)
            for (var i = 0; i < rows.Count; i++)
                if (rows[i] is CardRow { Items.Count: > 0 } card && CardList.ItemContainerGenerator.ContainerFromIndex(i) is FrameworkElement shown
                    && shown.TranslatePoint(new Point(0, shown.ActualHeight / 2), scroller).Y > 0)
                    return card.Items[0];
        return rows.OfType<CardRow>().FirstOrDefault()?.Items.FirstOrDefault();
    }
}
