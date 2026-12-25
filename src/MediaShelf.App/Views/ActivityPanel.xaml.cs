namespace MediaShelf.App.Views;

/// <summary>裏の作業の一覧（左の一覧の下の行を押すと、その横に開く。2026-12-25 までは右下に浮かせていて、下のボタンやカードに被っていた）。</summary>
public partial class ActivityPanel : ShellPage
{
    public ActivityPanel() => InitializeComponent();

    private void OnRestAll(object sender, System.Windows.RoutedEventArgs e)
    {
        var menu = RestAllButton.ContextMenu!;
        (menu.DataContext, menu.PlacementTarget, menu.Placement) = (DataContext, RestAllButton, System.Windows.Controls.Primitives.PlacementMode.Bottom);
        menu.IsOpen = true;
    }
}
