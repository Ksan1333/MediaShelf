using MediaShelf.Collecting;
using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Collect;

/// <summary>複数行テキストを入力する小さなダイアログ。</summary>
static class TextInputDialog
{
    public static string? Show(Window? owner, string title, string prompt)
    {
        var box = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 6, 0, 6),
        };
        var ok = new Button { Content = "追加", IsDefault = false, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(3) };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, Padding = new Thickness(16, 4, 16, 4), Margin = new Thickness(3) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);

        var panel = new DockPanel { Margin = new Thickness(12) };
        var label = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap };
        DockPanel.SetDock(label, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(label);
        panel.Children.Add(buttons);
        panel.Children.Add(box);

        var window = new Window
        {
            Title = title,
            Content = panel,
            Width = 640,
            Height = 420,
            Owner = owner,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        DialogTheme.Apply(window);
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => box.Focus();
        return window.ShowDialog() == true ? box.Text : null;
    }
}
