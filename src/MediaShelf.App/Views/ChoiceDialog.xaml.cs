using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MediaShelf.App.Views;

public partial class ChoiceDialog : Window
{
    public ChoiceDialog(string heading, string message, IReadOnlyList<string> options, string? selected, string confirmText)
    {
        InitializeComponent();
        Heading.Text = heading;
        Message.Text = message;
        OkButton.Content = confirmText;
        Options.ItemsSource = options;
        Options.SelectedItem = options.FirstOrDefault(o => string.Equals(o, selected, StringComparison.OrdinalIgnoreCase)) ?? options.FirstOrDefault();
    }

    public string? Selected => Options.SelectedItem as string;

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (Selected is not null)
            DialogResult = true;
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // スクロールバーを続けて押しても決めない
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Options, source) is not null)
            OnOk(sender, e);
    }
}
