namespace MediaShelf.App.Views;

/// <summary>右下の進み具合（ShellView の部品）。</summary>
public partial class ActivityPanel : ShellPage
{
    public ActivityPanel() => InitializeComponent();

    private void OnRestAll(object sender, System.Windows.RoutedEventArgs e)
    {
        var menu = RestAllButton.ContextMenu!;
        (menu.DataContext, menu.PlacementTarget, menu.Placement) = (DataContext, RestAllButton, System.Windows.Controls.Primitives.PlacementMode.Top);
        menu.IsOpen = true;
    }

    /// <summary>札（出す作業がないときは隠れている）。</summary>
    internal System.Windows.FrameworkElement Card => Body;
}
