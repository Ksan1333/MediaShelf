using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.Core.Model;
using Microsoft.Win32;

namespace MediaShelf.App.Views;

/// <summary>初期設定の手伝い（v0.42.0。§5.14）。plan が理由を返す間は進めない。進めたあと、呼び出し側で確認の画面を出す。</summary>
public partial class SetupDialog : Window
{
    private static readonly (AgeRating Rating, string Label)[] Ages =
        [(AgeRating.Unrated, "決めない"), (AgeRating.General, "全年齢"), (AgeRating.R15, "R15"), (AgeRating.R18, "R18")];

    private readonly Func<SetupRequest, SetupPlan> _plan;
    private readonly List<(string Folder, CheckBox Box)> _folders = [];
    private bool _loaded;

    public SetupDialog(Func<SetupRequest, SetupPlan> plan)
    {
        InitializeComponent();
        _plan = plan;
        foreach (var (folder, label) in LibrarySetup.Recommended)
        {
            // 文字の「_」はアクセスキーの印とみなされて消えるので、TextBlock で出す
            var box = new CheckBox { Content = new TextBlock { Text = $"{folder}（{label}）" }, IsChecked = true };
            box.Checked += OnChanged;
            box.Unchecked += OnChanged;
            FolderPanel.Children.Add(box);
            _folders.Add((folder, box));
        }
        AgeBox.ItemsSource = Ages.Select(a => a.Label).ToList();
        AgeBox.SelectedIndex = 0;
        _loaded = true;
        Refresh();
    }

    public SetupRequest Value => new(
        LibraryBox.Text.Trim(),
        _folders.Where(f => f.Box.IsChecked == true).Select(f => f.Folder).ToList(),
        InboxCheck.IsChecked == true,
        Ages[Math.Max(0, AgeBox.SelectedIndex)].Rating,
        BackupBox.Text.Trim() is { Length: > 0 } backup ? backup : null);

    private void Refresh()
    {
        if (!_loaded)
            return;
        var plan = _plan(Value);
        ErrorText.Text = plan.Error ?? "";
        ErrorText.Visibility = plan.Error is null ? Visibility.Collapsed : Visibility.Visible;
        PlanText.Text = plan.IsValid
            ? (plan.Create.Count > 0 ? "作るフォルダー: " + string.Join("、", plan.Create) : "作るフォルダーはありません")
              + (plan.Existing.Count > 0 ? "\nそのまま使うフォルダー: " + string.Join("、", plan.Existing) : "")
            : "";
        PlanText.Visibility = plan.IsValid ? Visibility.Visible : Visibility.Collapsed;
        OkButton.IsEnabled = plan.IsValid;
    }

    private void OnChanged(object sender, RoutedEventArgs e) => Refresh();

    private void OnBrowseLibrary(object sender, RoutedEventArgs e) => Browse(LibraryBox, "ライブラリのフォルダー");

    private void OnBrowseBackup(object sender, RoutedEventArgs e) => Browse(BackupBox, "バックアップ先のフォルダー");

    private void Browse(TextBox box, string title)
    {
        var dialog = new OpenFolderDialog { Title = title, Multiselect = false };
        if (dialog.ShowDialog(this) == true)
            box.Text = dialog.FolderName;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_plan(Value).IsValid)
            DialogResult = true;
    }
}
