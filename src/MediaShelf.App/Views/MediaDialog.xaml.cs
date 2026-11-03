using System.Windows;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;

namespace MediaShelf.App.Views;

/// <summary>メディアの名前とアイコン（v0.54.0）。validate が理由を返す間は決められない。</summary>
public partial class MediaDialog : Window
{
    private readonly Func<MediaEditRequest, string?> _validate;
    private readonly MediaEditRequest? _defaults;
    private readonly bool _loaded;

    public MediaDialog(string heading, MediaEditRequest initial, MediaEditRequest? defaults, Func<MediaEditRequest, string?> validate)
    {
        InitializeComponent();
        _validate = validate;
        _defaults = defaults;
        Heading.Text = heading;
        IconBox.ItemsSource = MediaIcons.All;
        Show(initial);
        DefaultsButton.Visibility = defaults is null ? Visibility.Collapsed : Visibility.Visible;
        _loaded = true;
        Refresh();
        Loaded += (_, _) => NameBox.Focus();
    }

    public MediaEditRequest Value => new(NameBox.Text, (IconBox.SelectedItem as MediaIcons.Icon)?.Key ?? "");

    private void Show(MediaEditRequest value)
    {
        NameBox.Text = value.Name;
        IconBox.SelectedItem = MediaIcons.All.FirstOrDefault(i => i.Key == value.Icon);
    }

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loaded)
            Refresh();
    }

    private void Refresh()
    {
        var error = _validate(Value);
        ErrorText.Text = error ?? $"左の一覧に「{Value.Name.Trim()}」と出します";
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource(error is null ? "Accent2Brush" : "DangerBrush");
        OkButton.IsEnabled = error is null;
    }

    private void OnDefaults(object sender, RoutedEventArgs e)
    {
        if (_defaults is not null)
            Show(_defaults);
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(Value) is not null)
            return;
        DialogResult = true;
    }
}
