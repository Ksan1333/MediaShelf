using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// エクスプローラーからファイル・フォルダーを落として入れる（2026-11-22 ユーザー希望「エクスプローラーからファイルをドラッグアンドドロップして入れることができるようにしてほしい(MediaShelfに)」）。
// 窓のどこに落としても受け取る。入れる先と、移すか写すかは ShellViewModel が決める（ShellViewModel.ExternalDrop.cs）。ドラッグ中は下の札に、落としたら何をするかを出す。
// 窓の中のドラッグ（作品を左のツリー・一覧のフォルダーへ移す）とは形式で分ける（そちらは WorkRowsFormat だけを持ち、ファイルの一覧は持たない）。
// 窓の外からのドラッグは先に（Preview で）受け取るので、一覧・ツリーのドラッグの処理には届かない。
public partial class ShellView
{
    /// <summary>今のドラッグのデータと、その中のファイルの一覧（同じドラッグの間は読み直さない）。</summary>
    private (IDataObject Data, string[]? Files)? _externalData;

    /// <summary>落とす先として目立たせているもの（ポインターの下のフォルダー・メディアのカード・ツリーの行）と、その上に来た時刻。</summary>
    private object? _externalTarget;
    private DateTime _externalTargetSince;

    /// <summary>窓の外から持ってきたファイル・フォルダー（フルパス）。窓の中のドラッグ・ファイルでないものなら null。</summary>
    private string[]? ExternalFiles(DragEventArgs e)
    {
        if (_externalData is { } cached && ReferenceEquals(cached.Data, e.Data))
            return cached.Files;
        string[]? files = null;
        try
        {
            if (!e.Data.GetDataPresent(WorkRowsFormat) && e.Data.GetDataPresent(DataFormats.FileDrop))
                files = e.Data.GetData(DataFormats.FileDrop) as string[];
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            files = null; // 読めないドラッグ（ほかのアプリの形式など）は受け取らない
        }
        _externalData = (e.Data, files is { Length: > 0 } ? files : null);
        return _externalData.Value.Files;
    }

    /// <summary>押しているキー（Shift で移す・Ctrl で写す）と、ドラッグ元が許す操作。</summary>
    private static DropKeys KeysOf(DragEventArgs e) => new(
        (e.KeyStates & DragDropKeyStates.ShiftKey) != 0, (e.KeyStates & DragDropKeyStates.ControlKey) != 0,
        (e.AllowedEffects & DragDropEffects.Move) != 0, (e.AllowedEffects & DragDropEffects.Copy) != 0);

    /// <summary>ポインターの下の、落とす先になりうるもの（一覧のフォルダー・メディアのカードと行、左のツリーの行）。</summary>
    private static object? DropPointAt(DependencyObject? source)
    {
        for (var node = source; node is not null; node = ParentOf(node))
        {
            if (node is FrameworkElement { DataContext: FolderItem or GroupCard } card && (card is ListViewItem || card.Name == "Card"))
                return card.DataContext;
            if (node is TreeViewItem { DataContext: SideTreeNode or MoveDestination } item)
                return item.DataContext;
        }
        return null;
    }

    private void OnExternalDragOver(object sender, DragEventArgs e)
    {
        if (ExternalFiles(e) is not { } files || DataContext is not ShellViewModel shell)
            return; // 窓の中のドラッグは、一覧・ツリーの処理に任せる
        e.Handled = true;
        var plan = shell.UpdateExternalDrag(files, DropPointAt(e.OriginalSource as DependencyObject), KeysOf(e));
        e.Effects = plan.Action switch
        {
            DropAction.Move => DragDropEffects.Move,
            DropAction.Copy => DragDropEffects.Copy,
            _ => DragDropEffects.None,
        };
        ShowExternalTarget(plan.Target, e);
        ExpandAndScroll(e);
    }

    private void OnExternalDragLeave(object sender, DragEventArgs e)
    {
        if (ExternalFiles(e) is null || DataContext is not ShellViewModel shell)
            return;
        e.Handled = true;
        // 中の部品の間を動いたときにも届くが、同じ呼び出しの中ですぐ次の部品の DragEnter で出し直すので、ちらつかない
        shell.EndExternalDrag();
        ShowExternalTarget(null, e);
    }

    private async void OnExternalDrop(object sender, DragEventArgs e)
    {
        if (ExternalFiles(e) is not { } files || DataContext is not ShellViewModel shell)
            return;
        e.Handled = true;
        _externalData = null;
        var pointed = DropPointAt(e.OriginalSource as DependencyObject);
        var keys = KeysOf(e);
        // 入れるのはこちらで行う。ドラッグ元（エクスプローラー）に元を消させないよう、移すときも「コピー」と返す
        e.Effects = shell.UpdateExternalDrag(files, pointed, keys).CanDrop ? DragDropEffects.Copy : DragDropEffects.None;
        ShowExternalTarget(null, e);
        try
        {
            await shell.DropExternalAsync(files, pointed, keys);
        }
        catch (Exception ex)
        {
            shell.StatusText = "入れられませんでした: " + ex.Message;
        }
    }

    /// <summary>
    /// 窓の中のドラッグで、どの部品も受け取らなかった（落とせない場所）: 落とせない形にする（窓全体で落とせるようにしたので、
    /// 何もしない部品の上では、ドラッグ元が許す操作のままになってしまう）。
    /// </summary>
    private void OnUnhandledDrag(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>落とす先を目立たせる（一覧のフォルダー・メディアのカードは枠、左のツリーは行の色。新着の整理の入れる先のツリーは行を選ぶ）。null なら消す。</summary>
    private void ShowExternalTarget(object? target, DragEventArgs e)
    {
        if (!ReferenceEquals(target, _externalTarget))
        {
            _externalTarget = target;
            _externalTargetSince = DateTime.UtcNow;
        }
        SetGalleryDropTarget(target as GalleryItem);
        SetDiskTreeDropTarget(target as SideTreeNode);
        var item = target is MoveDestination ? DropItemAt(e.OriginalSource as DependencyObject) : null;
        if (!ReferenceEquals(item, _dropTarget))
        {
            ClearDropTarget();
            _dropTarget = item;
            if (item is not null)
                item.IsSelected = true;
        }
    }

    /// <summary>ツリーの行の上でしばらく止めたら中を開き、ツリー・一覧の端ではスクロールする（作品をドラッグするときと同じ。見えていない先へも落とせるように）。</summary>
    private void ExpandAndScroll(DragEventArgs e)
    {
        if (_externalTarget is not null && DateTime.UtcNow - _externalTargetSince > HoverExpandDelay)
        {
            if (_externalTarget is SideTreeNode { IsExpanded: false, FolderPath: not null } node)
                node.IsExpanded = true;
            else if (_dropTarget is { IsExpanded: false } item)
                item.IsExpanded = true;
        }
        if (DiskTreeView.IsVisible && IsInside(DiskTreeView, e))
            AutoScroll(e, DiskTreeView);
        else if (FolderTree.IsVisible && IsInside(FolderTree, e))
            AutoScroll(e);
        else if (CardList.IsVisible && IsInside(CardList, e))
            AutoScroll(e, CardList);
        else if (MasonryList.IsVisible && IsInside(MasonryList, e))
            AutoScroll(e, MasonryList);
        else if (WorkListView.IsVisible && IsInside(WorkListView, e))
            AutoScroll(e, WorkListView);
    }
}
