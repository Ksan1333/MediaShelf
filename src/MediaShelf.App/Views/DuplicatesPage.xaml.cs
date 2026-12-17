using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>重複の画面。同じファイルの組・フォルダーの組・似た画像。</summary>
public partial class DuplicatesPage : ShellPage
{
    public DuplicatesPage() => InitializeComponent();

    /// <summary>重複の行を押した（チェックボックスはそれ自身で切り替わるので除く）。</summary>
    private void OnDuplicateRowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<CheckBox>(source) is not null)
            return;
        if (sender is FrameworkElement { DataContext: DuplicateFileRow row } && DataContext is ShellViewModel shell)
        {
            // 2026-11-24: 似ている画像のカードの絵を押したら開いて確かめる（選びは変えない）
            if (e.OriginalSource is DependencyObject hit && IsInsideNamed(hit, "SimilarThumb", (DependencyObject)sender))
                shell.OpenDuplicateFileCommand.Execute(row);
            else
                shell.ClickDuplicateRow(row);
            e.Handled = true;
        }
    }

    /// <summary>node から stop までの間に、名前が name の要素があるか。</summary>
    private static bool IsInsideNamed(DependencyObject? node, string name, DependencyObject stop)
    {
        for (; node is not null && node != stop; node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is FrameworkElement { Name: var n } && n == name)
                return true;
        return false;
    }
}
