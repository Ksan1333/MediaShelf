using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.App.ViewModels;
using MediaShelf.Core.Catalog;
using MediaShelf.Core.Model;
using Microsoft.Win32;

namespace MediaShelf.App.Views;

/// <summary>サイドバーの項目の名前と絞り方（v0.47.0）。validate が理由を返す間は決められない。</summary>
public partial class SidebarItemDialog : Window
{
    private readonly Func<SidebarItemRequest, string?> _validate;
    private readonly List<(MediaKind Kind, CheckBox Box)> _kinds = [];
    private readonly List<string?> _formatIds = [];
    private readonly bool _loaded;

    public SidebarItemDialog(string heading, SidebarItemRequest initial, IReadOnlyList<FolderFormat> formats, Func<SidebarItemRequest, string?> validate)
    {
        InitializeComponent();
        _validate = validate;
        Heading.Text = heading;
        LabelBox.Text = initial.Label;
        FolderBox.Text = initial.FolderPath ?? "";
        foreach (var (kind, label) in ShellViewModel.SidebarKinds)
        {
            var box = new CheckBox { Content = new TextBlock { Text = label }, IsChecked = initial.Kinds.Contains(kind), Margin = new Thickness(0, 4, 22, 4) };
            box.Checked += OnChanged;
            box.Unchecked += OnChanged;
            KindPanel.Children.Add(box);
            _kinds.Add((kind, box));
        }
        var names = new List<string> { "問わない" };
        _formatIds.Add(null);
        foreach (var format in formats.Where(f => f.Id != FolderFormats.NoneId))
        {
            names.Add(format.Name);
            _formatIds.Add(format.Id);
        }
        FormatBox.ItemsSource = names;
        FormatBox.SelectedIndex = Math.Max(0, _formatIds.IndexOf(initial.FormatId));
        _loaded = true;
        Refresh();
        Loaded += (_, _) => LabelBox.Focus();
    }

    public SidebarItemRequest Value => new(
        LabelBox.Text,
        FolderBox.Text.Trim() is { Length: > 0 } folder ? folder : null,
        _kinds.Where(k => k.Box.IsChecked == true).Select(k => k.Kind).ToList(),
        FormatBox.SelectedIndex > 0 ? _formatIds[FormatBox.SelectedIndex] : null);

    private void OnChanged(object sender, RoutedEventArgs e)
    {
        if (_loaded)
            Refresh();
    }

    private void Refresh()
    {
        var error = _validate(Value);
        ErrorText.Text = error ?? "この絞り方で作品を並べます";
        ErrorText.Foreground = (System.Windows.Media.Brush)FindResource(error is null ? "Accent2Brush" : "DangerBrush");
        OkButton.IsEnabled = error is null;
    }

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "サイドバーの項目のフォルダー", Multiselect = false };
        if (dialog.ShowDialog(this) == true)
            FolderBox.Text = dialog.FolderName;
    }

    private void OnClearFolder(object sender, RoutedEventArgs e) => FolderBox.Text = "";

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(Value) is not null)
            return;
        DialogResult = true;
    }
}
