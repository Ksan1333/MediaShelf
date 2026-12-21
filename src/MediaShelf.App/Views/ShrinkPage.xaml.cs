using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

/// <summary>お手入れの「容量を減らす」。CarePage の中に置く。</summary>
public partial class ShrinkPage : UserControl
{
    public ShrinkPage() => InitializeComponent();

    /// <summary>行をダブルクリックで開く（チェックボックス・ボタンの上は除く。2026-12-21 ユーザー希望）。</summary>
    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || IsOnButton(e.OriginalSource as DependencyObject, (DependencyObject)sender))
            return;
        if (sender is ListBoxItem { DataContext: ShrinkFileRow row } && DataContext is ShellViewModel shell)
        {
            shell.OpenShrinkFileCommand.Execute(row);
            e.Handled = true;
        }
    }

    private static bool IsOnButton(DependencyObject? node, DependencyObject stop)
    {
        for (; node is not null && node != stop; node = node is Visual ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node))
            if (node is ButtonBase)
                return true;
        return false;
    }
}
