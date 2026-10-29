using System.Windows;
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

    private void OnDoubleClick(object sender, MouseButtonEventArgs e) => OnOk(sender, e);
}
