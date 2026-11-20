using System.Windows;
using System.Windows.Controls;
using MediaShelf.Core.Catalog;

namespace MediaShelf.App.Views;

/// <summary>
/// 1 行の入力。validate が理由を返す間は確定できない。候補は入力を含むものに絞って出す。
/// multiline なら複数行の入力（2026-11-20 完全バックアップの除外の型）: Enter で改行し、候補は「例」としてまだ書いていないものを出し、クリックで行を足す。
/// </summary>
public partial class PromptDialog : Window
{
    private const int SuggestionLimit = 40;
    private readonly IReadOnlyList<string> _suggestions;
    private readonly Func<string, string?> _validate;
    private readonly bool _multiline;

    public PromptDialog(string heading, string message, string initial, string confirmText,
        IReadOnlyList<string> suggestions, Func<string, string?> validate, bool multiline = false)
    {
        InitializeComponent();
        Heading.Text = heading;
        Message.Text = message;
        OkButton.Content = confirmText;
        _suggestions = suggestions;
        _validate = validate;
        _multiline = multiline;
        if (multiline)
        {
            Width = 600;
            InputBox.AcceptsReturn = true;
            InputBox.TextWrapping = TextWrapping.NoWrap;
            InputBox.MinHeight = 132;
            InputBox.MaxHeight = 240;
            InputBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            InputBox.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            SuggestionHeading.Text = "例（クリックで行を足す）";
        }
        InputBox.Text = initial;
        Refresh();
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            // 複数行は全部を選ばない（打ったときに、書いてある行を消さないように）
            if (multiline)
                InputBox.CaretIndex = InputBox.Text.Length;
            else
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

        List<string> list;
        if (_multiline)
        {
            var lines = InputBox.Text.Split('\n').Select(l => l.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            list = [.. _suggestions.Where(s => !lines.Contains(s)).Take(SuggestionLimit)];
        }
        else
        {
            var typed = TagNames.Key(InputBox.Text);
            list = [.. _suggestions
                .Where(s => typed.Length == 0 || TagNames.Key(s).Contains(typed, StringComparison.Ordinal))
                .Take(SuggestionLimit)];
        }
        SuggestionList.ItemsSource = list;
        SuggestionPanel.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e) => Refresh();

    private void OnSuggestion(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not string name)
            return;
        if (_multiline)
        {
            var text = InputBox.Text;
            InputBox.Text = text.Length == 0 || text.EndsWith('\n') ? text + name : text + Environment.NewLine + name;
        }
        else
            InputBox.Text = name;
        InputBox.CaretIndex = InputBox.Text.Length;
        InputBox.Focus();
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(InputBox.Text) is null)
            DialogResult = true;
    }
}
