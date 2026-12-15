using System.Windows;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// 検索欄のタグの候補（2026-11-13 ユーザー希望「タグボタンは消して検索できるようにしよう。検索するときは予測変換でタグ一覧を出してみてほしい」）。
// 文字を入れているあいだも検索欄から離れないように、候補の行はフォーカスを取らない。↑↓ で候補を選び、Enter でそのタグにする（選んでいなければふつうの検索のまま）。
public partial class ShellView
{
    private void OnGallerySearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is ShellViewModel { IsHomePage: true } home)
        {
            e.Handled = SearchFromHome(home);
            return;
        }
        if (DataContext is not ShellViewModel { HasTagSuggestions: true } shell)
            return;
        var count = TagSuggestList.Items.Count;
        switch (e.Key)
        {
            case Key.Down:
                TagSuggestList.SelectedIndex = (TagSuggestList.SelectedIndex + 1) % count;
                TagSuggestList.ScrollIntoView(TagSuggestList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Up:
                TagSuggestList.SelectedIndex = TagSuggestList.SelectedIndex <= 0 ? count - 1 : TagSuggestList.SelectedIndex - 1;
                TagSuggestList.ScrollIntoView(TagSuggestList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter when TagSuggestList.SelectedItem is TagFilterRow tag:
                shell.PickTagSuggestionCommand.Execute(tag);
                e.Handled = true;
                break;
            case Key.Escape:
                shell.CloseTagSuggestions();
                e.Handled = true;
                break;
        }
    }

    /// <summary>ホームの検索欄の Enter（2026-12-15）: 入れた文字は少し待ってから渡す作りなので、待たずに渡してから探す。</summary>
    internal bool SearchFromHome(ShellViewModel shell)
    {
        GallerySearchBox.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        return shell.SearchEverything();
    }

    private void OnGallerySearchLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            shell.CloseTagSuggestions();
    }

    private void OnTagSuggestionClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagFilterRow tag } && DataContext is ShellViewModel shell)
        {
            shell.PickTagSuggestionCommand.Execute(tag);
            e.Handled = true;
        }
    }
}
