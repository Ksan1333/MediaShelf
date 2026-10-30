using System.Windows;
using MediaShelf.Core.Catalog;
using MediaShelf.Games;

namespace MediaShelf.App.Views;

/// <summary>ゲームの起動の設定（v0.37.0）。validate が理由を返す間は保存できない。引数の欄は改行を入れるので Enter で閉じない。</summary>
public partial class GameSettingsDialog : Window
{
    private readonly Func<GameSettings, string?> _validate;
    private bool _loaded;

    public GameSettingsDialog(string heading, IReadOnlyList<string> candidates, GameSettings current, Func<GameSettings, string?> validate)
    {
        InitializeComponent();
        _validate = validate;
        Heading.Text = heading;
        ExeList.ItemsSource = candidates;
        ExeList.SelectedItem = candidates.FirstOrDefault(c => string.Equals(c, current.ExePath, StringComparison.OrdinalIgnoreCase))
            ?? candidates.FirstOrDefault();
        WorkingBox.Text = current.WorkingDirectory ?? "";
        ArgumentsBox.Text = string.Join(Environment.NewLine, current.Arguments);
        _loaded = true;
        Refresh();
    }

    /// <summary>入力から作った設定（作業フォルダーが空欄なら null = EXE のあるフォルダー）。</summary>
    public GameSettings Value => new(
        ExeList.SelectedItem as string ?? "",
        GameCandidates.ArgumentsFromLines(ArgumentsBox.Text),
        WorkingBox.Text.Trim() is { Length: > 0 } dir ? dir : null);

    private void Refresh()
    {
        if (!_loaded)
            return;
        var error = _validate(Value);
        ErrorText.Text = error ?? "";
        ErrorText.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        OkButton.IsEnabled = error is null;
    }

    private void OnChanged(object sender, RoutedEventArgs e) => Refresh();

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (_validate(Value) is null)
            DialogResult = true;
    }
}
