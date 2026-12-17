namespace MediaShelf.App.Views;

/// <summary>右下の進み具合（ShellView の部品）。</summary>
public partial class ActivityPanel : ShellPage
{
    public ActivityPanel() => InitializeComponent();

    /// <summary>札（出す作業がないときは隠れている）。</summary>
    internal System.Windows.FrameworkElement Card => Body;
}
