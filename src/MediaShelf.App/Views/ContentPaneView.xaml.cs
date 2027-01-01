using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class ContentPaneView : UserControl
{
    public ContentPaneView() => InitializeComponent();

    private ContentPane? Pane => DataContext as ContentPane;

    private WorkContentsViewModel? Contents
    {
        get
        {
            for (DependencyObject? at = this; at is not null; at = VisualTreeHelper.GetParent(at))
            {
                if (at is WorkContentsView view)
                    return view.DataContext as WorkContentsViewModel;
            }
            return null;
        }
    }

    /// <summary>さわった方に、次に押したファイルを出す。</summary>
    private void OnTouched(object sender, RoutedEventArgs e)
    {
        if (Pane is { } pane)
            Contents?.Activate(pane);
    }

    private void OnImageWheel(object sender, MouseWheelEventArgs e)
    {
        if (Pane is not { } pane)
            return;
        (e.Delta < 0 ? pane.NextImageCommand : pane.PreviousImageCommand).Execute(null);
        e.Handled = true;
    }

    private void OnCoverClick(object sender, RoutedEventArgs e)
    {
        if (Contents is not { } contents || CoverButton.ContextMenu is not { } menu)
            return;
        (menu.DataContext, menu.PlacementTarget, menu.Placement) = (contents, CoverButton, PlacementMode.Top);
        menu.IsOpen = true;
    }

    private void OnFollowClick(object sender, RoutedEventArgs e)
    {
        if (Contents is { } contents)
            contents.FollowsPlayback = !contents.FollowsPlayback;
    }

    private void OnFindClick(object sender, RoutedEventArgs e)
    {
        if (Pane is { IsFinding: true } pane)
            pane.ToggleFindCommand.Execute(null);
        else
            Find();
    }

    /// <summary>文の中を探す欄を出して、そこへ移る（Ctrl+F）。文を出していなければ false。</summary>
    internal bool Find()
    {
        if (Pane is not { CanSearch: true } pane)
            return false;
        if (!pane.IsFinding)
            pane.ToggleFindCommand.Execute(null);
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            FindBox.Focus();
            FindBox.SelectAll();
        });
        return true;
    }

    private void OnFindKey(object sender, KeyEventArgs e)
    {
        if (Pane is not { } pane)
            return;
        switch (e.Key)
        {
            case Key.Enter:
                FindBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource(); // 打ってすぐの Enter でも、今の字で探す
                (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? pane.PreviousMatchCommand : pane.NextMatchCommand).Execute(null);
                break;
            case Key.Escape:
                pane.ToggleFindCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void OnPageShown(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PdfPageItem page })
            _ = page.ShowAsync();
    }

    private void OnPageGone(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: PdfPageItem page })
            page.Drop();
    }
}

/// <summary>幅いっぱいで、高さは幅の Aspect 倍の枠（PDF のページ。描く前から、描いたあとと同じ高さにする）。</summary>
public sealed class PageFrame : Decorator
{
    public static readonly DependencyProperty AspectProperty = DependencyProperty.Register(
        nameof(Aspect), typeof(double), typeof(PageFrame), new FrameworkPropertyMetadata(1.414, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double Aspect
    {
        get => (double)GetValue(AspectProperty);
        set => SetValue(AspectProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        var width = double.IsInfinity(constraint.Width) ? 600 : constraint.Width;
        var size = new Size(width, width * Aspect);
        Child?.Measure(size);
        return size;
    }
}
