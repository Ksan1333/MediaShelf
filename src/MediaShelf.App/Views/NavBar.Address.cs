using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MediaShelf.App.ViewModels;

namespace MediaShelf.App.Views;

// アドレスバーの空いている所を押すと、パンくずが今の場所の文字になり、打ったり貼ったりして開ける（エクスプローラーと同じ。2026-12-19）。
// Enter で開く。Esc か、ほかの所へ移ると、パンくずに戻る。
public partial class NavBar
{
    private ShellViewModel? _addressShell; // 文字にしている間だけ入る
    private (string Text, NavItem? Nav, ScreenTab? Tab) _addressFrom;
    private int _addressTurn;

    internal bool IsAddressEditing => _addressShell is not null;

    private void OnAddressBarPressed(object sender, MouseButtonEventArgs e) => e.Handled = StartAddress();

    /// <summary>パンくずを、今の場所の文字にする（全部を選んでおく）。サイトの画面は、もともと URL の欄。</summary>
    internal bool StartAddress()
    {
        if (DataContext is not ShellViewModel shell || shell.ShowSiteAddress || IsAddressEditing)
            return false;
        _addressShell = shell;
        _addressFrom = Here(shell);
        shell.PropertyChanged += OnShellMoved;
        AddressInput.Text = _addressFrom.Text;
        Crumbs.Visibility = Visibility.Collapsed;
        AddressInput.Visibility = Visibility.Visible;
        AddressInput.Focus();
        AddressInput.SelectAll();
        return true;
    }

    internal void EndAddress()
    {
        if (_addressShell is not { } shell)
            return;
        _addressShell = null;
        _addressTurn++;
        shell.PropertyChanged -= OnShellMoved;
        if (AddressInput.IsKeyboardFocusWithin)
            Keyboard.ClearFocus();
        AddressInput.Visibility = Visibility.Collapsed;
        Crumbs.Visibility = Visibility.Visible;
    }

    private static (string Text, NavItem? Nav, ScreenTab? Tab) Here(ShellViewModel shell) => (shell.AddressText, shell.SelectedNav, shell.ActiveTab);

    /// <summary>打っている間に、ほかの操作で画面・タブ・フォルダーが変わったら、パンくずに戻す。</summary>
    private void OnShellMoved(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.CurrentLocation) or nameof(ShellViewModel.SelectedNav) or nameof(ShellViewModel.ActiveTab)
            && _addressShell is { } shell && Here(shell) != _addressFrom)
            EndAddress();
    }

    private async void OnAddressKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape))
            return;
        e.Handled = true;
        if (e.Key == Key.Escape)
            EndAddress();
        else if (!e.IsRepeat)
            await OpenAddressAsync();
    }

    /// <summary>打った場所を開く。開けなければ、直せるように文字のまま残す。</summary>
    internal async Task OpenAddressAsync()
    {
        if (_addressShell is not { } shell)
            return;
        var text = AddressInput.Text.Trim();
        if (text.Length == 0 || text == _addressFrom.Text)
        {
            EndAddress();
            return;
        }
        var turn = ++_addressTurn; // 調べている間に、打ち直した・やめたら、前のは開かない
        if (await shell.OpenTypedPlaceAsync(text, () => turn != _addressTurn) && turn == _addressTurn)
            EndAddress();
    }

    private void OnAddressLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 右クリックのメニュー（貼り付け）と、ほかのアプリへ移っただけのときは、打っているものを残す
        if (e.NewFocus is not (null or System.Windows.Controls.ContextMenu or MenuItem))
            EndAddress();
    }
}
