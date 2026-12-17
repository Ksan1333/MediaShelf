using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MediaShelf.App.Views;

/// <summary>画面の上の帯。パンくず・操作のアイコン・絞り込み・新着の整理の帯（ShellView の部品）。</summary>
public partial class PageBar : ShellPage
{
    public PageBar() => InitializeComponent();

    /// <summary>右上の「並べ替え」「グループ」「表示」のボタン: ボタンの Tag のメニュー（ShellMenus）を、ボタンの下に出す。</summary>
    private void OnTopMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key } button || TryFindResource(key) is not ContextMenu menu)
            return;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.DataContext = DataContext;
        menu.Closed += Reset;
        menu.IsOpen = true;

        // 閉じたら右クリックのときの出し方（マウスの位置）に戻す
        void Reset(object? s, RoutedEventArgs a)
        {
            menu.Closed -= Reset;
            menu.Placement = PlacementMode.MousePoint;
            menu.ClearValue(ContextMenu.PlacementTargetProperty);
        }
    }
}
