using System.Windows;
using System.Windows.Controls;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Views;

/// <summary>1 行の入力。validate が理由を返す間は確定できない。候補は入力を含むものに絞って出す。</summary>
public partial class PromptDialog : Window
{
    private const int SuggestionLimit = 40;
    private readonly IReadOnlyList<string> _suggestions;
    private readonly Func<string, string?> _validate;

    public PromptDialog(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate)
    {
        InitializeComponent();
        Heading.Text = heading;
        Message.Text = message;
        OkButton.Content = confirmText;
        _suggestions = suggestions;
        _validate = validate;
        InputBox.Text = initial;
        Refresh();
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    public string Value => InputBox.Text;

    private void Refresh()
    {
        var error = _validate(InputBox.Text);
        // 入力の途中（空など）は理由を出さず、確定だけ止める
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = error is null || InputBox.Text.Trim().Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        OkButton.IsEnabled = error is null;

        var typed = TagNames.Key(InputBox.Text);
        var list = _suggestions
            .Where(s => typed.Length == 0 || TagNames.Key(s).Contains(typed, StringComparison.Ordinal))
            .Take(SuggestionLimit)
            .ToList();
        SuggestionList.ItemsSource = list;
        SuggestionPanel.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void OnSuggestion(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is string name)
        {
            InputBox.Text = name;
            InputBox.CaretIndex = name.Length;
            InputBox.Focus();
        }
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(InputBox.Text) is null)
            DialogResult = true;
    }
}
