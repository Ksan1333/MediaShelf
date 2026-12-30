using System.Windows;
using System.Windows.Controls;
using MediaShelf.App.Services;
using MediaShelf.Organizing;

namespace MediaShelf.App.Views;

/// <summary>入れる先の「新しいフォルダーを作って入れる…」: 作る場所と名前を聞く。使えない名前の間は確定できない。</summary>
public partial class NewFolderDialog : Window
{
    public NewFolderDialog(NewFolderRequest request)
    {
        InitializeComponent();
        Message.Text = $"{request.What}を、作ったフォルダーへ移します。同じ名前のフォルダーがあれば、その中へ入れます。";
        PlaceBox.ItemsSource = request.Places;
        PlaceBox.SelectedIndex = request.Start;
        NameBox.Text = request.Name;
        IdeaList.ItemsSource = request.Ideas;
        IdeaPanel.Visibility = request.Ideas.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public NewFolderAnswer Answer => new(PlaceBox.SelectedIndex, NameBox.Text.Trim());

    /// <summary>作れない名前の理由（よければ null）。</summary>
    public static string? Problem(string name) => WorkFileOperations.ValidateName(name.Trim());

    private void Refresh()
    {
        var error = Problem(NameBox.Text);
        ErrorText.Text = NameBox.Text.Trim().Length == 0 ? "" : error ?? ""; // まだ書いていないうちは理由を出さない
        OkButton.IsEnabled = error is null && PlaceBox.SelectedIndex >= 0;
    }

    private void OnChanged(object sender, SelectionChangedEventArgs e) => Refresh();

    private void OnNameChanged(object sender, TextChangedEventArgs e) => Refresh();

    /// <summary>名前の候補を押した: 名前の欄に入れる（続けて直せるように、欄に移る）。</summary>
    private void OnIdea(object sender, RoutedEventArgs e)
    {
        NameBox.Text = (string)((FrameworkElement)sender).DataContext;
        NameBox.Focus();
        NameBox.CaretIndex = NameBox.Text.Length;
    }

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;
}
