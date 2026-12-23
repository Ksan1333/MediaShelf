using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>「ライブラリ」の「コレクション」。中身は ShellViewModel.Collections.cs。</summary>
public partial class CollectionsPage : UserControl
{
    private Point _pressed;
    private CollectionCard? _card;

    public CollectionsPage() => InitializeComponent();

    private void OnCardPress(object sender, MouseButtonEventArgs e) =>
        (_pressed, _card) = (e.GetPosition(this), (sender as FrameworkElement)?.DataContext as CollectionCard);

    /// <summary>カードのメニューを開いた: ピン留めの項目の文字を決める。</summary>
    private void OnCardMenuOpened(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel shell && sender is ContextMenu menu && menu.Items.OfType<MenuItem>().FirstOrDefault(i => Equals(i.Tag, "pin")) is { } pin)
            pin.Header = shell.PinTextOf(shell.PlaceOf(menu.DataContext));
    }

    private void OnPin(object sender, RoutedEventArgs e)
    {
        if (DataContext is ShellViewModel shell && shell.PlaceOf((sender as FrameworkElement)?.DataContext) is { } place)
            shell.TogglePlace(place);
    }

    /// <summary>カードをドラッグして、並びを変える。</summary>
    private void OnCardMove(object sender, MouseEventArgs e)
    {
        if (_card is not { } card || e.LeftButton != MouseButtonState.Pressed)
            return;
        var moved = e.GetPosition(this) - _pressed;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        _card = null;
        if (DataContext is not ShellViewModel { CanDragCollections: true })
            return; // 名前の順などで並べている間は、手で動かせない
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(CollectionCard), card), DragDropEffects.Move);
    }

    private void OnCardDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(typeof(CollectionCard)) ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>右半分に落としたら、そのカードの後ろ。</summary>
    private async void OnCardDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (DataContext is not ShellViewModel shell || e.Data.GetData(typeof(CollectionCard)) is not CollectionCard card
            || sender is not FrameworkElement { DataContext: CollectionCard over } area)
            return;
        var before = e.GetPosition(area).X < area.ActualWidth / 2 ? over : shell.Collections.SkipWhile(c => c != over).Skip(1).FirstOrDefault();
        try
        {
            await shell.MoveCollectionAsync(card, before);
        }
        catch (Exception ex)
        {
            shell.StatusText = "並びを変えられませんでした: " + ex.Message;
        }
    }
}
