using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class WorkContentsView : UserControl
{
    public WorkContentsView()
    {
        InitializeComponent();
    }

    private WorkContentsViewModel? Contents => DataContext as WorkContentsViewModel;

    /// <summary>まわりの暗い所をクリックしたら閉じる（ダイアログの中のクリックは閉じない）。</summary>
    private void OnBackdropClick(object sender, MouseButtonEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Backdrop) && Contents is { } contents)
        {
            contents.CloseCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>選んだ画像・テキストを右に出す。</summary>
    private void OnSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (Contents is { } contents && e.NewValue is ContentNode node)
            _ = contents.SelectAsync(node);
    }

    /// <summary>ダブルクリック: 曲は再生、フォルダーは TreeView が開閉する。</summary>
    private void OnTreeDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Contents is not { } contents || Tree.SelectedItem is not ContentNode { IsFolder: false } node)
            return;
        // ボタンなど、行以外のダブルクリックは無視する
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Tree, source) is null)
            return;
        contents.ActivateCommand.Execute(node);
        e.Handled = true;
    }

    private void OnTreeKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Contents is { } contents && Tree.SelectedItem is ContentNode node)
        {
            contents.ActivateCommand.Execute(node);
            e.Handled = true;
        }
    }
}
