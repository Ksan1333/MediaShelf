using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

public partial class RenameDialog : Window
{
    private readonly Func<string, RenamePreview> _preview;

    public RenameDialog(string heading, string currentName, string? extension, Func<string, RenamePreview> preview)
    {
        InitializeComponent();
        _preview = preview;
        Heading.Text = heading;
        Extension.Text = extension ?? "";
        Extension.Visibility = string.IsNullOrEmpty(extension) ? Visibility.Collapsed : Visibility.Visible;
        NameBox.Text = currentName;
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public string NewName => NameBox.Text.Trim();

    private void OnNameChanged(object sender, TextChangedEventArgs e)
    {
        var result = _preview(NewName);
        ErrorText.Text = result.Error ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(result.Error) ? Visibility.Collapsed : Visibility.Visible;
        PreviewList.ItemsSource = result.Lines;
        // 名前が使えないときなど、変える項目がなければ一覧の枠ごと隠す
        PreviewLabel.Visibility = PreviewPanel.Visibility = result.Lines.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OkButton.IsEnabled = result.Error is null;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (OkButton.IsEnabled)
            DialogResult = true;
    }
}
