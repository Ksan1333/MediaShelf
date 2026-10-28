using System.Windows;

namespace MediaShelf.App.Views;

public partial class ConfirmDialog : Window
{
    public ConfirmDialog(string heading, string message, IReadOnlyList<string> details, string confirmText)
    {
        InitializeComponent();
        Heading.Text = heading;
        Message.Text = message;
        DetailList.ItemsSource = details;
        OkButton.Content = confirmText;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
