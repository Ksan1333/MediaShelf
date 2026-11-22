using System.Globalization;
using System.Windows;
using MediaShelf.App.Services;

namespace MediaShelf.App.Views;

/// <summary>名前をまとめて変更する画面（2026-11-22）。入力のたびに preview で変更内容を作り、エラーがあれば決定できない。</summary>
public partial class BulkRenameDialog : Window
{
    private readonly Func<BulkRenameRule, RenamePreview> _preview;
    private readonly bool _ready;

    public BulkRenameDialog(string heading, string sampleName, Func<BulkRenameRule, RenamePreview> preview)
    {
        InitializeComponent();
        _preview = preview;
        Heading.Text = heading;
        TemplateBox.Text = sampleName + " ###";
        _ready = true;
        Refresh();
        Loaded += (_, _) => FindBox.Focus();
    }

    public BulkRenameRule Rule => new(
        NumberMode.IsChecked == true, FindBox.Text, ReplaceBox.Text, TemplateBox.Text,
        int.TryParse(StartBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) && start >= 0 ? start : 1,
        IgnoreCaseBox.IsChecked == true);

    /// <summary>連番にする（画面の書き出し用）。</summary>
    public void UseNumbering(string template)
    {
        NumberMode.IsChecked = true;
        TemplateBox.Text = template;
    }

    private void OnChanged(object sender, RoutedEventArgs e) => Refresh();

    private void Refresh()
    {
        if (!_ready)
            return;
        var numbering = NumberMode.IsChecked == true;
        ReplacePanel.Visibility = numbering ? Visibility.Collapsed : Visibility.Visible;
        NumberPanel.Visibility = numbering ? Visibility.Visible : Visibility.Collapsed;
        var result = _preview(Rule);
        ErrorText.Text = result.Error ?? "";
        ErrorText.Visibility = string.IsNullOrEmpty(result.Error) ? Visibility.Collapsed : Visibility.Visible;
        PreviewList.ItemsSource = result.Lines;
        OkButton.IsEnabled = result.Error is null;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (OkButton.IsEnabled)
            DialogResult = true;
    }
}
