using System.Windows;
using System.Windows.Controls;

namespace MediaShelf.App.Views;

/// <summary>コレクションを選ぶ。新しく作るなら Picked の Id は null。</summary>
public partial class CollectionPickDialog : Window
{
    private sealed record Choice(string Id, string Name, string Detail);

    private readonly Func<string, string?> _validate;

    public CollectionPickDialog(string heading, IReadOnlyList<(string Id, string Name, string Detail)> choices, Func<string, string?> validate)
    {
        _validate = validate;
        InitializeComponent();
        Heading.Text = heading;
        Choices.ItemsSource = choices.Select(c => new Choice(c.Id, c.Name, c.Detail)).ToList();
        RecentText.Visibility = choices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        OnNameChanged(this, null);
        if (choices.Count == 0)
            Loaded += (_, _) => NameBox.Focus();
    }

    public (string? Id, string Name) Picked { get; private set; }

    private void OnPick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: Choice choice })
            return;
        Picked = (choice.Id, choice.Name);
        DialogResult = true;
    }

    private void OnNameChanged(object sender, TextChangedEventArgs? e) => MakeButton.IsEnabled = _validate(NameBox.Text) is null;

    private void OnMake(object sender, RoutedEventArgs e)
    {
        Picked = (null, NameBox.Text.Trim());
        DialogResult = true;
    }
}
