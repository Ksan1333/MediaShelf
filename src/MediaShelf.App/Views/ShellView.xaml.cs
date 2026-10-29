using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

public partial class ShellView : UserControl
{
    public ShellView()
    {
        InitializeComponent();
        var version = typeof(ShellView).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?";
        // ビルドメタデータ（+コミットハッシュ）は表示しない
        VersionText.Text = "v" + version.Split('+')[0];
    }

    /// <summary>
    /// エクスプローラーと同じキー操作（文字入力中は除く）。
    /// F2: 名前の変更 / Delete: ごみ箱へ（複数選択中はまとめて） / フォルダー画面では Alt+← 戻る・Alt+→ 進む・Alt+↑ と Backspace 上へ。
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (DataContext is not ShellViewModel shell)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var typing = Keyboard.FocusedElement is TextBoxBase;
        var folder = shell.IsFolderMode;
        ICommand? command = (Keyboard.Modifiers, key) switch
        {
            (ModifierKeys.Alt, Key.Left) when folder => shell.GoBackCommand,
            (ModifierKeys.Alt, Key.Right) when folder => shell.GoForwardCommand,
            (ModifierKeys.Alt, Key.Up) when folder => shell.GoUpCommand,
            (ModifierKeys.None, Key.Back) when folder && !typing => shell.GoUpCommand,
            (ModifierKeys.None, Key.F2) when !typing && shell.SelectedWork is not null => shell.RenameCommand,
            (ModifierKeys.None, Key.Delete) when !typing && shell.SelectedWork is not null => shell.DeleteCommand,
            (ModifierKeys.Control, Key.A) when !typing && shell.IsGalleryPage => shell.SelectAllCommand,
            _ => null,
        };
        if (command is null || !command.CanExecute(null))
            return;
        e.Handled = true;
        command.Execute(null);
    }

    /// <summary>マウスの戻る・進むボタン（フォルダー画面）。</summary>
    private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is not ShellViewModel { IsFolderMode: true } shell)
            return;
        var command = e.ChangedButton switch
        {
            MouseButton.XButton1 => shell.GoBackCommand,
            MouseButton.XButton2 => shell.GoForwardCommand,
            _ => null,
        };
        if (command is null)
            return;
        e.Handled = true;
        command.Execute(null);
    }

    /// <summary>リスト表示で Ctrl / Shift による選択が変わったら、件数などを更新する。</summary>
    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        (DataContext as ShellViewModel)?.NotifyListSelectionChanged();

    /// <summary>絞り込みバーのボタン: 左クリックでボタンの下にメニューを開く。</summary>
    private void OnDropDownClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
            return;
        menu.DataContext = DataContext;
        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    /// <summary>カードを押したら検索欄からフォーカスを外し、キー操作を一覧で受けられるようにする。</summary>
    private void OnGalleryMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBoxBase)
            Gallery.Focus();
    }

    /// <summary>カード一覧の幅に合わせて列数とカード幅を決める（ScrollViewer の余白とスクロールバー分を除く）。</summary>
    private void OnCardListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DataContext is ShellViewModel shell)
            shell.SetCardLayout(e.NewSize.Width - 32 - 16 - 10);
    }
}
