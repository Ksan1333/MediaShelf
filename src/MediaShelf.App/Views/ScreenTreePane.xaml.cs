using System.Windows;

namespace MediaShelf.App.Views;

/// <summary>画面の左の目次（設定・タグの一覧・作者のページ・重複・バックアップ。ShellView の部品）。</summary>
public partial class ScreenTreePane : ShellPage
{
    public ScreenTreePane() => InitializeComponent();

    private void OnDiskTreeDragOver(object sender, DragEventArgs e) => ShellHost?.OnDiskTreeDragOver(sender, e);
    private void OnDiskTreeDragLeave(object sender, DragEventArgs e) => ShellHost?.OnDiskTreeDragLeave(sender, e);
    private void OnDiskTreeDrop(object sender, DragEventArgs e) => ShellHost?.OnDiskTreeDrop(sender, e);
}
