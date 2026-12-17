using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>窓のいちばん上の帯。アイコン・戻る・進む・更新・画面のタブ・検索・窓のボタン（ShellView の部品）。</summary>
public partial class TopBar : ShellPage
{
    public TopBar()
    {
        InitializeComponent();
        ScreenTabBox.SelectionChanged += OnScreenTabSelected;
    }

    private void OnTabStripSizeChanged(object sender, SizeChangedEventArgs e) => ShellHost?.OnTabStripSizeChanged(sender, e);

    /// <summary>
    /// タブを選び直した（2026-11-12「タブをアニメーションのように塗るっと動くようにしたい」）: 今のタブの地をふわっと出す。
    /// 最初の表示（窓を開いたとき）はすぐ出す（画面の確かめの絵にも、選んだタブがそのまま描かれるように）。
    /// </summary>
    private void OnScreenTabSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!ScreenTabBox.IsLoaded || ScreenTabBox.SelectedItem is not { } tab
            || ScreenTabBox.ItemContainerGenerator.ContainerFromItem(tab) is not ListBoxItem item)
            return;
        item.BringIntoView(); // 2026-12-16: サイドバーの縦の並びは、多いとスクロールする
        item.ApplyTemplate();
        if (item.Template?.FindName("Sel", item) is UIElement selected)
            selected.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(180)))
            {
                EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            });
    }

    // ── 窓のボタン（タブの帯がタイトルバーの位置にあるので自分で出す） ──

    private void OnMinimizeWindow(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } window)
            SystemCommands.MinimizeWindow(window);
    }

    private void OnMaximizeWindow(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is not { } window)
            return;
        if (window.WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(window);
        else
            SystemCommands.MaximizeWindow(window);
    }

    private void OnCloseWindow(object sender, RoutedEventArgs e) => Window.GetWindow(this)?.Close();

    /// <summary>最大化・元に戻すのボタンの絵を、窓の状態に合わせる。</summary>
    internal void ShowWindowState(bool maximized)
    {
        MaximizeGlyph.Text = maximized ? "\uE923" : "\uE922"; // 元に戻す・最大化
        MaximizeButton.ToolTip = maximized ? "元に戻す" : "最大化";
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, maximized ? "元に戻す" : "最大化");
    }
}
