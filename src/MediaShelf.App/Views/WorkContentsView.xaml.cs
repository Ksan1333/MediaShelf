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

    /// <summary>サムネイルの並びが画面に出た（フォルダーを開いた）ら、小さな絵を読む。</summary>
    private void OnGalleryLoaded(object sender, RoutedEventArgs e)
    {
        if (Contents is { } contents && sender is FrameworkElement { DataContext: ContentNode { IsGallery: true } gallery })
            contents.LoadThumbnailsCommand.Execute(gallery);
    }

    private void OnThumbnailClick(object sender, MouseButtonEventArgs e)
    {
        if (Contents is { } contents && sender is FrameworkElement { DataContext: ContentNode image })
        {
            contents.ShowImageCommand.Execute(image);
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
