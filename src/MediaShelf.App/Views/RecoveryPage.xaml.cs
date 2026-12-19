using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>データの救出の画面。初めて開いたときに ShellView が作る。</summary>
public partial class RecoveryPage : UserControl
{
    public RecoveryPage()
    {
        InitializeComponent();
        FoundPanel.DataContextChanged += (_, _) =>
        {
            LayOutFound(); // ごみ箱 → 形で探す、と替えたときは、幅が変わらない
            ShowSafetyNote();
        };
        SizeChanged += (_, _) => ShowSafetyNote();
    }

    private RecoveryViewModel? Recovery => DataContext as RecoveryViewModel;

    /// <summary>名前の列で残りの幅を使う。狭いときは、種類と更新日時の列を出さない。</summary>
    private void OnFilesSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = Files.ActualWidth - 24; // スクロールバーの分
        KindColumn.Width = width < 560 ? 0 : 90;
        DateColumn.Width = width < 380 ? 0 : 140;
        NameColumn.Width = Math.Max(120, width - KindColumn.Width - DateColumn.Width - SizeColumn.Width);
    }

    /// <summary>チェックの形は選び方の決まりから決まるので、押したときに付いた印は捨てて、決まりのほうを変える。</summary>
    private void OnCheckClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: RecoveryFileRow row } box)
            return;
        Recovery?.Toggle(row);
        BindingOperations.GetBindingExpression(box, ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    private void OnFilesDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Files, (DependencyObject)e.OriginalSource) is ListViewItem { DataContext: RecoveryFileRow { IsFolder: true } row })
            _ = Recovery?.OpenRowAsync(row);
    }

    /// <summary>低い窓では、一覧の場所を空けるため、カードの画面でもう見せた注意の文を畳む。</summary>
    private void ShowSafetyNote() => SafetyNote.Visibility = FoundPanel.DataContext is RecoveryFoundViewModel && ActualHeight < 560 ? Visibility.Collapsed : Visibility.Visible;

    // ---- 見つけたもの ----

    /// <summary>狭いときは、選んだ画像の欄と日時の列を出さない。</summary>
    private void OnFoundSizeChanged(object sender, SizeChangedEventArgs e) => LayOutFound();

    private void LayOutFound()
    {
        PreviewPane.Visibility = FoundPanel.ActualWidth < 560 ? Visibility.Collapsed : Visibility.Visible;
        var width = FoundFiles.ActualWidth - 24; // スクロールバーの分
        if (width <= 0 || Recovery?.Found is not { } found)
            return;
        FoundDateHeader.Content = found.DateHeader;
        FoundDateColumn.Width = found.HasDates && width >= 480 ? 130 : 0;
        FoundNameColumn.Width = Math.Max(120, width - FoundDateColumn.Width - FoundSizeColumn.Width - FoundStateColumn.Width);
    }

    private void OnFoundHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not GridViewColumnHeader { Column: { } column } || Recovery?.Found is not { } found)
            return;
        _ = found.SortByAsync(column == FoundNameColumn ? RecoveryFoundSort.Name : column == FoundDateColumn ? RecoveryFoundSort.Date : column == FoundSizeColumn ? RecoveryFoundSort.Size : RecoveryFoundSort.State);
    }

    private void OnFoundCheckClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: RecoveryFoundRow row } box)
            return;
        Recovery?.Found?.Toggle(row);
        BindingOperations.GetBindingExpression(box, ToggleButton.IsCheckedProperty)?.UpdateTarget();
    }

    /// <summary>Space・Enter でチェックを切り替え、Backspace でカードへ戻る。</summary>
    private void OnFoundKeyDown(object sender, KeyEventArgs e)
    {
        if (Recovery is not { } recovery || Keyboard.Modifiers != ModifierKeys.None)
            return;
        if (e.Key is Key.Space or Key.Enter && FoundFiles.SelectedItem is RecoveryFoundRow row)
            recovery.Found?.Toggle(row);
        else if (e.Key == Key.Back)
            recovery.BackToCards();
        else
            return;
        e.Handled = true;
    }

    /// <summary>Enter でフォルダーを開き、Space でチェックを切り替え、Backspace で 1 つ上へ。</summary>
    private void OnFilesKeyDown(object sender, KeyEventArgs e)
    {
        if (Recovery is not { } recovery || Keyboard.Modifiers != ModifierKeys.None)
            return;
        switch (e.Key)
        {
            case Key.Enter when Files.SelectedItem is RecoveryFileRow { IsFolder: true } row:
                _ = recovery.OpenRowAsync(row);
                break;
            case Key.Space when Files.SelectedItem is RecoveryFileRow row:
                recovery.Toggle(row);
                break;
            case Key.Back:
                recovery.GoUp();
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
