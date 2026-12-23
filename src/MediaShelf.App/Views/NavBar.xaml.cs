using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MediaShelf.App.Views;

/// <summary>タブの下の 2 段。戻る・進む・アドレスバー・検索と、操作のボタン（ShellView の部品）。どの画面でも同じ場所に出す。</summary>
public partial class NavBar : ShellPage
{
    public NavBar() => InitializeComponent();

    /// <summary>狭い窓では、検索欄を細くし、ボタンの文字を隠す（アイコンだけにする。名前はツールチップ）。</summary>
    private void OnBarSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged)
            return;
        var width = e.NewSize.Width;
        SearchColumn.Width = new GridLength(width < 1000 ? 210 : 300);
        Resources["BarLabel"] = Resources[width < 1120 ? "BarLabelHidden" : "BarLabelShown"];
        OwnViewSlot.Visibility = width < 1340 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>▾ のあるボタン: ボタンの Tag のメニュー（ShellMenus）を、ボタンの下に出す。</summary>
    private void OnTopMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string key } button)
            OpenBelow(button, key);
    }

    /// <summary>フィルター（Tag は、絞り込んでいる印に使っている）。</summary>
    private void OnFilterClick(object sender, RoutedEventArgs e) => OpenBelow((Button)sender, "FilterMenu");

    private void OpenBelow(Button button, string key)
    {
        if (GalleryMenus.Below(key, button, DataContext as ViewModels.ShellViewModel) is { } own)
        {
            own.IsOpen = true; // 作品の一覧ではない画面
            return;
        }
        if (TryFindResource(key) is not ContextMenu menu)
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
