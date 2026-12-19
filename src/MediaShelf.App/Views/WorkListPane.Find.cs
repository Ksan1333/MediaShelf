using System.Windows;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// ---- 打った文字の項目へ飛ぶ（2026-12-19。どの表示でも）----
public partial class WorkListPane
{
    private readonly GalleryFind _find = new();

    /// <summary>続けて打っている途中か（Space や、1 文字のキーの操作より、文字として受け取る）。</summary>
    internal bool IsFinding => _find.IsActive(Environment.TickCount64);

    /// <summary>一覧で打った文字なら、その項目を選んで見えるところまで動かし、true。</summary>
    internal bool FindTyped(ShellViewModel shell, string text, IInputElement? focused)
    {
        if (text.Length == 0 || text.Any(char.IsControl) || text == " " && !IsFinding || !shell.IsGalleryPage
            || !IsForGallery(focused, enter: false) && !(focused is DependencyObject && WorkListView.IsKeyboardFocusWithin))
            return false;
        var items = ShownItems(shell);
        if (items.Count == 0)
            return false;
        if (_find.Type(text, Environment.TickCount64, items, shell.SelectionEnd ?? shell.SelectedItem) is not { } target)
        {
            shell.StatusText = $"「{_find.Text}」の項目は、この一覧にありません";
            return true;
        }
        if (!shell.IsQuickLook)
            shell.HideHoverPreview();
        shell.SelectCommand.Execute(target);
        _keyItem = target;
        _keyColumn = -1;
        RevealItem(target);
        return true;
    }

    /// <summary>今の一覧の項目（出ている並びの順。閉じたグループの中は入らない）。</summary>
    private IReadOnlyList<GalleryItem> ShownItems(ShellViewModel shell) =>
        shell.ShowDetailList ? [.. WorkListView.Items.OfType<GalleryItem>()]
        : shell.ShowMasonryList ? [.. shell.MasonryItems.OfType<GalleryItem>()]
        : shell.ShowCardList && shell.Rows is { } rows ? [.. rows.OfType<CardRow>().SelectMany(r => r.Items)]
        : [.. shell.Items];
}
